using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows;

public partial class MainWindow : Window
{
    private readonly TileExitLayer sidebarExits;
    private readonly Desktop.WeChatDragCapture? wechatDrag;
    private LibrarySnapshot library;
    private readonly PreferenceState preferences;
    private readonly LibraryCommands? commands;
    private readonly bool offscreen;
    private readonly Button filterButton, settingsButton, multiSelectButton, imageToolsButton, exchangeButton;
    private readonly VirtualGallery gallery;
    private readonly PreviewPopup preview;
    private readonly PanelAppearance appearance;
    private readonly MotionReveal selectionMotion;
    internal TextBox Search => SearchBox.Input;
    private readonly List<(Button Button, Category Category)> categoryButtons = new();
    private HashSet<Sticker> selected => gallery.Selection;
    private readonly HashSet<string> selectedCategories = new(StringComparer.Ordinal);
    private readonly MenuItem[] filters;
    internal FluentMenuPalette MenuPalette { get; }
    internal bool AppliedDark => appearance.Dark;
    private Category? current;
    private readonly SelectionGesture<string> categorySelection = new();
    private enum SelectionMode { None, Stickers, Categories }
    private SelectionMode selectionMode;
    private bool selecting => selectionMode == SelectionMode.Stickers;
    private bool selectingCategories => selectionMode == SelectionMode.Categories;
    private bool gridCategories;
    internal VirtualGallery Gallery => gallery;
    internal event Action<Sticker>? StickerActivated;

