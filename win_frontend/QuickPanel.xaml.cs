using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

public partial class QuickPanel : Window
{
    internal const string ThumbnailSizeKey = "quick_panel_thumbnail_size";
    private readonly QuickPanelResults results;
    private readonly VirtualGallery gallery;
    private readonly PreviewPopup preview;
    internal TextBox Search => SearchBox.Input;
    internal PanelWindowLifecycle Presentation { get; }
    internal bool IsDismissing => Presentation.IsDismissing;
    private readonly PanelAppearance appearance;
    internal VirtualGallery Gallery => gallery;
    internal Size RequestedSize { get; private set; }
    internal event Action<Sticker>? StickerActivated;
    internal event Action<int>? ThumbnailSizeChanged;

    internal QuickPanel(LibrarySnapshot library, QuickPanelResults results, bool offscreen = false, LibraryCommands? commands = null)
    {
        this.results = results;
        InitializeComponent();
        SearchBox.Configure(UiLanguage.T("搜索关键词..."), 150, separateActions: true);
        Presentation = new(this, Root, () => Wallpaper.ImageReady);
        ApplySize(library);
        preview = new PreviewPopup(this, commands);
        appearance = new(this, Wallpaper, preview);
        appearance.Apply(library);
        gallery = new VirtualGallery(GalleryScroll, Cards, ReadThumbnailSize(library), GalleryLayout.Quick,
            item => { if (!IsDismissing) StickerActivated?.Invoke(item); }, preview.Schedule, preview.Hide, offscreen, GalleryMotion,
            keepCardsWhenHidden: true);
        gallery.HoverLeft = preview.LeaveCard;
        gallery.SizeChanged += preview.Hide;
        gallery.ZoomChanged += size => ThumbnailSizeChanged?.Invoke(size);
        SearchBox.Submitted += () => RefreshResults(animateSearch: true);
        PreviewKeyDown += (_, e) =>
        {
            if (IsDismissing) { e.Handled = true; return; }
            if (e.Key == Key.Escape) { Dismiss(); e.Handled = true; }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) return;
            SearchBox.CancelPending();
            preview.Hide();
        };
        Closed += (_, _) => { SearchBox.CancelPending(); gallery.Dispose(); preview.Dispose(); Wallpaper.Release(); };
        ResetSearch();
    }

    internal void Dismiss()
    {
        SearchBox.CancelPending();
        preview.Hide();
        Presentation.Dismiss();
    }

    internal void ResetSearch(bool animateSearch = false)
    {
        Search.Clear();
        RefreshResults(animateSearch: animateSearch);
    }

    internal void FocusSearch() => Search.Focus();

    internal void RefreshAppearance(LibrarySnapshot library) => appearance.Apply(library);

    internal static int ReadThumbnailSize(LibrarySnapshot library) => library.Number(ThumbnailSizeKey, 72, 40, 200);

    internal void RefreshFromLibrary(LibrarySnapshot library, int? effectiveThumbnailSize = null, bool resetSearch = false)
    {
        ApplySize(library);
        RefreshAppearance(library);
        gallery.SetSize(effectiveThumbnailSize ?? ReadThumbnailSize(library));
        if (resetSearch) ResetSearch();
        else RefreshResults(preserveScroll: true);
    }

    private void ApplySize(LibrarySnapshot library)
    {
        var size = new Size(library.Number("quick_panel_width", 360, 250, 800),
            library.Number("quick_panel_height", 480, 150, 1000));
        if (size == RequestedSize) return;
        RequestedSize = size;
        Width = size.Width;
        Height = size.Height;
    }

    private void RefreshResults(bool preserveScroll = false, bool animateSearch = false)
    {
        SearchBox.CancelPending();
        var items = results.Find(Search.Text);
        if (preserveScroll && items.Length == gallery.Items.Count &&
            items.Zip(gallery.Items, (first, second) => ReferenceEquals(first, second) ||
                (first with { Categories = second.Categories }) == second &&
                first.Categories.SequenceEqual(second.Categories)).All(equal => equal))
        {
            // The delayed search may still have changed the empty-state label.
            UpdateEmpty(items.Length);
            return;
        }
        preview.Hide();
        bool animate = animateSearch && GalleryScroll.VerticalOffset < .5 && FluentMotion.VisibleMotion(GalleryScroll);
        gallery.SetItems(items, preserveScroll: preserveScroll, animateOrder: animate, animateEdit: animate);
        UpdateEmpty(items.Length);
    }

    private void UpdateEmpty(int count)
    {
        Empty.Text = string.IsNullOrWhiteSpace(Search.Text) ? UiLanguage.T("暂无最近使用记录") : UiLanguage.T("没有找到匹配的表情");
        Empty.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
