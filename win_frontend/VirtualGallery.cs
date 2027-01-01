using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

internal readonly record struct GalleryLayout(double Gap, double Side, double Top, double Bottom, int ZoomStep, int MaxSize,
    int MinZoom = 40, bool CenterColumns = false, bool DistributeColumns = false)
{
    internal static GalleryLayout Main => new(10, 16, 8, 16, 10, 300, MinZoom: 60, DistributeColumns: true);
    internal static GalleryLayout Quick => new(8, 8, 0, 0, 6, 200, CenterColumns: true);
}

internal sealed class VirtualGallery : IDisposable
{
    private static readonly Brush GifBackground = FluentTheme.Brush("#8A000000");
    private readonly GalleryLayout layout;
    private readonly FluentScrollViewer scroll;
    private readonly Canvas surface;
    private readonly Action<Sticker> activate;
    private readonly Action<Sticker, Button> hover;
    private readonly Action unhover;
    private readonly bool offscreen;
    private readonly TileExitLayer? exits;
    private readonly Dictionary<string, Card> live = new(LibraryImagePaths.Comparer);
    private readonly HashSet<string> realizedPaths = new(LibraryImagePaths.Comparer);
    private readonly HashSet<string> enteringPaths = new(LibraryImagePaths.Comparer);
    private readonly HashSet<string> exitingPaths = new(LibraryImagePaths.Comparer);
    private readonly List<Card> departing = new();
    private readonly Stack<Card> stillCards = new(), gifCards = new();
    private readonly List<Card> visible = new();
    private int nextVisible;
    private readonly Queue<Card> prefetch = new();
    private readonly GalleryThumbnailCache thumbnails = new();
    private readonly ThumbnailDecoder decoders = new(2);
    private readonly DispatcherTimer exitHold = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
    private DispatcherOperation? render;
    internal HashSet<Sticker> Selection { get; } = [];
    private readonly SelectionGesture<Sticker> gesture = new((a, b) => LibraryImagePaths.Comparer.Equals(a.Path, b.Path));
    private GridGeometry? placedGrid;
    private (int First, int End, int VisibleFirst, int VisibleEnd)? realizedRange;
    private int realizedPixels;
    private ViewAnchor? zoomAnchor;
    private (Point Point, long Time, ViewAnchor Anchor)? wheelGesture;
    private bool resetScroll, switchingCategory, animatingOrder;
    private Sticker[] items = [], editBaseline = [];
    private bool animatingEdit;
    private InsertionCue? insertionCue;
    private bool disposed;
    private int size;
    internal IReadOnlyList<Sticker> Items => items;
    internal Action<Button>? HoverLeft { get; set; }
    internal event Action? SizeChanged;
    internal event Action<int>? ZoomChanged;
    internal int CardSize => size;
    internal int LoadedThumbnails => live.Values.Count(card => card.Thumbnail.Source is not null);
    internal int ActiveCards => live.Count;
    internal Func<Sticker, string>? Caption { get; init; }

    private sealed class Card(Sticker item, Button button, Border surface, TextBlock mark, Image thumbnail)
    {
        internal Sticker Item = item;
        internal Button Button { get; } = button;
        internal Border Surface { get; } = surface;
        internal TextBlock Mark { get; } = mark;
        internal Image Thumbnail { get; } = thumbnail;
        internal Rect Bounds = Rect.Empty;
        internal int RequestedPixels;
        internal CancellationTokenSource? Request;
        internal bool FadeOnLoad;
        internal bool? Picked;
    }

    private readonly record struct GridGeometry(int Columns, double ColumnStride, double RowStride, double Left, double Offset, int Size);
    private readonly record struct ViewAnchor(int Index, double Fraction, double ViewY);

