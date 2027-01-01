using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows;

public partial class SimilarityPage : UserControl
{
    private static string PageTitle => UiLanguage.T("感知哈希去重");
    private readonly LibraryCommands commands;
    private readonly Action<LibrarySnapshot> publishLibrary;
    private readonly FluentChoice scope, kind;
    private readonly DispatcherTimer rematch = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly GifPlayback hoverPlayback;
    private readonly FilePreviewLoader inspectorMedia;
    private readonly ThumbnailDecoder thumbnailDecoder = new(1);
    private readonly VirtualMasonry<ResultRow> masonry;
    private readonly HashSet<string> selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly SelectionGesture<string> selectionGesture = new();
    private readonly OperationScope work = new();
    internal OperationScope PageWork => work;
    private CancellationTokenSource? thumbnailCancellation;
    private IReadOnlyList<ResultRow> viewport = [];
    private Image? hovered;
    private Dictionary<string, Sticker> stickers;
    private SimilarityImage[][] groups = [];
    private Entry[] entries = [];
    private int pictureIndex;
    private IReadOnlyDictionary<string, LibrarySimilarity.Feature>? features;
    private bool hasScanned, left, settingMark;
    internal bool IsDeleting => work.BlocksLeave;
    internal bool IsScanning => work.IsBusy && !work.BlocksLeave;
    internal event Action<string, string>? HeadingChanged;

    private readonly record struct Entry(int Group, int Index, SimilarityImage Image);
    private readonly record struct ResultRow(int Row, int Group, int Picture = -1)
    {
        internal bool Heading => Picture < 0;
    }
    private bool Reviewing => Inspector.Visibility == Visibility.Visible;
    private bool Confirming => DeleteConfirmation.Visibility == Visibility.Visible;
    private bool Busy => IsScanning || IsDeleting;

    internal SimilarityPage(LibrarySnapshot library, FluentMenuPalette menuPalette, LibraryCommands commands, Action<LibrarySnapshot> publishLibrary)
    {
        this.commands = commands;
        hoverPlayback = new(commands);
        this.publishLibrary = publishLibrary;
        stickers = ByPath(library);
        InitializeComponent();
        masonry = new(ResultScroll, Results, Aspect, MakeResult, row => row.Heading, targetWidth: 164, cardChrome: 75);
        masonry.ViewportChanged += rows => { viewport = rows; _ = LoadThumbnails(); };
        masonry.Attach();
        inspectorMedia = new(LargePicture, commands);
        var choiceStyle = (Style)FindResource("FluentChoiceButton");
        scope = new FluentChoice(menuPalette, choiceStyle, "", new[] { new FluentChoiceOption("", UiLanguage.T("全部资源"), CategoryIcon.All) }
            .Concat(library.Categories.Select(FluentChoiceOption.ForCategory)));
        kind = new FluentChoice(menuPalette, choiceStyle, "all", [("all", UiLanguage.T("全部图片")), ("static", UiLanguage.T("仅静态图")), ("animated", UiLanguage.T("仅动图"))]);
        AddChoice(scope, UiLanguage.T("扫描范围"));
        AddChoice(kind, UiLanguage.T("图片类型"));
        void AddChoice(FluentChoice choice, string name)
        {
            choice.Margin = new Thickness(0, 0, 6, 5);
            System.Windows.Automation.AutomationProperties.SetName(choice, name);
            Options.Children.Insert(Options.Children.Count - 2, choice);
            choice.ValueChanged += InvalidateScan;
        }
        Scan.Click += async (_, _) => await ScanResults(rematching: false);
        Progress.UseCompactLayout(CancelScan);
        rematch.Tick += async (_, _) => await ScanResults(rematching: true);
        Threshold.ValueChanged += (_, _) =>
        {
            ThresholdValue.Text = $"{Threshold.Value:0}";
            rematch.Stop();
            if (hasScanned && Mouse.LeftButton != MouseButtonState.Pressed) rematch.Start();
        };
        Threshold.PreviewMouseLeftButtonUp += (_, _) => { if (hasScanned) rematch.Start(); };
        ClearSelection.Click += (_, _) => { selected.Clear(); selectionGesture.Reset(); RefreshSelection(); };
        DeleteSelection.Click += (_, _) => ShowConfirmation();
        CancelDelete.Click += (_, _) => SetConfirmation(false);
        ConfirmDelete.Click += async (_, _) => await RemoveSelected();
        PreviousPicture.Click += (_, _) => MovePicture(-1);
        NextPicture.Click += (_, _) => MovePicture(1);
        MarkPicture.Checked += (_, _) => TogglePicture();
        MarkPicture.Unchecked += (_, _) => TogglePicture();
        PreviewKeyDown += InspectorKeys;
        IsVisibleChanged += (_, _) =>
        {
            inspectorMedia.SetPlaybackEnabled(IsVisible);
            if (!IsVisible) StopHover();
        };
        ReplaceGroups([]);
    }

