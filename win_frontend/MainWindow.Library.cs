using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

public partial class MainWindow
{
    private readonly OperationScope galleryWork = new();
    private readonly OperationScope inboxWork = new();
    private readonly ImportQueue imports;
    private InsertionCue? sidebarInsertion;
    private LibraryEditPreview? pendingEdit;
    private bool busy => galleryWork.IsBusy;
    internal bool Refurbishing { get; set; }
    private bool GalleryActionBusy => busy || savingSettings || Pages.HasBlockingOperation;
    internal bool LibraryBusy => Refurbishing || GalleryActionBusy;
    internal bool HasPendingWrite => LibraryBusy || inboxWork.IsBusy || imports.IsRunning;
    private bool CanQueueImport => commands is not null && (imports.IsRunning || !LibraryBusy);
    internal event Action<LibrarySnapshot>? LibraryChanged;
    internal event Action? ImagesResized;

    internal async Task RecordRecent(Sticker sticker, int limit)
    {
        if (commands is null) return;
        var response = await commands.Run(new("recent", [sticker.Path], Limit: limit), reload: false);
        if (response.Result.Recent is { } recent)
        {
            // Recents used to piggyback on a later settings-triggered gallery reload.
            // Apply their own result without resetting the gallery or its selection.
            preferences.Accept(preferences.Saved with { Recent = recent });
            library = DisplayLibrary();
        }
    }

