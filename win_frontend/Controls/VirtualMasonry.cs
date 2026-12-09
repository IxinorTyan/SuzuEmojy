using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SuzuEmojy.Windows.Controls;

// One extent for scrolling, with only the intersecting cards realized. Layout is
// rebuilt only when data/width changes; scrolling searches each column by Y.
internal sealed class VirtualMasonry<T>(FluentScrollViewer scroll, Canvas surface,
    Func<T, double> aspect, Func<T, FrameworkElement> make, Func<T, bool>? fullWidth = null,
    double targetWidth = 134, double cardChrome = 38)
{
    private const double Gap = 10, Overscan = 100, HeadingHeight = 26;
    private record struct Placement(int Index, Rect Bounds);
    private readonly Dictionary<int, FrameworkElement> live = new();
    private IReadOnlyList<T> items = [];
    private List<Placement>[] columns = [];
    private Rect[] itemBounds = [];
    private int[] lastViewport = [];
    private DispatcherOperation? render;
    private double lastWidth = -1;
    private double lastHeight = -1, bandStart, bandEnd;
    private bool disposed;

    internal IReadOnlyDictionary<int, FrameworkElement> Realized => live;
    internal event Action<IReadOnlyList<T>>? ViewportChanged;

    internal void Attach()
    {
        scroll.SizeChanged += Resized;
        scroll.ScrollChanged += Scrolled;
    }

    internal void SetItems(IReadOnlyList<T> value, bool resetScroll = true)
    {
        if (resetScroll) scroll.ResetViewport();
        items = value;
        surface.Children.Clear();
        live.Clear();
        lastViewport = [];
        lastWidth = -1;
        if (items.Count == 0)
        {
            itemBounds = [];
            columns = [];
            surface.Height = 0;
        }
        Schedule();
    }

    private void Resized(object sender, SizeChangedEventArgs e) => Schedule();
    private void Scrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.ViewportWidthChange != 0 || e.ViewportHeightChange != 0) Schedule();
    }

    private void Schedule()
    {
        if (!disposed && render?.Status != DispatcherOperationStatus.Pending)
            render = surface.Dispatcher.BeginInvoke(Render, DispatcherPriority.Render);
    }

    private void ArrangeColumns(double width)
    {
        int count = Math.Max(1, (int)((width + Gap) / (targetWidth + Gap)));
        double cellWidth = Math.Max(1, (width - (count - 1) * Gap) / count);
        columns = Enumerable.Range(0, count + (fullWidth is null ? 0 : 1)).Select(_ => new List<Placement>()).ToArray();
        itemBounds = new Rect[items.Count];
        var heights = new double[count];
        for (int index = 0; index < items.Count; index++)
        {
            if (fullWidth?.Invoke(items[index]) == true)
            {
                var heading = new Rect(0, heights.Max(), width, HeadingHeight);
                columns[count].Add(new(index, heading));
                itemBounds[index] = heading;
                for (int i = 0; i < count; i++) heights[i] = heading.Bottom;
                continue;
            }
            int shortest = 0;
            for (int i = 1; i < count; i++)
                if (heights[i] < heights[shortest]) shortest = i;
            double height = RuntimePrimitives.Clamp((cellWidth - 14) * aspect(items[index]), 62, 250) + cardChrome;
            var bounds = new Rect(shortest * (cellWidth + Gap), heights[shortest], cellWidth, height);
            columns[shortest].Add(new(index, bounds));
            itemBounds[index] = bounds;
            heights[shortest] = bounds.Bottom + Gap;
        }
        surface.Height = heights.Max();
    }

    internal FrameworkElement? Reveal(int index)
    {
        scroll.UpdateLayout();
        Render();
        if (index < 0 || index >= itemBounds.Length || scroll.ViewportHeight <= 0) return null;
        var bounds = itemBounds[index];
        double top = scroll.VerticalOffset, height = scroll.ViewportHeight;
        if (bounds.Top < top || bounds.Bottom > top + height)
        {
            scroll.CancelScrollMotion();
            scroll.ScrollToVerticalOffset(bounds.Top < top || bounds.Height >= height ? bounds.Top : bounds.Bottom - height);
            scroll.UpdateLayout();
            Render();
        }
        return live.GetValueOrDefault(index);
    }

    private void Render()
    {
        double width = scroll.ViewportWidth, height = scroll.ViewportHeight;
        if (disposed || items.Count == 0 || width <= 0 || height <= 0) return;
        bool reflow = width != lastWidth;
        if (reflow)
        {
            ArrangeColumns(width);
            lastWidth = width;
        }
        double top = Math.Min(scroll.VerticalOffset, Math.Max(0, surface.Height - height));
        if (!reflow && height == lastHeight && top > bandStart && top < bandEnd) return;
        lastHeight = height;
        bandStart = double.NegativeInfinity;
        bandEnd = double.PositiveInfinity;
        var visible = new List<Placement>();
        foreach (var column in columns)
        {
            int first = Boundary(column, -Overscan, bottom: true);
            int end = Boundary(column, height + Overscan, bottom: false);
            // Realization and decode priority use different bounds. Fractional
            // moves inside all four edges need no UI work at all.
            Boundary(column, 0, bottom: true);
            Boundary(column, height, bottom: false);
            for (int i = first; i < end; i++)
                visible.Add(column[i]);
        }
        var indices = visible.Select(card => card.Index).ToHashSet();
        foreach (int index in live.Keys.Where(index => !indices.Contains(index)).ToArray())
        {
            surface.Children.Remove(live[index]);
            live.Remove(index);
        }
        visible.Sort((left, right) => left.Index.CompareTo(right.Index));
        foreach (var (index, bounds) in visible)
        {
            if (!live.TryGetValue(index, out var view))
            {
                view = make(items[index]);
                live[index] = view;
                surface.Children.Add(view);
            }
            else if (!reflow) continue;
            view.Width = bounds.Width;
            view.Height = bounds.Height;
            Canvas.SetLeft(view, bounds.X);
            Canvas.SetTop(view, bounds.Y);
        }
        // Scrolling a fraction of a tile usually doesn't change which thumbnails
        // should be decoded next. Only wake the loader when that order changes.
        bool OnScreen(Placement card) => card.Bounds.Bottom > top && card.Bounds.Top < top + height;
        var viewport = visible.Where(OnScreen).Concat(visible.Where(card => !OnScreen(card)))
            .Select(card => card.Index).ToArray();
        if (lastViewport.SequenceEqual(viewport)) return;
        lastViewport = viewport;
        ViewportChanged?.Invoke(viewport.Select(index => items[index]).ToArray());

        int Boundary(List<Placement> column, double edge, bool bottom)
        {
            double Position(int index) => (bottom ? column[index].Bounds.Bottom : column[index].Bounds.Top) - edge;
            int low = 0, high = column.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                double pos = Position(mid);
                if (pos < top || (bottom && pos == top)) low = mid + 1;
                else high = mid;
            }
            if (low > 0) bandStart = Math.Max(bandStart, Position(low - 1));
            if (low < column.Count) bandEnd = Math.Min(bandEnd, Position(low));
            return low;
        }
    }

    internal void Dispose()
    {
        disposed = true;
        render?.Abort();
        scroll.SizeChanged -= Resized;
        scroll.ScrollChanged -= Scrolled;
        surface.Children.Clear();
        live.Clear();
        items = [];
        columns = [];
        itemBounds = [];
    }
}