    internal VirtualGallery(FluentScrollViewer scroll, Canvas surface, int size, GalleryLayout layout,
        Action<Sticker> activate, Action<Sticker, Button> hover, Action unhover, bool offscreen = false,
        Canvas? motionLayer = null)
    {
        this.layout = layout;
        this.scroll = scroll;
        this.surface = surface;
        // A reused button's child index no longer indicates its position in the gallery.
        KeyboardNavigation.SetTabNavigation(surface, KeyboardNavigationMode.Local);
        this.size = size;
        this.activate = activate;
        this.hover = hover;
        this.unhover = unhover;
        this.offscreen = offscreen;
        if (motionLayer is not null) exits = new(motionLayer);
        exitHold.Tick += (_, _) => StartExit();
        scroll.SizeChanged += (_, _) => { SizeChanged?.Invoke(); Schedule(); };
        scroll.ScrollChanged += (_, e) => {
            if (e.VerticalChange != 0)
            {
                unhover();
                if (placedGrid is { } grid && Math.Abs(e.VerticalOffset - grid.Offset) > .5) wheelGesture = null;
            }
            if (e.VerticalChange != 0 || e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) Schedule();
        };
        scroll.PreviewMouseWheel += (_, e) => e.Handled = ApplyWheel(e.Delta, Keyboard.Modifiers, e.GetPosition(scroll));
        scroll.IsVisibleChanged += (_, _) =>
        {
            if (scroll.IsVisible || offscreen) Schedule();
            // Both panels reuse their bounded viewport and decoded thumbnails on wake.
            else ClearExits();
        };
        FluentMotion.Observe(surface, () =>
        {
            if (FluentMotion.Enabled(surface)) return;
            switchingCategory = false;
            ClearEdit();
            ClearExits();
            foreach (var card in live.Values)
            {
                card.Button.RenderTransform = Transform.Identity;
                FluentMotion.Fade(card.Thumbnail, 1, 0, false);
            }
        });
    }

    // Callers publish immutable view snapshots. Keep the previous one only until the next layout.
    internal void SetItems(Sticker[] next, bool categoryChange = false, bool preserveScroll = false,
        bool animateOrder = false, bool animateEdit = false)
    {
        if (preserveScroll && !categoryChange && SameOrder(items, next))
        {
            // A write acknowledgement can change the records without changing
            // anything on screen. Keep the wheel, zoom and in-flight reflow.
            items = next;
            if (realizedRange is { } range && placedGrid is not null)
                for (int i = range.First; i < range.End; i++) UpdateCard(live[next[i].Path], next[i]);
            return;
        }
        if (!preserveScroll) scroll.ResetViewport();
        insertionCue?.Reset();
        if (animateEdit && exits is not null && FluentMotion.Enabled(surface))
        {
            if (!animatingEdit) editBaseline = items;
            animatingEdit = true;
        }
        else ClearEdit();
        items = next;
        realizedRange = null;
        resetScroll = !preserveScroll;
        switchingCategory = categoryChange && exits is not null && FluentMotion.Enabled(surface);
        animatingOrder = animateOrder;
        ResetZoom();
        Schedule();
    }

    private static bool SameOrder(Sticker[] previous, Sticker[] next)
    {
        if (ReferenceEquals(previous, next)) return true;
        if (previous.Length != next.Length) return false;
        for (int i = 0; i < next.Length; i++)
            if (!LibraryImagePaths.Comparer.Equals(previous[i].Path, next[i].Path)) return false;
        return true;
    }

    internal int IndexOfPath(string? path)
    {
        if (path is not null)
            for (int i = 0; i < items.Length; i++)
                if (LibraryImagePaths.Comparer.Equals(path, items[i].Path)) return i;
        return -1;
    }

    internal Sticker? FindByPath(string path)
    {
        int index = IndexOfPath(path);
        return index < 0 ? null : items[index];
    }

    internal void SetSize(int requested, Point? pointer = null)
    {
        if (requested == size) return;
        unhover();
        if (!resetScroll && placedGrid is { } grid && Items.Count != 0)
        {
            var now = RuntimePrimitives.MonotonicMilliseconds;
            zoomAnchor = pointer is { } at && wheelGesture is { } gesture && now - gesture.Time < 300 &&
                (at - gesture.Point).LengthSquared <= 64 ? gesture.Anchor : FindAnchor(grid, pointer);
            wheelGesture = pointer is { } point ? (point, now, zoomAnchor.Value) : null;
        }
        size = requested;
        Schedule();
    }