    internal MainWindow(LibrarySnapshot library, bool offscreen = false, LibraryCommands? commands = null)
    {
        this.library = library;
        preferences = new(library);
        MenuPalette = new FluentMenuPalette(library);
        this.commands = commands;
        this.offscreen = offscreen;
        imports = new(RunImport, UpdateImportQueueCount);
        InitializeComponent();
        if (commands is not null && !offscreen)
        {
            wechatNative = new();
            wechatDrag = new() { DragStarted = wechatNative.Prepare };
            wechatNative.Diagnostics = message => WeChatOleDiagnostics?.Invoke(message);
            GalleryPage.IsVisibleChanged += (_, _) => UpdateDragTracking();
            StateChanged += (_, _) => UpdateDragTracking();

            void UpdateDragTracking()
            {
                bool active = GalleryPage.IsVisible && WindowState != WindowState.Minimized;
                wechatDrag.SetActive(active);
                wechatNative.SetActive(active);
            }
        }
        if (wechatDrag is not null) Loaded += (_, _) =>
        {
            wechatOle ??= new(this, () => wechatDrag.IsWeChat, (point, drop) => RouteWeChatDrop(point, drop),
                (point, files) => RouteWeChatDrop(point, true, files), wechatNative!.Capture,
                wechatNative!.CaptureIdentity, identity => StandardWeChatIdentity = identity);
            if (GalleryPage.IsVisible && WindowState != WindowState.Minimized) _ = wechatNative!.Discover();
        };
        IsVisibleChanged += (_, _) => UpdatePagePlayback();
        StateChanged += (_, _) => UpdatePagePlayback();
        void UpdatePagePlayback()
        {
            if (Pages.Page is ExternalStickerPage source)
                source.SuspendMedia(!IsVisible || WindowState == WindowState.Minimized);
        }
        SearchBox.Configure(UiLanguage.T("搜索表情关键词..."), 300, separateActions: false);
        System.Windows.Automation.AutomationProperties.SetName(Cards, UiLanguage.T("全部表情"));
        SelectAll.Content = UiLanguage.T("全选");
        SelectionActions.Content = UiLanguage.T("批量操作");
        LeaveSelection.Content = UiLanguage.T("退出多选");
        selectionMotion = new(GalleryPage, SelectionBar, () => new Vector(0, 8));
        FluentMotion.Observe(SelectionBar, () => { if (!FluentMotion.Enabled(SelectionBar)) selectionMotion.Snap(); });
        sidebarExits = new(SidebarMotionLayer);
        SetupPageTransitions();
        layoutSave.Tick += (_, _) => FlushLayoutSettings();
        preview = new PreviewPopup(this, commands);
        appearance = new(this, Wallpaper, preview);
        Wallpaper.ImageVisibilityChanged += UpdateWallpaperSettings;
        RefreshAppearance();
        FluentMotion.Observe(Categories, () =>
        {
            if (FluentMotion.Enabled(Categories)) return;
            sidebarExits.Clear();
            foreach (var (button, _) in categoryButtons)
            {
                button.RenderTransform = Transform.Identity;
                FluentMotion.Fade(button, 1, 0, false);
                if (button.Template?.FindName("CategoryArrival", button) is Border glow) glow.BeginAnimation(OpacityProperty, null);
            }
        });
        SidebarScroll.ScrollChanged += (_, e) => { if (e.VerticalChange != 0) sidebarExits.Clear(); };
        Topmost = library.Flag("always_on_top", true);
        gridCategories = library.Flag("sidebar_is_grid_mode", false);
        SetSidebarWidth();
        GalleryPage.SizeChanged += (_, e) => SidebarWidth.MaxWidth = RuntimePrimitives.Clamp(e.NewSize.Width - 104, 60, 400);
        LayoutUpdated += SidebarResized;
        SidebarScroll.PreviewMouseWheel += (_, e) =>
            e.Handled = ApplySidebarWheel(e.Delta, Keyboard.Modifiers, e.GetPosition(SidebarScroll));
        SidebarSplitter.DragCompleted += (_, e) => { if (!e.Canceled) SaveSidebarWidth(); };

        AddCaption("minimize", UiLanguage.T("最小化"), () => WindowState = WindowState.Minimized);
        var max = AddCaption("maximize", UiLanguage.T("最大化"), () =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        var close = AddCaption("close", UiLanguage.T("关闭"), Close);
        close.MouseEnter += (_, _) => { close.Foreground = Brushes.White; close.Background = FluentTheme.Brush("#C42B1C"); };
        close.MouseLeave += (_, _) => { close.SetResourceReference(ForegroundProperty, "Ink"); close.Background = Brushes.Transparent; };
        var previousState = WindowState;
        StateChanged += (_, _) => {
            Wallpaper.OnWindowStateChanged(previousState, WindowState);
            previousState = WindowState;
            max.Content = FluentGlyph.Create(WindowState == WindowState.Maximized ? "restore" : "maximize", 14, max);
        };

        multiSelectButton = AddTool("tiles", UiLanguage.T("批量选择"), () => SetSelection(selectionMode == SelectionMode.None));
        multiSelectButton.Visibility =
            library.Flag("show_multi_select_button", true) ? Visibility.Visible : Visibility.Collapsed;
        filterButton = AddTool("filter", UiLanguage.T("筛选"), null, active: true);
        imageToolsButton = AddTool("tools", UiLanguage.T("图片工具"), null, active: commands is not null);
        var tools = new FluentMenu(MenuPalette) { PlacementTarget = imageToolsButton };
        tools.AddItem(UiLanguage.T("感知哈希去重"), ShowSimilarity);
        tools.AddItem(UiLanguage.T("调整图片尺寸"), ShowResizePage);
        imageToolsButton.ContextMenu = tools;
        imageToolsButton.Click += (_, _) => tools.IsOpen = true;
        exchangeButton = AddTool("share", UiLanguage.T("导入导出"), commands is null ? null : ShowExchange);
        settingsButton = AddTool("settings", UiLanguage.T("设置"), commands is null ? null : ShowSettings);
        settingsButton.Visibility =
            library.Flag("show_setting_button", true) ? Visibility.Visible : Visibility.Collapsed;
        filters = CreateFilterMenu(filterButton);

        SearchBox.Submitted += FilterSearch;
        GalleryScroll.MiddleScrollStarted += preview.Hide;
        Caption.MouseEnter += (_, _) => GalleryScroll.StopMiddleScroll();
        gallery = new VirtualGallery(GalleryScroll, Cards, library.Number("thumbnail_size", 120, 40, 300), GalleryLayout.Main,
            ActivateSticker, (item, card) =>
            {
                if (!Refurbishing && selectionMode == SelectionMode.None) preview.Schedule(item, card);
            }, preview.Hide, offscreen, GalleryMotion);
        gallery.HoverLeft = preview.LeaveCard;
        gallery.SizeChanged += preview.Hide;
        gallery.ZoomChanged += size => SetLayoutSetting("thumbnail_size", size);
        if (commands is not null) EnableLibraryActions();
        SelectAll.Click += (_, _) => SelectAllInMode();
        LeaveSelection.Click += (_, _) => SetSelection(false);
        PreviewKeyDown += (_, e) => {
            if (!OnGalleryPage) return;
            if (ResizeTools.IsVisible && e.Key == Key.Escape) { CloseResize(); e.Handled = true; return; }
            if (ResizeSide.IsKeyboardFocusWithin) return;
            if (selectionMode != SelectionMode.None && e.Key == Key.Escape) { SetSelection(false); e.Handled = true; }
            if (selectionMode != SelectionMode.None && e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && !Search.IsKeyboardFocusWithin)
            {
                SelectAllInMode();
                e.Handled = true;
            }
        };
        Closed += (_, _) =>
        {
            Pages.TryClose();
            wechatDrag?.Dispose();
            wechatOle?.Dispose();
            wechatNative?.Dispose();
            if (commands is not null) _ = commands.ReleaseWeChat();
            pageTransition.Reset();
            SearchBox.CancelPending();
            layoutSave.Stop();
            GalleryNotice.Dismiss();
            preview.Dispose();
            gallery.Dispose();
            Wallpaper.Release();
        };
        BuildCategories();
        FilterGallery();
    }

    private MenuItem[] CreateFilterMenu(Button button)
    {
        var menu = new FluentMenu(MenuPalette) { PlacementTarget = button };
        var noKeywords = menu.AddItem(UiLanguage.T("无关键词"), FilterGallery, checkable: true);
        menu.AddSeparator();
        var unclassified = menu.AddItem(UiLanguage.T("未分类"), FilterGallery, checkable: true);
        menu.AddSeparator();
        var animated = menu.AddItem(UiLanguage.T("动图"), FilterGallery, checkable: true);
        var still = menu.AddItem(UiLanguage.T("静态图片"), FilterGallery, checkable: true);
        MenuItem[] options = [noKeywords, unclassified, animated, still];
        var clearSeparator = menu.AddSeparator();
        var clear = menu.AddItem(UiLanguage.T("清除筛选"), () =>
        {
            foreach (var item in options) item.IsChecked = false;
            FilterGallery();
        });
        void UpdateClear() => clear.Visibility = clearSeparator.Visibility =
            options.Any(item => item.IsChecked) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in options)
        {
            item.Checked += (_, _) => UpdateClear();
            item.Unchecked += (_, _) => UpdateClear();
        }
        UpdateClear();
        button.ContextMenu = menu;
        button.Click += (_, _) => menu.IsOpen = true;
        return options;
    }