    private void EnableLibraryActions()
    {
        ResizeLabel.Text = UiLanguage.F("最大边长（1–{0} px）", ImportImageSize.MaxSide);
        System.Windows.Automation.AutomationProperties.SetName(ResizeSide, ResizeLabel.Text);
        ResizeDefault.Content = UiLanguage.T("设为默认导入尺寸");
        ResizeApply.Content = UiLanguage.T("确定");
        ResizeCancel.Content = UiLanguage.T("取消");
        ResizeSide.TextChanged += (_, _) => UpdateResize();
        ResizeSide.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && ResizeApply.IsEnabled) { e.Handled = true; ApplyResize(); }
        };
        ResizeApply.Click += (_, _) => ApplyResize();
        ResizeCancel.Click += (_, _) => CloseResize();
        SelectionActions.Visibility = Visibility.Visible;
        SelectionActions.Click += (_, _) =>
        {
            if (selectingCategories) { DeleteSelectedCategories(); return; }
            var menu = CardMenu(selected.ToArray());
            menu.PlacementTarget = SelectionActions;
            menu.IsOpen = true;
        };
        gallery.ContextMenuFor = item =>
        {
            if (selectingCategories) return null;
            var menu = CardMenu(selecting && selected.Count != 0 ? selected.ToArray() : [item]);
            menu.Placement = PlacementMode.MousePoint;
            return menu;
        };
        gallery.EnableReorder(GalleryInsertionLayer, () => !LibraryBusy && selectionMode == SelectionMode.None, (from, target, after) =>
        {
            string source = gallery.Items[from].Path, anchor = gallery.Items[target].Path;
            // A drop at its existing full-library position is not an edit.
            // Do not send it to storage merely because the gallery uses a subset.
            if (LibraryOrder.IsAnchorNoOp(library.Images, source, anchor, after,
                item => item.Path, LibraryImagePaths.Comparer)) return;
            Run(new("order_anchor", [source, anchor],
                Kind: after ? "after" : "before"), UiLanguage.T("表情排序"));
        });
        EnableCategoryInsertion();
        ConfigureDrop(GalleryPage, () => current?.Name);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Handled || !OnGalleryPage || Search.IsKeyboardFocusWithin || ResizeSide.IsKeyboardFocusWithin) return;
            if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && CanQueueImport)
            {
                e.Handled = true;
                ImportClipboard();
            }
            else if (e.Key == Key.Delete && !LibraryBusy && (selected.Count > 0 || selectedCategories.Count > 0))
            {
                e.Handled = true;
                if (selectingCategories) DeleteSelectedCategories();
                else Delete(selected.ToArray());
            }
        };
    }

    private async void Run(LibraryCommand command, string title, bool reload = true, string? nextCategory = null,
        Action<LibraryResult>? completed = null, (string Title, string Detail)? activity = null, bool preserveGallery = false)
    {
        if (await RunAction(command, title, reload, nextCategory, activity: activity,
                preserveGallery: preserveGallery) is not { } result) return;
        ReportActionWarnings(result);
        completed?.Invoke(result);
    }

    private async Task<LibraryResult?> RunAction(LibraryCommand command, string title, bool reload = true,
        string? nextCategory = null, bool inlineErrors = false,
        (string Title, string Detail)? activity = null, bool background = false, bool preserveGallery = false)
    {
        if (LibraryBusy || commands is null || (background && inboxWork.IsBusy)) return null;
        bool reordering = command.Action is "order" or "order_anchor" or "order_edge" or "category_order";
        bool animateEdit = command.Action is "create_category" or "remove_category" or "remove_categories" or "add" or "move" or "remove" or
            "delete" or "import_zip" or "import_inbox";
        var orderAction = command.Action is "order_anchor" or "order_edge" ? "order" : reordering ? command.Action : null;
        var optimistic = reload && !background ? LibraryEditPreview.For(command) : null;
        bool showBusy = !background && !reordering && !animateEdit;
        using var operation = (background ? inboxWork : galleryWork).Begin(LeavePolicy.FinishBeforeLeaving);
        if (!background) preview.Hide();
        if (showBusy) PageArea.IsEnabled = false;
        IProgress<LibraryProgress>? progress = null;
        if (activity is { } display)
        {
            ActivityProgress.Begin(display.Title, display.Detail);
            progress = operation.Progress(ActivityProgress.Report);
        }
        else if (showBusy) BusyProgress.Visibility = Visibility.Visible;
        try
        {
            if (optimistic is not null)
            {
                pendingEdit = optimistic;
                ApplyPreferences(nextCategory, updateSettings: false, preserveSelection: true, orderAction, animateEdit,
                    publish: false, playPendingArrival: true);
            }
            var response = await commands.Run(command, reload, progress: progress);
            operation.StopReporting();
            if (optimistic is not null && response.Result.Error is { } rejected) throw new InvalidOperationException(rejected);
            if (optimistic is not null) pendingEdit = null;
            if (response.Snapshot is { } snapshot)
            {
                if (command.Action == "resize" && response.Result.LibraryChanged)
                {
                    gallery.InvalidateThumbnails();
                    ImagesResized?.Invoke();
                }
                string? arrival = optimistic is null && command.Action is ("add" or "move") && response.Result.Count > 0 ? command.Value : null;
                AcceptSnapshot(snapshot, nextCategory, command.Action is "settings" or "set_wallpaper" or "clear_wallpaper",
                    preserveSelection: background || preserveGallery || reordering, orderAction: orderAction,
                    animateEdit: animateEdit, arrival: arrival);
            }
            else if (optimistic is not null)
                ApplyPreferences(null, updateSettings: false, preserveSelection: true, orderAction, animateEdit, publish: false);
            return response.Result;
        }
        catch (Exception error)
        {
            if (optimistic is not null)
            {
                pendingEdit = null;
                ApplyPreferences(null, updateSettings: false, preserveSelection: true, orderAction, animateEdit, publish: false);
            }
            operation.StopReporting();
            var message = error.Message.Split(['\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            if (background) Trace.TraceWarning("{0}: {1}", title, message ?? error.Message);
            else
            {
                if (activity is not null) ActivityProgress.Dismiss();
                ReportIssue(title, message ?? error.Message, MessageBoxImage.Error, inlineErrors || reordering);
            }
            return null;
        }
        finally
        {
            if (activity is not null) ActivityProgress.Dismiss();
            if (showBusy)
            {
                PageArea.IsEnabled = true;
                BusyProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ReportActionWarnings(LibraryResult result)
    {
        if (result.Warnings is { Length: > 0 } || result.Failed > 0)
            ReportIssue(UiLanguage.T("部分文件处理失败"), string.Join(Environment.NewLine, result.Warnings is { Length: > 0 } warnings
                ? warnings : [UiLanguage.F("失败 {0} 项", result.Failed)]), MessageBoxImage.Warning, inline: false);
    }

    private void ReportIssue(string title, string message, MessageBoxImage severity, bool inline)
    {
        if (inline) GalleryNotice.Show(title, message, warning: true);
        else if (!offscreen) FluentDialog.ShowMessage(this, library, title, message, severity);
        else Trace.TraceWarning($"{title}: {message}");
    }

    internal void AcceptSnapshot(LibrarySnapshot snapshot, string? nextCategory, bool updateSettings, bool preserveSelection = false,
        string? orderAction = null, bool animateEdit = false, string? arrival = null)
    {
        preferences.Accept(snapshot);
        ApplyPreferences(nextCategory, updateSettings, preserveSelection, orderAction, animateEdit, arrival);
    }

    internal void AcceptRefurbishedLibrary(LibrarySnapshot snapshot)
    {
        gallery.InvalidateThumbnails();
        ImagesResized?.Invoke();
        AcceptSnapshot(snapshot, null, updateSettings: false, preserveSelection: true);
    }

    private void ApplyPreferences(string? nextCategory, bool updateSettings, bool preserveSelection = false,
        string? orderAction = null, bool animateEdit = false, string? arrival = null, bool publish = true,
        bool playPendingArrival = false)
    {
        var previousCategory = current?.Name;
        var name = nextCategory ?? current?.Name;
        var previous = library;
        library = DisplayLibrary();
        current = library.Categories.FirstOrDefault(category => category.Name == name);
        bool rebuildSidebar = !previous.Categories.SequenceEqual(library.Categories);
        if (updateSettings)
        {
            RefreshAppearance();
            Topmost = library.Flag("always_on_top", true);
            multiSelectButton.Visibility = library.Flag("show_multi_select_button", true) ? Visibility.Visible : Visibility.Collapsed;
            settingsButton.Visibility = library.Flag("show_setting_button", true) ? Visibility.Visible : Visibility.Collapsed;
            bool previousMode = gridCategories;
            int previousWidth = PreferredSidebarWidth(previous);
            gridCategories = library.Flag("sidebar_is_grid_mode", false);
            if (previousMode != gridCategories || previousWidth != PreferredSidebarWidth(library))
            {
                SetSidebarWidth();
                rebuildSidebar = true;
            }
            rebuildSidebar |= gridCategories ? CategoryGridSize(previous) != CategoryGridSize(library)
                : previous.Number("sidebar_icon_size", 20, 12, 40) != library.Number("sidebar_icon_size", 20, 12, 40);
            gallery.SetSize(library.Number("thumbnail_size", 120, 40, 300));
        }
        if (!updateSettings && !preserveSelection) SetSelection(false);
        else if (preserveSelection && selected.Count > 0)
        {
            var paths = selected.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            selected.Clear();
            selected.UnionWith(library.Images.Where(item => paths.Contains(item.Path)));
        }
        if (selectingCategories) selectedCategories.IntersectWith(library.Categories.Select(category => category.Name));
        if (rebuildSidebar && !updateSettings && (animateEdit || orderAction == "category_order"))
            UpdateCategoryButtons(animateEdit);
        else if (rebuildSidebar) BuildCategories();
        else MarkCategory();
        if (updateSettings)
        {
            RefreshCategoryToolTips();
            if (selectingCategories) RefreshSelection();
        }
        bool changedView = animateEdit && current?.Name != previousCategory;
        bool showMotion = CanPlayGalleryMotion;
        if (!updateSettings) FilterGallery(categoryChange: changedView && showMotion,
            preserveScroll: !changedView && (preserveSelection || animateEdit),
            animateOrder: showMotion && orderAction == "order", animateEdit: showMotion && animateEdit && !changedView);
        if (showMotion) PulseCategory(playPendingArrival ? pendingEdit?.Arrival : arrival);
        if (Pages.Page is ExchangePage exchange) exchange.SetCanExportSelected(library.Categories.Length > 0);
        if (publish) LibraryChanged?.Invoke(preferences.Saved);
    }

    private LibrarySnapshot DisplayLibrary()
    {
        var committed = preferences.Effective;
        return pendingEdit?.Apply(committed) ?? committed;
    }

    internal void RefreshAppearance()
    {
        appearance.Apply(library, preferences.Effective);
        UpdateWallpaperSettings(Wallpaper.HasImage);
        MenuPalette.Apply(library);
    }

    private void ConfigureDrop(UIElement target, Func<string?> category)
    {
        bool isGallery = target == GalleryPage;
        string? ClassificationTarget() => !isGallery && OnGalleryPage && !LibraryBusy ? category() : null;
        target.AllowDrop = true;
        target.DragEnter += UpdateEffect;
        target.DragOver += UpdateEffect;
        void UpdateEffect(object sender, DragEventArgs e)
        {
            bool canCopy = (e.AllowedEffects & DragDropEffects.Copy) != 0;
            if (e.Data.GetDataPresent(VirtualGallery.InternalDragFormat, autoConvert: false))
            {
                e.Effects = canCopy && ClassificationTarget() is not null ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
                return;
            }
            if (!e.Data.GetDataPresent(DataFormats.FileDrop) &&
                !ClipboardImageSource.MayContainDropLink(e.Data) && !e.Data.GetDataPresent(DataFormats.Bitmap)) return;
            e.Effects = canCopy && CanQueueImport ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }
        target.Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(VirtualGallery.InternalDragFormat, autoConvert: false))
            {
                e.Handled = true;
                e.Effects = DragDropEffects.None;
                if ((e.AllowedEffects & DragDropEffects.Copy) == 0 || ClassificationTarget() is not { } destination ||
                    e.Data.GetData(VirtualGallery.InternalDragFormat, autoConvert: false) is not string path ||
                    gallery.FindByPath(path) is not { } source)
                    return;
                e.Effects = DragDropEffects.Copy;
                if (!source.Categories.Contains(destination))
                    Run(new("add", [source.Path], Value: destination), UiLanguage.T("添加到分类夹"), preserveGallery: true,
                        completed: result =>
                        {
                            if (result is { Error: null, Failed: 0 })
                                GalleryNotice.Show(UiLanguage.T("添加成功"), UiLanguage.F("已快速添加到分类夹 '{0}'", destination), slideFromRight: true);
                        });
                return;
            }
            if (!CanQueueImport || (e.AllowedEffects & DragDropEffects.Copy) == 0) return;
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            var links = ClipboardImageSource.FindDropLinks(e.Data);
            if (paths is not { Length: > 0 } && links.Length == 0)
            {
                if (e.Data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
                {
                    e.Handled = true; e.Effects = DragDropEffects.Copy;
                    _ = ImportBitmap(bitmap, category());
                }
                return;
            }
            e.Handled = true;
            e.Effects = DragDropEffects.Copy;
            _ = ImportDrop(paths ?? [], links, category());
        };
    }

    internal Task ImportDrop(string[] paths, Uri[] links, string? category)
    {
        var tasks = new List<Task>(links.Length + 1) { ImportFiles(paths, category) };
        tasks.AddRange(links.Select(link => ImportLink(link, category)));
        return Task.WhenAll(tasks);
    }

    private void CreateCategory()
    {
        if (FluentDialog.AskText(this, library, UiLanguage.T("新建分类夹"), UiLanguage.T("请输入分类夹名称：")) is { } name)
            Run(new("create_category", Value: name), UiLanguage.T("新建分类夹"));
    }

    private void ConfigureCategoryButton(Button button, Category category)
    {
        var name = category.Name;
        var menu = new FluentMenu(MenuPalette) { Placement = PlacementMode.MousePoint };
        var heading = CategoryIcon.Label(category, menu, wrap: false);
        heading.Margin = new Thickness(18, 2, 16, 6);
        System.Windows.Documents.TextElement.SetFontWeight(heading, FontWeights.SemiBold);
        menu.Heading = heading;
        menu.AddItem(UiLanguage.T("批量选择"), () => ToggleCategorySelection(name));
        menu.AddSeparator();
        menu.AddItem(UiLanguage.T("重命名"), () =>
        {
            if (FluentDialog.AskText(this, library, UiLanguage.T("重命名"), UiLanguage.T("请输入新的分类夹名称："), name) is { Length: > 0 } replacement &&
                replacement != name)
                Run(new("rename_category", Category: name, Value: replacement), UiLanguage.T("重命名"),
                    nextCategory: current?.Name == name ? replacement : null);
        });
        menu.AddItem(UiLanguage.T("自定义 Emoji 图标"), () =>
        {
            if (FluentDialog.AskText(this, library, UiLanguage.T("自定义图标"), UiLanguage.T("请输入一个 Emoji 表情："), category.Icon ?? "") is { Length: > 0 } icon)
                Run(new("category_icon", Category: name, Value: icon), UiLanguage.T("自定义 Emoji 图标"));
        });
        menu.AddItem(UiLanguage.T("恢复默认图标"), () => Run(new("category_icon", Category: name), UiLanguage.T("恢复默认图标")));
        menu.AddSeparator();
        menu.AddItem(UiLanguage.T("导出此分类夹..."), () => ExportFiles(library.Images.Where(item => item.Categories.Contains(name)).ToArray()));
        menu.AddSeparator();
        menu.AddItem(UiLanguage.T("删除分类夹"), () =>
        {
            var dialog = new FluentDialog(this, library, UiLanguage.T("删除确认"));
            dialog.AddMessage(UiLanguage.F("即将删除分类夹：'{0}'\n此操作不可逆。", name));
            var images = dialog.AddCheckBox(UiLanguage.T("是否同时彻底删除该分类夹内所含的表情？"), new Thickness(0, 12, 0, 0));
            dialog.Button(UiLanguage.T("确定"), () => dialog.DialogResult = true);
            dialog.Button(UiLanguage.T("取消"), dialog.Close, primary: true);
            if (dialog.ShowModal() == true)
                Run(new("remove_category", Category: name, DeleteImages: images.IsChecked == true), UiLanguage.T("删除分类夹"));
        });
        button.ContextMenu = menu;
        button.ContextMenuOpening += (_, e) => { if (selectingCategories) e.Handled = true; };
        ConfigureDrop(button, () => name);
        ConfigureCategoryOrder(button, category);
    }

    private const string CategoryDrag = "SuzuEmojy.Windows.Category";

    private void EnableCategoryInsertion()
    {
        var cue = sidebarInsertion = new InsertionCue(SidebarInsertionLayer);
        Func<int, Rect> bounds = index => TileMotion.LayoutBounds(categoryButtons[index].Button);
        cue.Bind(SidebarScroll, CategoryDrag, DragDropEffects.Move,
            name => Array.FindIndex(library.Categories, item => item.Name == name), viewportPoint =>
        {
            if (LibraryBusy || selectingCategories) return null;
            var panel = (Panel)categoryButtons[0].Button.Parent;
            var pointer = SidebarScroll.TranslatePoint(viewportPoint, panel);
            if (bounds(0).Contains(pointer) || bounds(categoryButtons.Count - 1).Contains(pointer)) return null;
            int count = library.Categories.Length;
            var slot = panel switch
            {
                ResponsiveTilePanel { InsertionGrid: { } grid } =>
                    InsertionSlot.NearGrid(pointer, 1, count, grid.Columns, grid.RowStride, 0, bounds),
                ResponsiveTilePanel => null,
                _ => InsertionSlot.Near(pointer, 1, count, false, bounds),
            };
            return slot is { } gap ? new(panel, gap with { Index = gap.Index - 1 }) : null;
        }, (from, to) => Run(new("category_order", Categories: InsertionSlot.Move(library.Categories.Select(item => item.Name), from, to)),
            UiLanguage.T("分类夹排序")));
    }

    private void ConfigureCategoryOrder(Button button, Category category) =>
        DragPreview.Attach(button, () => new(new DataObject(CategoryDrag, category.Name),
            DragDropEffects.Move, DragPreview.ForCategory(button, category)), finished: () => sidebarInsertion?.Reset(),
            allowed: () => !LibraryBusy && !selectingCategories);

    internal LibraryCommand? SelectedCategoryDeletion() => selectingCategories && selectedCategories.Count > 0
        ? new("remove_categories", Categories: library.Categories.Select(category => category.Name).Where(selectedCategories.Contains).ToArray()) : null;

    private void DeleteSelectedCategories()
    {
        if (LibraryBusy || !OnGalleryPage || SelectedCategoryDeletion() is not { Categories: { } names } command) return;
        if (FluentDialog.Confirm(this, library, UiLanguage.T("删除确认"),
            UiLanguage.T("删除分类夹") + ":\n" + string.Join("\n", names)))
            Run(command, UiLanguage.T("删除分类夹"));
    }

    private bool resizeFromSelection;
    private ImageDetails? resizeOriginal;

    private void ResizeImages(Sticker[] items)
    {
        if (LibraryBusy) return;
        resizeFromSelection = selecting;
        if (!selecting) SetSelection(true);
        if (selected.Count == 0) gallery.SelectItem(items[0], ModifierKeys.None);
        SelectionTools.Visibility = Visibility.Collapsed;
        ResizeTools.Visibility = Visibility.Visible;
        ResizeDefault.IsChecked = false;
        ResizeSide.Text = (ImportImageSize.Configured(library.Settings) ?? ImportImageSize.MaxSide).ToString();
        RefreshSelection();
        ResizeSide.Focus();
        ResizeSide.SelectAll();
    }

    private void CloseResize()
    {
        ResizeTools.Visibility = Visibility.Collapsed;
        SelectionTools.Visibility = Visibility.Visible;
        if (!resizeFromSelection) SetSelection(false);
    }

    private async void RefreshResize()
    {
        resizeOriginal = null;
        UpdateResize();
        if (selected.Count != 1) return;
        var item = selected.Single();
        try
        {
            var size = await Task.Run(() => ImageDetails.Read(item.Path, default));
            if (selected.Count != 1 || !selected.Contains(item)) return;
            resizeOriginal = size;
            UpdateResize();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        { ReportIssue(UiLanguage.T("调整图片尺寸"), e.Message, MessageBoxImage.Warning, inline: true); }
    }

    private void UpdateResize()
    {
        bool valid = int.TryParse(ResizeSide.Text, out int limit) && limit is >= 1 and <= ImportImageSize.MaxSide;
        ResizeSide.Tag = valid ? null : "True";
        ResizeApply.IsEnabled = valid && selected.Count > 0;
        ResizeDimensions.Text = SelectionCount.Text;
        if (!valid || resizeOriginal is not { } size) return;
        var (w, h) = ImportImageSize.Target(size.Width, size.Height, limit);
        ResizeDimensions.Text = $"{size.Width} × {size.Height}  →  {w} × {h}";
    }

    private async void ApplyResize()
    {
        int limit = int.Parse(ResizeSide.Text);
        var paths = selected.Select(item => item.Path).ToArray();
        if (await ResizeSelected(paths, limit, ResizeDefault.IsChecked == true) is not null) CloseResize();
    }

    private void ShowResizePage()
    {
        if (!OnGalleryPage || LibraryBusy || commands is null) return;
        var page = new ResizePage(library, MenuPalette, preview, ResizeSelected, offscreen);
        OpenPage(new(UiLanguage.T("调整图片尺寸"), page, Leave: page.Leave, Work: galleryWork), imageToolsButton);
    }

    private async Task<LibrarySnapshot?> ResizeSelected(string[] paths, int limit, bool save)
    {
        var title = UiLanguage.T("调整图片尺寸");
        var result = await RunAction(new("resize", paths, Limit: limit), title, preserveGallery: true, inlineErrors: true,
            activity: paths.Length > 1 ? (title, UiLanguage.F("已选择 {0} 项", paths.Length)) : null);
        if (result is null) return null;
        if (result.Failed > 0)
            ReportIssue(title, string.Join(Environment.NewLine, result.Warnings!), MessageBoxImage.Warning, inline: true);
        if (save && result.Failed == 0)
        {
            settingsPage = null;
            SaveSettings(new() { [ImportImageSize.Setting] = limit });
        }
        return library;
    }

    private FluentMenu CardMenu(Sticker[] items)
    {
        preview.Hide();
        var menu = new FluentMenu(MenuPalette);
        if (items.Length == 0) return menu;
        var paths = items.Select(item => item.Path).ToArray();
        var source = current?.Name;
        var destinations = library.Categories.Where(item => item.Name != source).ToArray();
        void AddDestinations(string action, string title)
        {
            menu.AddSubmenu(title, submenu =>
            {
                foreach (var destination in destinations)
                    submenu.AddItem(destination.Name, () =>
                    {
                        if (OnGalleryPage && current?.Name == source)
                            Run(new(action, paths, source, destination.Name), title);
                    }, category: destination);
            });
        }
        AddDestinations("add", UiLanguage.T("添加到分类夹"));
        if (source is { } category)
        {
            AddDestinations("move", UiLanguage.T("移动到分类夹"));
            if (items.Length == 1)
                menu.AddItem(UiLanguage.F("设为 '{0}' 的分类夹图标", category),
                    () => Run(new("category_icon", paths, category), UiLanguage.T("设置分类夹图标")), category: current);
            menu.AddItem(UiLanguage.F("从分类夹 '{0}' 移出", category), () => Run(new("remove", paths, category), UiLanguage.T("从分类夹移出")), category: current);
        }
        menu.AddSeparator();
        void Tags(string action, string title, string label, string previous = "")
        {
            if (FluentDialog.AskText(this, library, title, label, previous, allowEmpty: true) is { } tags)
                Run(new(action, paths, Value: tags), title);
        }
        if (items.Length == 1 && !selecting)
        {
            menu.AddItem(UiLanguage.T("设置/修改关键词..."), () => Tags("tags", UiLanguage.T("设置关键词"), UiLanguage.T("输入关键词 (多个词用空格隔开):"), items[0].Keywords));
            menu.AddItem(UiLanguage.T("批量选择..."), () => { SetSelection(true); gallery.SelectItem(items[0], ModifierKeys.None); RefreshSelection(); });
        }
        else
        {
            menu.AddItem(UiLanguage.T("批量添加关键词..."), () => Tags("add_tags", UiLanguage.T("批量添加关键词"), UiLanguage.T("请输入关键词：")));
            menu.AddItem(UiLanguage.T("批量移除关键词..."), () => Tags("remove_tags", UiLanguage.T("批量移除关键词"), UiLanguage.T("请输入关键词：")));
        }
        menu.AddItem(UiLanguage.T("调整图片尺寸"), () => ResizeImages(items));
        menu.AddItem(UiLanguage.T("移到最前"), () => Run(new("order_edge", paths, Kind: "front"), UiLanguage.T("表情排序")));
        menu.AddItem(UiLanguage.T("移到最后"), () => Run(new("order_edge", paths, Kind: "back"), UiLanguage.T("表情排序")));
        menu.AddSeparator();
        menu.AddItem(items.Length == 1 ? UiLanguage.T("彻底删除此表情") : UiLanguage.T("批量删除"), () => Delete(items));
        menu.AddItem(UiLanguage.T("导出..."), () => ExportFiles(items));
        if (items.Length == 1)
        {
            menu.AddSeparator();
            menu.AddItem(UiLanguage.T("在资源管理器中显示"), () => Reveal(items[0].Path));
            menu.AddItem(UiLanguage.T("复制文件路径"), () =>
            {
                try { Clipboard.SetText(items[0].Path); }
                catch (System.Runtime.InteropServices.ExternalException) { FluentDialog.ShowMessage(this, library, UiLanguage.T("复制失败"), UiLanguage.T("无法复制文件路径")); }
            });
        }
        return menu;
    }

    private void Reveal(string path)
    {
        try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
        catch (System.ComponentModel.Win32Exception error) { FluentDialog.ShowMessage(this, library, UiLanguage.T("在资源管理器中显示"), error.Message); }
    }

    private void Delete(Sticker[] items)
    {
        if (items.Length == 0) return;
        if (!FluentDialog.Confirm(this, library, UiLanguage.T("确认删除"), UiLanguage.F("确定要彻底删除这 {0} 张表情吗？", items.Length))) return;
        Run(new("delete", items.Select(item => item.Path).ToArray()), UiLanguage.T("确认删除"));
    }

    private string? ChooseFolder(string title) => FolderPicker.Choose(this, title);

    private void ExportFiles(Sticker[] items)
    {
        if (items.Length > 0 && ChooseFolder(UiLanguage.T("选择导出目录")) is { } folder)
            Run(new("export_files", items.Select(item => item.Path).ToArray(), Value: folder), UiLanguage.T("导出..."), reload: false,
                completed: result => FluentDialog.ShowMessage(this, library, UiLanguage.T("导出完成"), UiLanguage.F("成功导出 {0} 张表情", result.Count)));
    }

    internal Task ImportFiles(string[] paths, string? category)
    {
        if (paths.Length == 0 || !CanQueueImport) return Task.CompletedTask;
        return imports.Enqueue(new(new("import", paths.ToArray(), category, WeChatResourceId:
            paths.Length == 1 && !Directory.Exists(paths[0]) ? StandardWeChatIdentity : null), paths.Any(Directory.Exists)));
    }

    internal Task ImportLink(Uri link, string? category) => CanQueueImport
        ? imports.Enqueue(new(new("import_link", Category: category, Value: link.AbsoluteUri))) : Task.CompletedTask;

    private void UpdateImportQueueCount(int waiting)
    {
        ActivityProgress.SetWaiting(waiting);
        if (waiting > 0 && ActivityProgress.Visibility != Visibility.Visible)
            GalleryNotice.Show(UiLanguage.T("已加入导入队列"), UiLanguage.F("等待中的任务：{0}", waiting));
    }

    private async Task RunImport(ImportRequest request)
    {
        var writer = commands!;
        var title = request.IsLink ? UiLanguage.T("下载失败") : UiLanguage.T("导入失败");
        using var operation = galleryWork.Begin(LeavePolicy.CancelAndWait, ActivityProgress.ShowCancelling);
        GalleryNotice.Dismiss();
        if (request.IsLink)
            ActivityProgress.Begin(UiLanguage.T("正在下载"), UiLanguage.T("正在从网络获取图片，请稍候…"), Cancel, imports.WaitingCount);
        else
            ActivityProgress.Begin(UiLanguage.T("正在导入"), request.ContainsFolder ? UiLanguage.T("正在扫描目录…") :
                UiLanguage.F("准备导入 {0} 个文件…", request.FileCount), Cancel, imports.WaitingCount);
        LibraryResult? result = null;
        string? error = null;
        try
        {
            var response = await writer.Run(request.Command, reload: true, cancellation: operation.Token,
                progress: operation.Progress(update =>
                {
                    if (!operation.Token.IsCancellationRequested) ActivityProgress.Report(update);
                }));
            operation.StopReporting();
            if (response.Snapshot is { } snapshot)
                AcceptSnapshot(snapshot, null, updateSettings: false, preserveSelection: true, animateEdit: true);
            result = response.Result;
            error = result.Error;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            // The write was cancelled before acquiring the library command gate.
            result = new(0, 0, 0, null, null, null, null, Cancelled: 1);
        }
        catch (Exception failure)
        {
            error = failure.Message.Split(['\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? failure.Message;
        }
        finally { ActivityProgress.Dismiss(); }
        if (request.Command.Action == "wx_drag" || request.Command.WeChatResourceId is not null)
        {
            WeChatOleDiagnostics?.Invoke($"微信导入结果：成功 {result?.Count ?? 0}，跳过 {result?.Skipped ?? 0}，失败 {result?.Failed ?? 0}。");
            if (error is not null) WeChatOleDiagnostics?.Invoke("微信导入失败：" + error);
            foreach (string warning in result?.Warnings ?? []) WeChatOleDiagnostics?.Invoke("微信导入警告：" + warning);
        }
        if (error is not null) ReportIssue(title, error, MessageBoxImage.Error, inline: !request.ContainsFolder);
        else if (result is not null)
            ShowImportResult(result, request.IsBatch);

        void Cancel() => galleryWork.RequestCancel();
    }

    internal async Task<bool> ImportInbox(InboxFile[] ready)
    {
        if (LibraryBusy || inboxWork.IsBusy || commands is null || GalleryScroll.IsMiddleScrolling || ready.Length == 0 ||
            (IsVisible && !OnGalleryPage))
            return false;
        var result = await RunAction(new("import_inbox", InboxFiles: ready), UiLanguage.T("收件箱自动导入"), background: true);
        if (result is { Count: > 0 } && OnGalleryPage)
            GalleryNotice.Show(UiLanguage.T("收件箱自动导入完成"), UiLanguage.F("成功添加 {0} 个表情包", result.Count), slideFromRight: true);
        if (result?.Warnings is { Length: > 0 } warnings) Trace.TraceWarning("Inbox: {0}", string.Join(Environment.NewLine, warnings));
        return true;
    }

    private void ShowImportResult(LibraryResult result, bool batch)
    {
        if (result.Cancelled > 0)
        {
            GalleryNotice.Show(UiLanguage.T("导入已取消"), UiLanguage.T("已完成的图片已保留\n") + FormatImportResult(result));
            return;
        }
        if (result.FolderStats is { } stats)
        {
            ShowFolderImportResult(result, stats);
        }
        else if (result.Failed > 0 || result.Warnings is { Length: > 0 })
        {
            // A mixed batch still reports the images that were actually added.
            var summary = FormatImportResult(result);
            if (result.Warnings is { Length: > 0 } warnings)
                summary += Environment.NewLine + string.Join(Environment.NewLine, warnings);
            GalleryNotice.Show(UiLanguage.T("部分文件处理失败"), summary, warning: true);
        }
        else if (batch) GalleryNotice.Show(UiLanguage.T("导入完成"), FormatImportResult(result), slideFromRight: result.Count > 0);
        else if (result.Count > 0) GalleryNotice.Show(UiLanguage.T("导入完成"), UiLanguage.F("成功添加了 {0} 个表情包", result.Count), slideFromRight: true);
        else if (result.Skipped > 0) GalleryNotice.Show(UiLanguage.T("导入完成"), UiLanguage.T("该图片已存在，已跳过保存"));
    }

    private static string FormatImportResult(LibraryResult result) =>
        UiLanguage.F("成功导入 {0} 张，跳过 {1} 张，失败 {2} 张。", result.Count, result.Skipped, result.Failed);

    internal static string FormatFolderImportResult(LibraryResult result, FolderImportStats stats)
    {
        var details = new List<string>
        {
            UiLanguage.F("目录：{0}", stats.FolderName),
            UiLanguage.F("扫描文件总数：{0}", stats.TotalFiles),
            UiLanguage.F("其中图片文件：{0}", stats.ImageCount),
            UiLanguage.F("成功导入：{0}", result.Count),
            UiLanguage.F("重复跳过：{0}", result.Skipped),
            UiLanguage.F("解析失败：{0}", result.Failed),
            UiLanguage.F("忽略非图片文件：{0}", stats.NonImages),
            UiLanguage.F("扫描子目录：{0}", stats.Subdirs),
        };
        if (stats.Issues is { Length: > 0 } issues)
        {
            details.Add("");
            details.AddRange(issues);
            if (stats.IssueCount > issues.Length) details.Add(UiLanguage.F("另有 {0} 条错误", stats.IssueCount - issues.Length));
        }
        return string.Join(Environment.NewLine, details);
    }

    private void ShowFolderImportResult(LibraryResult result, FolderImportStats stats)
    {
        if (offscreen) return;
        var dialog = new FluentDialog(this, library, UiLanguage.T("目录导入完成"), 480);
        dialog.AddMessage(FormatFolderImportResult(result, stats));
        dialog.Button(UiLanguage.T("确定"), dialog.Close, primary: true);
        dialog.ShowModal();
    }

    private void ShowPackageImportResult(LibraryResult result)
    {
        if (!offscreen) FluentDialog.ShowMessage(this, library, UiLanguage.T("导入完成"), FormatImportResult(result));
    }

    private async void ImportClipboard()
    {
        try { await ImportClipboardData(Clipboard.GetDataObject(), Clipboard.GetImage); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        { ReportIssue(UiLanguage.T("导入失败"), error.Message, MessageBoxImage.Error, inline: true); }
    }

    internal async Task ImportClipboardData(IDataObject? data, Func<BitmapSource?> getBitmap)
    {
        if (!CanQueueImport || !OnGalleryPage) return;
        var category = current?.Name;
        if (data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
        {
            await ImportFiles(paths, category);
            return;
        }
        if (ClipboardImageSource.FindLink(data?.GetData(DataFormats.Html) as string,
            (data?.GetData(DataFormats.UnicodeText) ?? data?.GetData(DataFormats.Text)) as string) is { } link)
        {
            await ImportLink(link, category);
            return;
        }
        if (getBitmap() is not { } bitmap) return;

        await ImportBitmap(bitmap, category);
    }

    private async Task ImportBitmap(BitmapSource bitmap, string? category)
    {
        string? temp = null;
        try
        {
            var staged = Path.Combine(Path.GetTempPath(), $"suzu-{Guid.NewGuid():N}.png");
            using (var stream = File.Open(staged, FileMode.CreateNew))
            {
                temp = staged; // Only clean up a file this import actually created.
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            }
            await ImportFiles([temp], category);
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