    internal bool ApplyWheel(int delta, ModifierKeys modifiers, Point? pointer = null) =>
        WheelZoom.TryApply(delta, modifiers, size, layout.MinZoom, layout.MaxSize, layout.ZoomStep, next =>
        {
            SetSize(next, pointer);
            ZoomChanged?.Invoke(next);
        });

    internal Func<Sticker, ContextMenu?>? ContextMenuFor { get; set; }
    internal const string InternalDragFormat = "SuzuEmojy.Windows.GalleryItem";
    internal Func<Sticker, string?>? DragFilePath { get; set; }

    internal void EnableReorder(Canvas layer, Func<bool> allowed, Action<int, int, bool> reorder)
    {
        var cue = insertionCue = new InsertionCue(layer);
        Func<int, Rect> bounds = ReorderBounds;
        cue.BindAnchored(scroll, InternalDragFormat, DragDropEffects.Copy, IndexOfPath, viewportPoint =>
        {
            if (!allowed() || placedGrid is not { } grid) return null;
            var pointer = scroll.TranslatePoint(viewportPoint, surface);
            return InsertionSlot.NearGrid(pointer, 0, items.Length, grid.Columns, grid.RowStride, layout.Top - layout.Gap / 2, bounds)
                is { } slot ? new(surface, slot) : null;
        }, reorder);
    }

    private Rect ReorderBounds(int index)
    {
        var grid = placedGrid!.Value;
        return new(grid.Left + index % grid.Columns * grid.ColumnStride,
            layout.Top + index / grid.Columns * grid.RowStride, grid.Size, grid.Size);
    }

    internal void SelectItem(Sticker item, ModifierKeys keys) => gesture.Apply(Selection, items, item, keys);

    internal void ClearSelection()
    {
        Selection.Clear();
        gesture.Reset();
    }

    internal void ApplySelection()
    {
        foreach (var card in live.Values)
            Paint(card, card.Item);
    }

    private void Schedule()
    {
        if (!disposed && render?.Status != DispatcherOperationStatus.Pending)
            render = surface.Dispatcher.BeginInvoke(Render, DispatcherPriority.Render);
    }