    private Button AddCaption(string icon, string label, Action callback)
    {
        var button = ButtonFor(icon, label, "CaptionButton", 14, callback);
        WindowChrome.SetIsHitTestVisibleInChrome(button, true);
        Caption.Children.Add(button);
        return button;
    }

    private Button AddTool(string icon, string label, Action? callback, bool active = false)
    {
        var button = ButtonFor(icon, label, "ToolButton", 16, callback);
        button.Margin = new Thickness(0, 0, 6, 0);
        button.IsEnabled = active || callback is not null;
        Toolbar.Children.Insert(Toolbar.Children.Count - 1, button);
        return button;
    }

    private Button ButtonFor(string icon, string label, string style, int size, Action? callback)
    {
        var button = new Button { Style = (Style)FindResource(style), ToolTip = label };
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Content = FluentGlyph.Create(icon, size, button);
        if (callback is not null) button.Click += (_, _) => callback();
        return button;
    }

    private string SidebarWidthKey => gridCategories ? "sidebar_width_grid" : "sidebar_width_list";
    private int PreferredSidebarWidth(LibrarySnapshot source) => source.Number(SidebarWidthKey, gridCategories ? 300 : 140, 60, 400);
    private static int CategoryGridSize(LibrarySnapshot source) => source.Number("category_grid_icon_size", 64, 20, 200);

    private void SetSidebarWidth()
    {
        SidebarWidth.Width = new GridLength(PreferredSidebarWidth(library));
        iconsOnly = gridCategories || SidebarWidth.Width.Value < 100;
    }

    private bool iconsOnly;
    private void SidebarResized(object? sender, EventArgs e)
    {
        var hide = gridCategories || SidebarWidth.ActualWidth is > 0 and < 100;
        if (hide != iconsOnly) { iconsOnly = hide; BuildCategories(); }
    }

