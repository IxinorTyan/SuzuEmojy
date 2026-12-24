using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows;

public partial class ResizePage : UserControl
{
    private readonly FluentChoice category;
    private readonly VirtualGallery gallery;
    private readonly PreviewPopup preview;
    private HashSet<Sticker> selected => gallery.Selection;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Func<string[], int, bool, Task<LibrarySnapshot?>> resize;
    private Dictionary<string, ImageDetails> sizes = new(LibraryImagePaths.Comparer);
    private Sticker[] images = [];
    private bool reading;

    internal ResizePage(LibrarySnapshot library, FluentMenuPalette palette, PreviewPopup preview,
        Func<string[], int, bool, Task<LibrarySnapshot?>> resize, bool offscreen)
    {
        InitializeComponent();
        this.preview = preview;
        this.resize = resize;
        var options = new[] { new FluentChoiceOption("", UiLanguage.T("全部资源"), CategoryIcon.All),
                new FluentChoiceOption("未分类", UiLanguage.T("未分类"), CategoryIcon.Unclassified) }
                .Concat(library.Categories.Select(FluentChoiceOption.ForCategory)).ToArray();
        category = new FluentChoice(palette, (Style)FindResource("FluentChoiceButton"), "", options)
            { Margin = new Thickness(0, 0, 12, 6) };
        AutomationProperties.SetName(category, UiLanguage.T("分类夹"));
        Filters.Children.Insert(0, category);
        gallery = new VirtualGallery(ResultScroll, Results, 128,
            new GalleryLayout(8, 8, 8, 8, 10, 300, MinZoom: 100, DistributeColumns: true),
            Toggle, preview.Schedule, preview.Hide, offscreen)
        {
            HoverLeft = preview.LeaveCard,
            Caption = item => $"{sizes[item.Path].Width} × {sizes[item.Path].Height}"
        };
        category.ValueChanged += Filter;
        Minimum.TextChanged += (_, _) => Filter();
        Maximum.TextChanged += (_, _) => Filter();
        Reset.Click += (_, _) =>
        {
            category.SetOptions("", options);
            Minimum.Clear();
            Maximum.Clear();
            Filter();
        };
        TargetLabel.Text = UiLanguage.F("最大边长（1–{0} px）", ImportImageSize.MaxSide);
        Target.Text = (ImportImageSize.Configured(library.Settings) ?? ImportImageSize.MaxSide).ToString();
        Target.TextChanged += (_, _) => UpdateActions();
        SelectAll.Click += (_, _) => { selected.UnionWith(gallery.Items); UpdateActions(); };
        ClearSelection.Click += (_, _) => { gallery.ClearSelection(); UpdateActions(); };
        Apply.Click += async (_, _) =>
        {
            var paths = selected.Select(item => item.Path).ToArray();
            var updated = await resize(paths, int.Parse(Target.Text), SaveDefault.IsChecked == true);
            if (updated is null || lifetime.IsCancellationRequested) return;
            foreach (var path in paths) sizes.Remove(path);
            gallery.ClearSelection();
            preview.Hide();
            gallery.SetItems([]);
            gallery.InvalidateThumbnails();
            await LoadSizes(updated.Images);
        };
        _ = LoadSizes(library.Images);
    }

    private async Task LoadSizes(Sticker[] next)
    {
        reading = true;
        UpdateActions();
        var token = lifetime.Token;
        try
        {
            var found = await Task.Run(() =>
            {
                var result = new Dictionary<string, ImageDetails>(LibraryImagePaths.Comparer);
                foreach (var item in next)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        result[item.Path] = sizes.TryGetValue(item.Path, out var size)
                            ? size : ImageDetails.Read(item.Path, token);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or
                        NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException) { }
                }
                return result;
            }, token);
            if (token.IsCancellationRequested) return;
            images = next;
            sizes = found;
            reading = false;
            Filter();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void Filter()
    {
        if (reading) return;
        preview.Hide();
        bool validMin = int.TryParse(Minimum.Text, out int min) && min > 0;
        bool validMax = int.TryParse(Maximum.Text, out int max) && max > 0;
        if (Minimum.Text.Length == 0) { min = 1; validMin = true; }
        if (Maximum.Text.Length == 0) { max = int.MaxValue; validMax = true; }
        Minimum.Tag = validMin && min <= max ? null : "True";
        Maximum.Tag = validMax && min <= max ? null : "True";
        var matches = images.Where(item =>
        {
            if (!validMin || !validMax || !sizes.TryGetValue(item.Path, out var size)) return false;
            int side = Math.Max(size.Width, size.Height);
            if (side < min || side > max) return false;
            return category.Value switch
            {
                "" => true,
                "未分类" => item.Categories.Length == 0,
                _ => item.Categories.Contains(category.Value)
            };
        }).ToArray();
        selected.IntersectWith(matches);
        gallery.SetItems(matches);
        UpdateActions();
    }

    private void Toggle(Sticker item)
    {
        gallery.SelectItem(item, Keyboard.Modifiers);
        UpdateActions();
    }

    private void UpdateActions()
    {
        gallery.ApplySelection();
        int count = gallery.Items.Count;
        Status.Text = reading ? UiLanguage.T("正在扫描…") : UiLanguage.F("共 {0} 张，已选 {1} 张", count, selected.Count);
        if (!reading && sizes.Count < images.Length)
            Status.Text += UiLanguage.F(" · {0} 个文件无法读取，已跳过", images.Length - sizes.Count);
        Empty.Visibility = !reading && count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectAll.IsEnabled = !reading && count > selected.Count;
        ClearSelection.IsEnabled = selected.Count > 0;
        bool valid = int.TryParse(Target.Text, out int limit) && limit is >= 1 and <= ImportImageSize.MaxSide;
        Target.Tag = valid ? null : "True";
        Apply.IsEnabled = !reading && valid && selected.Count > 0;
    }

    internal void Leave()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        preview.Hide();
        gallery.Dispose();
    }
}