    private void Render()
    {
        var width = scroll.ViewportWidth;
        var height = scroll.ViewportHeight;
        if ((!scroll.IsVisible && !offscreen) || width <= 0 || height <= 0)
            return;
        var stride = size + layout.Gap;
        // Keep the quick panel's existing outer gutter; justify only the main gallery.
        double usable = width - layout.Side * 2 - (layout.CenterColumns ? layout.Gap : 0);
        var columns = TileColumns.Fit(usable, size, layout.Gap, layout.DistributeColumns);
        int cols = columns.Count;
        int rows = (Items.Count + cols - 1) / cols;
        var fullHeight = layout.Top + layout.Bottom + Math.Max(0, rows * stride - layout.Gap);
        surface.Height = fullHeight;
        var previous = placedGrid;
        var oldOffset = previous?.Offset ?? scroll.VerticalOffset;
        var offset = resetScroll ? 0 : zoomAnchor is { } at
            ? layout.Top + at.Index / cols * stride + at.Fraction * size - at.ViewY : scroll.VerticalOffset;
        offset = RuntimePrimitives.Clamp(offset, 0, Math.Max(0, fullHeight - height));
        if (Math.Abs(offset - scroll.VerticalOffset) > .01)
            scroll.ScrollToVerticalOffset(offset);
        // Apply the extent and scroll request before the next paint. A render
        // scheduled by the resulting ScrollChanged will see this same offset.
        bool zooming = !resetScroll && previous is { } old && old.Size != size;
        bool animateLayout = FluentMotion.Enabled(surface) && (switchingCategory || animatingOrder || animatingEdit || zooming);
        // Only realized rows need controls or decoded bitmaps, even for large libraries.
        int firstRow = Math.Max(0, (int)Math.Floor((offset - layout.Top) / stride));
        int endRow = (int)Math.Ceiling((offset + height - layout.Top) / stride);
        int first = Math.Min(items.Length, Math.Max(0, firstRow - 1) * cols);
        // A stable row count lets departing buttons fill the entering row in the same layout.
        // Keep the initial view lean. Below it allow for partial rows and one row of prefetch.
        int bufferedEnd = firstRow == 0 ? endRow + 1 : firstRow + (int)Math.Ceiling(height / stride) + 2;
        int end = Math.Min(items.Length, bufferedEnd * cols);
        // A row can disappear into the gap without changing the buffered range.
        int visibleFirst = (firstRow + (layout.Top + firstRow * stride + size <= offset ? 1 : 0)) * cols;
        int visibleEnd = Math.Min(items.Length, endRow * cols);
        var range = (first, end, visibleFirst, visibleEnd);
        var left = layout.CenterColumns ? Math.Max(layout.Side, (width - (cols * stride - layout.Gap)) / 2) : layout.Side;
        var nextGrid = new GridGeometry(cols, columns.Stride, stride, left, offset, size);
        var pixels = (int)Math.Ceiling((size - 16) * VisualTreeHelper.GetDpi(surface).PixelsPerDip / 48) * 48;
        if (!resetScroll && !switchingCategory && zoomAnchor is null && realizedRange == range && realizedPixels == pixels &&
            previous is { } stable && (stable with { Offset = offset }) == nextGrid)
        {
            placedGrid = nextGrid;
            return;
        }
        if (resetScroll) ClearExits();
        for (int index = first; index < end; index++)
        {
            var path = items[index].Path;
            realizedPaths.Add(path);
            if (animatingEdit && !live.ContainsKey(path))
            {
                var bounds = Bounds(index);
                if (bounds.Bottom > offset && bounds.Top < offset + height) enteringPaths.Add(path);
            }
        }
        foreach (var card in live.Values)
        {
            if (realizedPaths.Contains(card.Item.Path)) continue;
            departing.Add(card);
            if ((switchingCategory || animatingEdit) && card.Thumbnail.Source is not null && !ExitBounds(card).IsEmpty)
                exitingPaths.Add(card.Item.Path);
        }
        // Probe only paths which can be animated, not a copy of the entire library.
        KeepAbsent(enteringPaths, editBaseline);
        KeepAbsent(exitingPaths, items);
        // Drop old waiting work before cancellations can release a decode slot.
        visible.Clear();
        prefetch.Clear();
        // Only recycle within one view. Resize results also have a per-file caption.
        bool recycle = realizedRange.HasValue && !zooming && Caption is null;
        if (!recycle) ClearSpares();
        foreach (var card in departing)
        {
            if (exitingPaths.Contains(card.Item.Path)) AddExit(card, ExitBounds(card), switchingCategory);
            Release(card, recycle);
        }
        for (int index = first; index < end; index++)
        {
            var item = items[index];
            if (!live.TryGetValue(item.Path, out var card))
            {
                card = Acquire(item);
                card.FadeOnLoad = switchingCategory || enteringPaths.Contains(item.Path);
                live.Add(item.Path, card);
                if (card.Button.Parent is null) surface.Children.Add(card.Button);
            }
            else UpdateCard(card, item);
            card.Button.TabIndex = index;
            Place(card, Bounds(index), offset - oldOffset, animateLayout, zooming);
            QueueThumbnail(card, pixels, index >= visibleFirst && index < visibleEnd);
        }
        realizedPaths.Clear();
        enteringPaths.Clear();
        exitingPaths.Clear();
        departing.Clear();
        // Rows can enter and leave on different frames. Keep at most one detached row.
        foreach (var card in stillCards) surface.Children.Remove(card.Button);
        foreach (var card in gifCards) surface.Children.Remove(card.Button);
        while (stillCards.Count + gifCards.Count > cols)
            (stillCards.Count > gifCards.Count ? stillCards : gifCards).Pop();
        placedGrid = nextGrid;
        realizedRange = range;
        realizedPixels = pixels;
        // Start at the entering edge so fast scrolling doesn't spend both slots on the departing row.
        if (!resetScroll && !zooming && offset > oldOffset) visible.Reverse();
        nextVisible = 0;
        StartDecodes();
        if (switchingCategory && exits!.HasHeld)
        {
            if (Items.Count == 0 || LoadedThumbnails > 0) StartExit();
            else exitHold.Start(); // Briefly hold the old scene if the new category is cold.
        }
        resetScroll = switchingCategory = animatingOrder = false;
        ClearEdit();
        zoomAnchor = null;

        Rect Bounds(int index) => new(left + index % cols * columns.Stride, layout.Top + index / cols * stride, size, size);
        Rect ExitBounds(Card card)
        {
            var bounds = TileMotion.VisualBounds(card.Button, card.Bounds);
            if (bounds.IsEmpty) return Rect.Empty;
            bounds.Offset(0, -oldOffset);
            return bounds.IntersectsWith(new Rect(0, 0, width, height)) ? bounds : Rect.Empty;
        }
    }