    private void SaveSidebarWidth()
    {
        int width = RuntimePrimitives.Clamp((int)Math.Round(SidebarWidth.ActualWidth), 60, 400);
        if (!gridCategories && width < 140)
        {
            width = width < 100 ? 60 : 140;
            SidebarWidth.Width = new GridLength(width);
        }
        SetLayoutSetting(SidebarWidthKey, width);
    }

    internal bool ApplySidebarWheel(int delta, ModifierKeys modifiers, Point? pointer = null) => gridCategories &&
        WheelZoom.TryApply(delta, modifiers, CategoryGridSize(library), 20, 200, 10, size =>
        {
            SetLayoutSetting("category_grid_icon_size", size);
            ResizeCategoryIcons(size, pointer);
        });

    private void ResizeCategoryIcons(int size, Point? pointer)
    {
        if (Categories.Children.OfType<ResponsiveTilePanel>().SingleOrDefault() is not { } panel) return;
        panel.SetPreferredSize(size + 20, pointer);
        foreach (var (button, _) in categoryButtons)
        {
            if (button.Content is not Viewbox { Child: StackPanel row } box) continue;
            box.MaxWidth = box.MaxHeight = size;
            if (row.Children[0] is TextBlock emoji) emoji.FontSize = size - 2;
            else if (row.Children[0] is FrameworkElement glyph) glyph.Width = glyph.Height = size;
        }
    }

    private void ToggleCategoryGrid()
    {
        gridCategories = !gridCategories;
        SetLayoutSetting("sidebar_is_grid_mode", gridCategories);
        SetSidebarWidth();
        BuildCategories();
    }

    private void BuildCategories()
    {
        sidebarInsertion?.Reset();
        sidebarExits.Clear();
        Categories.Children.Clear();
        categoryButtons.Clear();
        Panel target = Categories;
        if (gridCategories)
        {
            target = new ResponsiveTilePanel(CategoryGridSize(library) + 20, SidebarScroll);
            Categories.Children.Add(target);
        }
        foreach (var category in new[] { CategoryIcon.All }.Concat(library.Categories).Append(CategoryIcon.CreateCategory))
        {
            var button = CreateCategoryButton(category);
            categoryButtons.Add((button, category));
            target.Children.Add(button);
        }
        MarkCategory();
    }

    private Button CreateCategoryButton(Category category)
    {
        string displayName = category.Name switch
        {
            "全部表情" => UiLanguage.T("全部表情"),
            "新建分类" => UiLanguage.T("新建分组"),
            _ => category.Name
        };
        int size = gridCategories ? CategoryGridSize(library) : library.Number("sidebar_icon_size", 20, 12, 40);
        var button = new Button {
            Style = (Style)FindResource("FluentCategoryButton"), Height = gridCategories ? double.NaN : 52,
            Width = double.NaN, Margin = gridCategories ? new Thickness(3) : new Thickness(0, 2, 0, 2),
            HorizontalAlignment = HorizontalAlignment.Stretch, ToolTip = displayName,
            IsEnabled = category.Name != "新建分类" || commands is not null
        };
        System.Windows.Automation.AutomationProperties.SetName(button, displayName);
        ToolTipService.SetIsEnabled(button, iconsOnly && library.Flag("show_sidebar_tooltip", true));
        // Align rows to the left without interfering with the button hit region.
        var row = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = iconsOnly ? HorizontalAlignment.Center : HorizontalAlignment.Left };
        if (!iconsOnly) row.Margin = new Thickness(11, 0, 0, 0);
        row.Children.Add(CategoryIcon.Create(category, size, button, gridCategories ? 200 : size));
        if (!iconsOnly)
        {
            var label = new TextBlock { Text = displayName, FontSize = 12, Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            row.Children.Add(label);
            row.SetBinding(FrameworkElement.WidthProperty, new Binding(nameof(ActualWidth)) { Source = button });
        }
        button.Content = gridCategories ? new Viewbox
        {
            Child = row, StretchDirection = StretchDirection.DownOnly,
            MaxWidth = size, MaxHeight = size, Margin = new Thickness(5), IsHitTestVisible = false,
        } : row;
        button.Click += (_, _) => {
            var keys = SelectionInput.Modifiers;
            if (category.Name is not ("全部表情" or "新建分类") &&
                (selectingCategories || (commands is not null && SelectionGesture<string>.Requested(keys))))
            {
                ToggleCategorySelection(category.Name, keys);
                return;
            }
            if (selectingCategories) return;
            if (category.Name == "新建分类") { CreateCategory(); return; }
            ShowCategory(category.Name == "全部表情" ? null : category);
        };
        if (commands is not null && category.Name is not ("全部表情" or "新建分类"))
            ConfigureCategoryButton(button, category);
        if (category.Name == "全部表情")
            button.MouseDoubleClick += (_, e) =>
            {
                if (selectingCategories || e.ChangedButton != MouseButton.Left) return;
                e.Handled = true;
                ToggleCategoryGrid();
            };
        return button;
    }