    private static Dictionary<string, Sticker> ByPath(LibrarySnapshot library) =>
        library.Images.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);

    internal bool TryGoBack()
    {
        if (Confirming) { SetConfirmation(false); return true; }
        if (!Reviewing) return false;
        CancelPicture();
        Inspector.Visibility = Visibility.Collapsed;
        Overview.Visibility = Visibility.Visible;
        HeadingChanged?.Invoke(PageTitle, UiLanguage.T("返回主面板"));
        RefreshSelection();
        int row = pictureIndex + entries[pictureIndex].Group + 1;
        if (masonry.Reveal(row) is ResultCard card) FocusIfActive(card.Preview);
        _ = LoadThumbnails();
        return true;
    }

    internal void Leave()
    {
        left = true;
        features = null;
        rematch.Stop();
        CancelThumbnails();
        masonry.Dispose();
        CancelPicture();
    }

    private void InvalidateScan()
    {
        rematch.Stop();
        hasScanned = false;
        features = null;
        Scan.Content = UiLanguage.T("开始扫描");
        Status.ToolTip = null;
        Status.Text = UiLanguage.T("范围已变更，请点击开始扫描。");
        selected.Clear();
        ReplaceGroups([]);
    }

    private void CancelActiveScan()
    {
        if (!work.RequestCancel()) return;
        Progress.ShowCancelling();
        Status.Text = UiLanguage.T("正在取消…");
    }

    internal async Task ScanResults(bool rematching)
    {
        rematch.Stop();
        if (Busy || left || Confirming || Reviewing || (rematching && !hasScanned)) return;
        using var operation = work.Begin(LeavePolicy.CancelOnLeave);
        var previous = rematching ? features : null;
        features = null;
        hasScanned = false;
        selected.Clear();
        Status.ToolTip = null;
        Status.Text = rematching ? UiLanguage.T("正在重新匹配…") : UiLanguage.T("正在扫描…");
        Progress.Begin("", "", CancelActiveScan);
        ReplaceGroups([]);
        try
        {
            var filter = kind.Value switch
            {
                "animated" => SimilarityKind.Animated,
                "static" => SimilarityKind.Static,
                _ => SimilarityKind.All
            };
            var response = await commands.Run(new SimilarityScan(scope.Value, filter, (int)Threshold.Value) { Previous = previous },
                reload: false, cancellation: operation.Token, progress: operation.Progress(SetProgress));
            operation.Token.ThrowIfCancellationRequested();
            if (left) return;
            var result = response.Result;
            var scan = result as SimilarityResult;
            features = scan?.Features;
            ReplaceGroups(scan?.Groups ?? []);
            hasScanned = true;
            Scan.Content = UiLanguage.T("重新扫描");
            Status.Text = UiLanguage.F("扫描完成：{0} 组疑似相似图片 · {1} 张图片", groups.Length, entries.Length)
                + (result.Failed > 0 ? UiLanguage.F(" · {0} 个文件无法读取，已跳过", result.Failed) : "");
            Status.ToolTip = result.Warnings is { Length: > 0 } warnings ? string.Join(Environment.NewLine, warnings) : null;
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            if (!left) Status.Text = UiLanguage.T("已取消，已完成的特征缓存可在下次扫描时复用。");
        }
        catch (Exception error)
        {
            if (!left) Status.Text = UiLanguage.T("扫描失败：") + DescribeError(error);
        }
        finally
        {
            operation.Dispose();
            Progress.Dismiss();
            if (!left) UpdateControls();
        }
    }

    private void SetProgress(LibraryProgress update)
    {
        var phase = update.Phase switch { "scan" => UiLanguage.T("扫描"), "match" => UiLanguage.T("匹配"), _ => UiLanguage.T("正在删除所选图片…") };
        Status.Text = $"{phase}：{update.Current} / {update.Total}";
        Progress.Report(update);
    }

    private void ReplaceGroups(SimilarityImage[][] results)
    {
        CancelThumbnails();
        viewport = [];
        groups = results;
        selectionGesture.Reset();
        entries = groups.SelectMany((items, group) => items.Select((image, index) => new Entry(group, index, image))).ToArray();
        var rows = new List<ResultRow>(entries.Length + groups.Length);
        int picture = 0;
        for (int group = 0; group < groups.Length; group++)
        {
            rows.Add(new(rows.Count, group));
            foreach (var _ in groups[group]) rows.Add(new(rows.Count, group, picture++));
        }
        masonry.SetItems(rows);
        EmptyResults.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
    }

    private void UpdateControls()
    {
        scope.IsEnabled = kind.IsEnabled = Threshold.IsEnabled = Scan.IsEnabled = !Busy && !Confirming;
        ResultScroll.IsEnabled = !Busy && !Confirming;
        ClearSelection.IsEnabled = DeleteSelection.IsEnabled = !Busy && !Confirming && selected.Count > 0;
        DeleteSelection.Content = UiLanguage.F("删除所选（{0}）", selected.Count);
    }

    private void ShowConfirmation()
    {
        if (Busy || selected.Count == 0) return;
        DeleteWarning.Text = UiLanguage.T("将从资源库及所有相关分组中永久删除所选图片，此操作不可恢复。")
            + UiLanguage.F("\n已选择 {0} 张图片\n疑似相似不代表内容相同，请确认已逐张比较。", selected.Count);
        SetConfirmation(true);
    }

    private void SetConfirmation(bool open)
    {
        rematch.Stop();
        StopHover();
        DeleteConfirmation.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
        FocusIfActive(open ? CancelDelete : DeleteSelection);
    }

    private async Task RemoveSelected()
    {
        if (Busy || !Confirming || selected.Count == 0) return;
        var paths = selected.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        using var operation = work.Begin(LeavePolicy.FinishBeforeLeaving);
        SetConfirmation(false);
        Progress.Begin("", "");
        Status.ToolTip = null;
        Status.Text = UiLanguage.T("正在删除所选图片…");
        features = null;
        bool refreshMatches = false;
        try
        {
            var response = await commands.Run(new ImageDeletion.Selected(paths), reload: true, progress: operation.Progress(SetProgress));
            if (response.Snapshot is { } snapshot)
            {
                stickers = ByPath(snapshot);
                publishLibrary(snapshot);
            }
            if (response.Result.Failed == 0) refreshMatches = true;
            else
            {
                RemoveMissingResults();
                Status.Text = UiLanguage.F("删除失败：{0} 张图片", response.Result.Failed);
                if (response.Result.Warnings is { Length: > 0 } warnings) Status.ToolTip = string.Join(Environment.NewLine, warnings);
            }
        }
        catch (Exception error)
        {
            RemoveMissingResults();
            Status.Text = UiLanguage.T("删除失败：") + DescribeError(error);
        }
        finally
        {
            operation.Dispose();
            Progress.Dismiss();
            selected.Clear();
            UpdateControls();
        }
        if (refreshMatches) await ScanResults(rematching: true);
        else RefreshSelection();
    }

    private void RemoveMissingResults() => ReplaceGroups(groups.Select(group => group
        .Where(item => stickers.ContainsKey(item.Path) && File.Exists(item.Path)).ToArray()).Where(group => group.Length > 1).ToArray());

    private static string DescribeError(Exception error) =>
        error.Message.Split(['\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? error.Message;

    private void FocusIfActive(Control target)
    {
        if (Window.GetWindow(this)?.IsActive == true) target.Focus();
    }

    private double Aspect(ResultRow row)
    {
        var item = entries[row.Picture].Image;
        return item.Width > 0 && item.Height > 0 ? (double)item.Height / item.Width : 1;
    }

    private FrameworkElement MakeResult(ResultRow row)
    {
        if (!row.Heading) return MakeCard(row.Picture, entries[row.Picture].Image);
        var group = groups[row.Group];
        return new TextBlock
        {
            Text = UiLanguage.F("相似组 {0} · {1} · {2} 张", row.Group + 1, group[0].Animated ? UiLanguage.T("动图") : UiLanguage.T("静态图"), group.Length),
            FontSize = 16, FontWeight = FontWeights.SemiBold, Padding = new Thickness(4, 0, 0, 0)
        };
    }

    private ResultCard MakeCard(int index, SimilarityImage item)
    {
        var image = new Image { Stretch = Stretch.Uniform };
        var missing = new TextBlock { Text = UiLanguage.T("无法预览"), Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var content = new Grid { Children = { image, missing } };
        var button = new Button { Content = content, Cursor = Cursors.Hand, ToolTip = Path.GetFileName(item.Path),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            Style = (Style)FindResource("FluentPushButton"), Padding = new Thickness(0), BorderThickness = new Thickness(0) };
        System.Windows.Automation.AutomationProperties.SetName(button, Path.GetFileName(item.Path));
        button.Click += (_, _) =>
        {
            var keys = SelectionInput.Modifiers;
            if (SelectionGesture<string>.Requested(keys)) ToggleResult(item.Path, keys);
            else OpenPicture(index);
        };
        button.MouseEnter += (_, _) => PlayHover(image, item.Path);
        button.MouseLeave += (_, _) => { if (hovered == image) StopHover(); };
        button.Unloaded += (_, _) => { if (hovered == image) StopHover(); };
        var text = new TextBlock { Text = Description(item), TextWrapping = TextWrapping.Wrap, FontSize = 11,
            Margin = new Thickness(1, 5, 1, 1), MaxHeight = 36, TextTrimming = TextTrimming.CharacterEllipsis };
        text.ToolTip = text.Text;
        text.SetResourceReference(TextBlock.ForegroundProperty, "Hint");
        var mark = new CheckBox { Content = UiLanguage.T("选择删除"), Style = (Style)FindResource("FluentCheckBox"), IsChecked = selected.Contains(item.Path) };
        mark.Checked += (_, _) => ToggleResult(item.Path, SelectionInput.Modifiers);
        mark.Unchecked += (_, _) => ToggleResult(item.Path, SelectionInput.Modifiers);
        var body = new DockPanel();
        DockPanel.SetDock(mark, Dock.Bottom);
        DockPanel.SetDock(text, Dock.Bottom);
        body.Children.Add(mark);
        body.Children.Add(text);
        body.Children.Add(button);
        var card = new ResultCard(item.Path, button, image, missing, mark) { CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1), Padding = new Thickness(6), Child = body };
        card.SetResourceReference(Border.BackgroundProperty, "NoticeSurface");
        card.SetResourceReference(Border.BorderBrushProperty, "SettingCardEdge");
        return card;
    }

    internal sealed class ResultCard(string path, Button preview, Image picture, TextBlock missing, CheckBox mark) : Border
    {
        internal string Path { get; } = path;
        internal Button Preview { get; } = preview;
        internal Image Picture { get; } = picture;
        internal CheckBox Mark { get; } = mark;
        internal bool ThumbnailLoaded { get; private set; }

        internal void SetThumbnail(ImageSource? source)
        {
            Picture.Source = source;
            missing.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
            ThumbnailLoaded = true;
        }
    }

    private async Task LoadThumbnails()
    {
        if (left || Reviewing || thumbnailCancellation is not null || viewport.Count == 0) return;
        using var request = new CancellationTokenSource();
        thumbnailCancellation = request;
        try
        {
            while (!request.IsCancellationRequested)
            {
                var next = viewport.Select(row => masonry.Realized.GetValueOrDefault(row.Row)).OfType<ResultCard>()
                    .FirstOrDefault(card => !card.ThumbnailLoaded);
                if (next is null) break;
                var source = await thumbnailDecoder.LoadAsync(next.Path, PreviewPixels(220), request.Token);
                request.Token.ThrowIfCancellationRequested();
                next.SetThumbnail(source);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(thumbnailCancellation, request)) thumbnailCancellation = null;
        }
    }

    private void RefreshSelection()
    {
        settingMark = true;
        foreach (var card in masonry.Realized.Values.OfType<ResultCard>()) card.Mark.IsChecked = selected.Contains(card.Path);
        settingMark = false;
        UpdateControls();
    }

    private string Description(SimilarityImage item)
    {
        var cats = stickers.GetValueOrDefault(item.Path)?.Categories ?? [];
        return $"{item.Width} × {item.Height}  ·  {item.Size / 1024.0:F1} KB" +
            (item.Animated ? $"  ·  {item.Duration / 1000.0:F2} s" : "") + "\n" + (cats.Length == 0 ? UiLanguage.T("无分组") : string.Join(", ", cats));
    }

    private void ToggleResult(string path, ModifierKeys keys)
    {
        if (settingMark) return;
        selectionGesture.Apply(selected, entries.Select(entry => entry.Image.Path), path, keys);
        RefreshSelection();
    }

    private void TogglePicture()
    {
        if (!Reviewing || settingMark) return;
        selectionGesture.Apply(selected, entries.Select(entry => entry.Image.Path), entries[pictureIndex].Image.Path, ModifierKeys.None);
        UpdateControls();
    }

    private void OpenPicture(int index)
    {
        if (Busy || Confirming || index < 0 || index >= entries.Length) return;
        rematch.Stop();
        CancelThumbnails();
        Overview.Visibility = Visibility.Collapsed;
        Inspector.Visibility = Visibility.Visible;
        HeadingChanged?.Invoke(UiLanguage.T("相似图片预览"), UiLanguage.T("返回感知哈希去重"));
        _ = DisplayPicture(index);
        FocusIfActive(MarkPicture);
    }

    private void MovePicture(int step)
    {
        if (!Reviewing) return;
        int next = RuntimePrimitives.Clamp(pictureIndex + step, 0, entries.Length - 1);
        if (next != pictureIndex) _ = DisplayPicture(next);
    }

    private async Task DisplayPicture(int index)
    {
        CancelPicture();
        pictureIndex = index;
        var entry = entries[index];
        var item = entry.Image;
        settingMark = true;
        MarkPicture.IsChecked = selected.Contains(item.Path);
        settingMark = false;
        PreviousPicture.IsEnabled = index > 0;
        NextPicture.IsEnabled = index + 1 < entries.Length;
        PictureDetails.Text = UiLanguage.F("{0} / {1}  ·  相似组 {2}  ·  ", index + 1, entries.Length, entry.Group + 1)
            + $"{entry.Index + 1} / {groups[entry.Group].Length}  ·  {Path.GetFileName(item.Path)}\n" + Description(item);
        MissingLarge.Visibility = Visibility.Collapsed;
        inspectorMedia.SetPlaybackEnabled(IsVisible);
        await inspectorMedia.Load(item.Path, PreviewPixels(680), source =>
        {
            LargePicture.Source = source;
            MissingLarge.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    private void InspectorKeys(object sender, KeyEventArgs e)
    {
        if (!Reviewing || Keyboard.Modifiers != ModifierKeys.None) return;
        switch (e.Key)
        {
            case Key.Left or Key.Up: MovePicture(-1); break;
            case Key.Right or Key.Down: MovePicture(1); break;
            case Key.Delete:
                if (!e.IsRepeat) MarkPicture.IsChecked = MarkPicture.IsChecked != true;
                break;
            default: return;
        }
        e.Handled = true;
    }

    private int PreviewPixels(int size) => (int)Math.Ceiling(size * VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private void PlayHover(Image picture, string path)
    {
        StopHover();
        if (hoverPlayback.Play(picture, path, PreviewPixels(164))) hovered = picture;
    }

    private void StopHover() { hoverPlayback.Stop(); hovered = null; }

    private void CancelThumbnails()
    {
        StopHover();
        thumbnailCancellation?.Cancel();
        thumbnailCancellation = null;
    }

    private void CancelPicture()
    {
        inspectorMedia.Stop(restoreStill: false);
        LargePicture.Source = null;
    }
}