    private static void KeepAbsent(HashSet<string> paths, Sticker[] view)
    {
        if (paths.Count == 0) return;
        foreach (var sticker in view)
            if (paths.Remove(sticker.Path) && paths.Count == 0) break;
    }

    private void UpdateCard(Card card, Sticker item)
    {
        if (ReferenceEquals(card.Item, item) && card.Picked.HasValue) return;
        if (card.Item.Name != item.Name) System.Windows.Automation.AutomationProperties.SetName(card.Button, item.Name);
        card.Item = item;
        Paint(card, item);
    }

    private ViewAnchor FindAnchor(GridGeometry grid, Point? pointer)
    {
        var viewY = pointer?.Y ?? 0;
        var localY = grid.Offset + viewY - layout.Top;
        int row = Math.Max(0, (int)Math.Floor(localY / grid.RowStride));
        int col = RuntimePrimitives.Clamp((int)Math.Floor(((pointer?.X ?? grid.Left) - grid.Left) / grid.ColumnStride), 0, grid.Columns - 1);
        int index = Math.Min(Items.Count - 1, row * grid.Columns + col);
        // If the pointer is in a gap, keep the gap anchored as well.
        var fraction = (localY - (index / grid.Columns) * grid.RowStride) / grid.Size;
        return new(index, fraction, viewY);
    }

    private static void Place(Card card, Rect bounds, double offsetDelta, bool animate, bool zoom)
    {
        if (card.Bounds == bounds && (!animate || Math.Abs(offsetDelta) < .01)) return;
        var previous = animate ? TileMotion.VisualBounds(card.Button, card.Bounds) : Rect.Empty;
        card.Button.Width = bounds.Width;
        card.Button.Height = bounds.Height;
        Canvas.SetLeft(card.Button, bounds.X);
        Canvas.SetTop(card.Button, bounds.Y);
        card.Bounds = bounds;
        TileMotion.Reflow(card.Button, previous, bounds, offsetDelta, zoom);
    }

    private void AddExit(Card card, Rect bounds, bool hold)
    {
        var ghost = new Border
        {
            Padding = new Thickness(8), Child = new Image { Source = card.Thumbnail.Source, Stretch = Stretch.Uniform }
        };
        exits!.Add(ghost, bounds, hold);
    }

    private void StartExit()
    {
        exitHold.Stop();
        exits?.ReleaseHeld();
    }

    private void ClearExits()
    {
        exitHold.Stop();
        exits?.Clear();
    }