    private void UpdateCategoryButtons(bool animateEdit)
    {
        sidebarInsertion?.Reset();
        var panel = (Panel)categoryButtons[0].Button.Parent;
        var existing = categoryButtons.ToDictionary(item => item.Category, item => item.Button);
        var order = new[] { categoryButtons[0] }.Concat(library.Categories.Select(item =>
            (Button: existing.TryGetValue(item, out var button) ? button : CreateCategoryButton(item), Category: item)))
            .Append(categoryButtons[categoryButtons.Count - 1]).ToArray();
        var before = CanPlayGalleryMotion && FluentMotion.Enabled(panel) ? categoryButtons.ToDictionary(item => item.Button,
            item => TileMotion.VisualBounds(item.Button, TileMotion.LayoutBounds(item.Button))) : null;
        var kept = order.Select(item => item.Button).ToHashSet();
        var keptNames = order.Select(item => item.Category.Name).ToHashSet(StringComparer.Ordinal);
        var previousNames = categoryButtons.Select(item => item.Category.Name).ToHashSet(StringComparer.Ordinal);
        var viewport = new Rect(SidebarMotionLayer.RenderSize);
        foreach (var (button, category) in categoryButtons)
        {
            if (kept.Contains(button)) continue;
            if (animateEdit && before is not null && !before[button].IsEmpty && !keptNames.Contains(category.Name))
            {
                var bounds = before[button];
                bounds.Location = panel.TranslatePoint(bounds.Location, SidebarMotionLayer);
                if (bounds.IntersectsWith(viewport))
                {
                    var ghost = new Image { Source = TileMotion.Capture(button), Stretch = Stretch.Fill };
                    sidebarExits.Add(ghost, bounds);
                }
            }
            panel.Children.Remove(button);
        }
        for (int i = 1; i < order.Length - 1; i++)
        {
            var button = order[i].Button;
            if (i < panel.Children.Count && panel.Children[i] == button) continue;
            if (button.Parent == panel) panel.Children.Remove(button);
            panel.Children.Insert(i, button);
        }
        categoryButtons.Clear();
        categoryButtons.AddRange(order);
        MarkCategory();
        if (before is null) return;
        panel.UpdateLayout();
        foreach (var (button, category) in order)
        {
            var bounds = TileMotion.LayoutBounds(button);
            Rect InViewport(Rect rect)
            {
                if (!rect.IsEmpty) rect.Location = panel.TranslatePoint(rect.Location, SidebarMotionLayer);
                return rect;
            }
            bool visible = InViewport(bounds).IntersectsWith(viewport);
            if (before.TryGetValue(button, out var earlier))
                TileMotion.Reflow(button, visible || InViewport(earlier).IntersectsWith(viewport) ? earlier : Rect.Empty, bounds, 0);
            else if (animateEdit && visible && !previousNames.Contains(category.Name)) TileMotion.Enter(button);
        }
    }

    private void PulseCategory(string? name)
    {
        if (name is null || !FluentMotion.Enabled(Categories)) return;
        if (categoryButtons.FirstOrDefault(item => item.Category.Name == name).Button is not { } button) return;
        button.ApplyTemplate();
        if (button.Template.FindName("CategoryArrival", button) is Border glow)
            TileMotion.Arrive(glow);
    }

    private void RefreshCategoryToolTips()
    {
        bool enabled = iconsOnly && library.Flag("show_sidebar_tooltip", true);
        foreach (var (button, _) in categoryButtons) ToolTipService.SetIsEnabled(button, enabled);
    }