    private Card MakeCard(Sticker item)
    {
        var image = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(7) };
        var mark = new TextBlock {
            Text = "✓", FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var badge = new Border {
            Child = mark, Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 5, 5, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Accent");
        var content = new Grid { IsHitTestVisible = false };
        content.Children.Add(image);
        if (item.Path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            content.Children.Add(new Border {
                Background = GifBackground, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 3, 3),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Width = 23, Height = 13,
                Child = new TextBlock {
                    Text = "GIF", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
        content.Children.Add(badge);
        if (Caption is not null)
        {
            content.RowDefinitions.Add(new RowDefinition());
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock {
                Text = Caption(item), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 4)
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "Hint");
            Grid.SetRow(label, 1);
            content.Children.Add(label);
        }
        var frame = new Border { CornerRadius = new CornerRadius(8), Child = content };
        var button = new Button {
            Width = size, Height = size, Cursor = Cursors.Hand, Content = frame,
            Padding = new Thickness(0),
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "FluentGalleryCardButton");
        System.Windows.Automation.AutomationProperties.SetName(button, item.Name);
        var card = new Card(item, button, frame, mark, image);
        FluentMotion.Press(button, frame);
        button.MouseEnter += (_, _) => { if (!scroll.IsContinuousScrolling) hover(card.Item, button); };
        button.MouseLeave += (_, _) => { if (HoverLeft is { } leave) leave(button); else unhover(); };
        button.Click += (_, _) => { unhover(); activate(card.Item); };
        // Create lazily and retain it only on the currently realized card.
        if (ContextMenuFor is not null) button.ContextMenuOpening += (_, args) =>
        {
            if (ContextMenuFor.Invoke(card.Item) is not { } menu) return;
            args.Handled = true;
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        };
        DragPreview.Attach(button, () =>
        {
            unhover();
            var path = DragFilePath is null ? card.Item.Path : DragFilePath(card.Item);
            if (path is null) return null;
            var data = new DataObject(DataFormats.FileDrop, new[] { path });
            if (insertionCue is not null) data.SetData(InternalDragFormat, card.Item.Path);
            return new(data, DragDropEffects.Copy, DragPreview.ForSticker(button, card.Thumbnail.Source, card.Item.Name));
        }, pressed: unhover, finished: () => insertionCue?.Reset());
        Paint(card, item);
        return card;
    }

    private void Paint(Card card, Sticker item)
    {
        var picked = Selection.Contains(item);
        if (card.Picked == picked) return;
        bool changed = card.Picked.HasValue;
        card.Picked = picked;
        if (picked) card.Surface.SetResourceReference(Border.BackgroundProperty, "SelectionSurface");
        else card.Surface.Background = Brushes.Transparent;
        card.Surface.BorderThickness = new Thickness(picked ? 2 : 1);
        if (picked) card.Surface.SetResourceReference(Border.BorderBrushProperty, "Accent");
        else card.Surface.BorderBrush = Brushes.Transparent;
        var badge = (Border)card.Mark.Parent;
        badge.Visibility = picked ? Visibility.Visible : Visibility.Collapsed;
        FluentMotion.Fade(badge, picked ? 1 : 0, 0, false);
        if (picked && changed && FluentMotion.VisibleMotion(card.Button))
        {
            FluentMotion.Fade(badge, 0, 0, false);
            FluentMotion.Fade(badge, 1, 110, true);
        }
    }

    private void QueueThumbnail(Card card, int pixels, bool inView)
    {
        if (card.RequestedPixels == 0 && thumbnails.TryGet(card.Item.Path, out var bitmap, out int cachedPixels))
        {
            card.RequestedPixels = cachedPixels;
            SetThumbnail(card, bitmap);
        }
        if (pixels <= card.RequestedPixels) return;
        if (inView) visible.Add(card);
        else prefetch.Enqueue(card);
    }

    private void StartDecodes()
    {
        while (decoders.HasCapacity && (nextVisible < visible.Count || prefetch.Count > 0))
        {
            var card = nextVisible < visible.Count ? visible[nextVisible++] : prefetch.Dequeue();
            // A smaller decode may have reached the original size while this upgrade waited.
            if (realizedPixels <= card.RequestedPixels) continue;
            card.RequestedPixels = realizedPixels;
            card.Request?.Cancel();
            card.Request = new CancellationTokenSource();
            _ = Decode(card, realizedPixels, card.Request);
        }
    }

    private void SetThumbnail(Card card, BitmapSource source)
    {
        card.Thumbnail.Source = source;
        if (card.FadeOnLoad)
        {
            card.FadeOnLoad = false;
            if (FluentMotion.Enabled(surface)) TileMotion.Enter(card.Thumbnail);
        }
        if (exitHold.IsEnabled) StartExit();
    }

    private async Task Decode(Card card, int pixels, CancellationTokenSource request)
    {
        var path = card.Item.Path;
        var token = request.Token;
        try
        {
            var source = await decoders.LoadAsync(path, pixels, token);
            if (!token.IsCancellationRequested && source is not null)
            {
                // The decoder never upscales. A shorter long edge means we already have the original.
                if (Math.Max(source.PixelWidth, source.PixelHeight) < pixels) card.RequestedPixels = int.MaxValue;
                thumbnails.Put(path, source, card.RequestedPixels);
                SetThumbnail(card, source);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (card.Request == request) card.Request = null;
            request.Dispose();
            StartDecodes();
        }
    }

    private Stack<Card> Spares(Sticker item) =>
        item.Path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) ? gifCards : stillCards;

    private void Release(Card card, bool recycle)
    {
        card.Request?.Cancel();
        live.Remove(card.Item.Path);
        var button = card.Button;
        if (!recycle || button.IsMouseOver || button.IsKeyboardFocusWithin || button.IsMouseCaptured || button.IsPressed)
        {
            surface.Children.Remove(button);
            return;
        }
        card.Thumbnail.Source = null;
        Spares(card.Item).Push(card);
    }

    private Card Acquire(Sticker item)
    {
        var spares = Spares(item);
        if (spares.Count == 0) return MakeCard(item);
        var card = spares.Pop();
        card.Bounds = Rect.Empty;
        card.RequestedPixels = 0;
        card.Picked = null;
        FluentMotion.Fade(card.Thumbnail, 1, 0, false);
        UpdateCard(card, item);
        return card;
    }

    private void ClearSpares()
    {
        stillCards.Clear();
        gifCards.Clear();
    }

    private void Clear()
    {
        insertionCue?.Reset();
        visible.Clear();
        prefetch.Clear();
        foreach (var card in live.Values) card.Request?.Cancel();
        surface.Children.Clear();
        live.Clear();
        ClearSpares();
        ClearExits();
        placedGrid = null;
        ClearEdit();
        ResetZoom();
    }

    private void ClearEdit()
    {
        animatingEdit = false;
        editBaseline = [];
    }

    internal void InvalidateThumbnails()
    {
        Clear();
        thumbnails.Clear();
        Schedule();
    }

    private void ResetZoom()
    {
        zoomAnchor = null;
        wheelGesture = null;
    }

    public void Dispose()
    {
        disposed = true;
        render?.Abort();
        Clear();
        thumbnails.Clear();
        // An already-running decode may still return and release its slot.
    }
}

internal sealed class GalleryThumbnailCache
{
    private const long Budget = 8 * 1024 * 1024;
    // Allow the 96px tier to use the full budget, but still bound the number of tiny images.
    private const int Entries = (int)(Budget / (96 * 96 * 4));
    private sealed record Entry(string Path, BitmapSource Source, int Pixels)
    {
        internal long Bytes => (long)Source.PixelWidth * Source.PixelHeight * 4;
    }

    private readonly LinkedList<Entry> recency = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> byPath = new(StringComparer.OrdinalIgnoreCase);
    private long used;

    internal bool TryGet(string path, out BitmapSource source, out int pixels)
    {
        if (!byPath.TryGetValue(path, out var node))
        {
            source = null!;
            pixels = 0;
            return false;
        }
        recency.Remove(node);
        recency.AddFirst(node);
        source = node.Value.Source;
        pixels = node.Value.Pixels;
        return true;
    }

    internal void Put(string path, BitmapSource source, int pixels)
    {
        if (byPath.TryGetValue(path, out var existing))
        {
            if (existing.Value.Pixels > pixels) return;
            Remove(existing);
        }
        var entry = new Entry(path, source, pixels);
        if (entry.Bytes > Budget) return;
        byPath[path] = recency.AddFirst(entry);
        used += entry.Bytes;
        while (byPath.Count > Entries || used > Budget) Remove(recency.Last!);
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        byPath.Remove(node.Value.Path);
        recency.Remove(node);
        used -= node.Value.Bytes;
    }

    internal void Clear()
    {
        byPath.Clear();
        recency.Clear();
        used = 0;
    }
}