    private void MarkCategory()
    {
        foreach (var (button, category) in categoryButtons)
            Selector.SetIsSelected(button, selectingCategories ? selectedCategories.Contains(category.Name) :
                (current?.Name ?? "全部表情") == category.Name);
    }

    private void ShowCategory(Category? category)
    {
        bool changed = current?.Name != category?.Name;
        current = category;
        SetSelection(false);
        MarkCategory();
        FilterGallery(categoryChange: changed);
    }

    private void FilterGallery() => FilterGallery(categoryChange: false);

    private void FilterSearch()
    {
        bool animate = GalleryScroll.VerticalOffset < .5 && FluentMotion.VisibleMotion(GalleryPage);
        FilterGallery(categoryChange: false, animateOrder: animate, animateEdit: animate);
    }

    private void FilterGallery(bool categoryChange, bool preserveScroll = false, bool animateOrder = false, bool animateEdit = false)
    {
        var query = Search.Text.Trim();
        bool noTags = filters[0].IsChecked, unclassified = filters[1].IsChecked;
        bool animated = filters[2].IsChecked, still = filters[3].IsChecked;
        if (!preserveScroll) preview.Hide();
        var category = current?.Name;
        bool showAll = category is null && query.Length == 0 && !noTags && !unclassified && animated == still;
        var view = showAll ? library.Images : library.Images.Where(item =>
            (category is null || item.Categories.Contains(category)) &&
            (query.Length == 0 || item.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
             item.Keywords.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) &&
            (!noTags || string.IsNullOrWhiteSpace(item.Keywords)) &&
            (!unclassified || item.Categories.Length == 0) &&
            (animated == still || item.Animated == animated)).ToArray();
        gallery.SetItems(view, categoryChange, preserveScroll, animateOrder, animateEdit);
        RefreshSelection();
    }

    private void SetSelection(bool value) => SetSelectionMode(value ? SelectionMode.Stickers : SelectionMode.None);

    private void SetSelectionMode(SelectionMode mode)
    {
        ResizeTools.Visibility = Visibility.Collapsed;
        SelectionTools.Visibility = Visibility.Visible;
        bool value = mode != SelectionMode.None;
        if (value) preview.Hide();
        selectionMode = mode;
        gallery.ClearSelection();
        selectedCategories.Clear();
        categorySelection.Reset();
        MarkCategory();
        SelectionBar.IsEnabled = value;
        SelectionBar.IsHitTestVisible = value;
        if (value) selectionMotion.Show(() => SelectionBar.Visibility = Visibility.Visible);
        else selectionMotion.Hide(() => SelectionBar.Visibility = Visibility.Collapsed,
            immediate: !GalleryPage.IsVisible);
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        int count = selectingCategories ? selectedCategories.Count : selected.Count;
        SelectionCount.Text = string.Format(UiLanguage.T("已选择 {0} 项"), count);
        SelectionActions.Content = UiLanguage.T(selectingCategories ? "批量删除" : "批量操作");
        SelectionActions.IsEnabled = count > 0;
        if (ResizeTools.Visibility == Visibility.Visible) RefreshResize();
        gallery.ApplySelection();
    }

    private void SelectAllInMode()
    {
        if (selectingCategories)
        {
            selectedCategories.UnionWith(library.Categories.Select(category => category.Name));
            MarkCategory();
        }
        else if (selecting) selected.UnionWith(gallery.Items);
        RefreshSelection();
    }

    private void ToggleCategorySelection(string name, ModifierKeys keys = ModifierKeys.None)
    {
        if (LibraryBusy || !OnGalleryPage || !library.Categories.Any(category => category.Name == name)) return;
        if (!selectingCategories) SetSelectionMode(SelectionMode.Categories);
        categorySelection.Apply(selectedCategories, library.Categories.Select(category => category.Name), name, keys);
        MarkCategory();
        RefreshSelection();
    }

    private void ActivateSticker(Sticker item)
    {
        if (GalleryActionBusy || !OnGalleryPage || selectingCategories) return;
        var keys = SelectionInput.Modifiers;
        if (selecting || SelectionGesture<Sticker>.Requested(keys))
        {
            if (!selecting) SetSelection(true);
            gallery.SelectItem(item, keys);
            RefreshSelection();
            return;
        }
        StickerActivated?.Invoke(item);
    }
}
