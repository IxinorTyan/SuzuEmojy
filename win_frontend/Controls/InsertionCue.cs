using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SuzuEmojy.Windows.Controls;

internal readonly record struct InsertionSlot(int Index, Rect Mark, int TargetIndex, bool InsertAfter)
{
    internal int Destination(int source) => source < Index ? Index - 1 : Index;

    internal static T[] Move<T>(IEnumerable<T> items, int source, int destination)
    {
        var order = items.ToArray();
        var item = order[source];
        if (source < destination) Array.Copy(order, source + 1, order, source, destination - source);
        else if (source > destination) Array.Copy(order, destination, order, destination + 1, source - destination);
        order[destination] = item;
        return order;
    }

    // A filtered view is a subsequence of the full order. Move only the
    // dragged item relative to the target, preserving all other items.
    internal static T[] MoveInFullOrder<T>(IEnumerable<T> full, IReadOnlyList<T> visible,
        int source, int targetIndex, bool insertAfter, IEqualityComparer<T> comparer)
    {
        var order = full.ToList();
        if (source == targetIndex) return order.ToArray();
        var item = visible[source];
        var target = visible[targetIndex];
        int from = order.FindIndex(x => comparer.Equals(x, item));
        int anchor = order.FindIndex(x => comparer.Equals(x, target));
        if (from < 0 || anchor < 0) throw new ArgumentException("Gallery changed during reorder.");
        order.RemoveAt(from);
        anchor = order.FindIndex(x => comparer.Equals(x, target));
        order.Insert(anchor + (insertAfter ? 1 : 0), item);
        return order.ToArray();
    }

    // The first sortable tile need not be the first child (e.g. the sidebar's Home tile).
    internal static InsertionSlot? NearGrid(Point pointer, int first, int count, int columns, double rowStride,
        double gridTop, Func<int, Rect> bounds)
    {
        if (columns == 1) return Near(pointer, first, count, false, bounds);
        int last = first + count;
        int row = RuntimePrimitives.Clamp((int)Math.Floor((pointer.Y - gridTop) / rowStride), first / columns, (last - 1) / columns);
        int start = Math.Max(first, row * columns);
        return Near(pointer, start, Math.Min(last, (row + 1) * columns) - start, true, bounds);
    }

    // Treat the two halves of each tile as its two neighbouring gaps.
    internal static InsertionSlot? Near(Point pointer, int first, int count, bool horizontal, Func<int, Rect> bounds)
    {
        var region = Rect.Union(bounds(first), bounds(first + count - 1));
        region.Inflate(10, 10);
        if (!region.Contains(pointer)) return null;

        int lo = first, hi = first + count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            var tile = bounds(mid);
            double center = horizontal ? tile.Left + tile.Width / 2 : tile.Top + tile.Height / 2;
            if ((horizontal ? pointer.X : pointer.Y) < center) hi = mid;
            else lo = mid + 1;
        }
        var before = lo > first ? bounds(lo - 1) : Rect.Empty;
        var after = lo < first + count ? bounds(lo) : Rect.Empty;
        var span = after.IsEmpty ? before : after;
        const double thickness = 3, edgeGap = 3;
        double leading = horizontal ? after.Left : after.Top, trailing = horizontal ? before.Right : before.Bottom;
        double axis = before.IsEmpty ? leading - edgeGap : after.IsEmpty ? trailing + edgeGap : (leading + trailing) / 2;
        double inset = Math.Min(10, (horizontal ? span.Height : span.Width) / 6);
        var mark = horizontal
            ? new Rect(axis - thickness / 2, span.Top + inset, thickness, span.Height - 2 * inset)
            : new Rect(span.Left + inset, axis - thickness / 2, span.Width - 2 * inset, thickness);
        // A single visible gap can mean "after the previous tile" or
        // "before the next tile". The two anchors differ in the full gallery.
        double position = horizontal ? pointer.X : pointer.Y;
        bool insertAfter = after.IsEmpty || (!before.IsEmpty && position <= axis);
        return new InsertionSlot(lo, mark, insertAfter ? lo - 1 : lo, insertAfter);
    }
}

internal sealed class InsertionCue
{
    internal readonly record struct Hit(UIElement Space, InsertionSlot Slot);
    private readonly Canvas layer;
    private readonly Border line = new() { CornerRadius = new(1.5), Visibility = Visibility.Collapsed };
    private DispatcherOperation? leave;
    private (string Id, int Index)? source;
    private Rect? shownMark;
    private ReorderAutoScroll? scrolling;
    internal bool IsAutoScrolling => scrolling?.Active == true;

    internal InsertionCue(Canvas layer)
    {
        this.layer = layer;
        line.SetResourceReference(Border.BackgroundProperty, "Accent");
        layer.Children.Add(line);
    }

    internal void Bind(UIElement area, string format, DragDropEffects effect, Func<string, int> findSource,
        Func<Point, Hit?> locate, Action<int, int> reorder) =>
        BindCore(area, format, effect, findSource, locate, (source, slot) =>
        {
            int destination = slot.Destination(source);
            if (destination != source) reorder(source, destination);
        });

    internal void BindAnchored(UIElement area, string format, DragDropEffects effect, Func<string, int> findSource,
        Func<Point, Hit?> locate, Action<int, int, bool> reorder) =>
        BindCore(area, format, effect, findSource, locate, (source, slot) =>
        {
            if (source != slot.TargetIndex) reorder(source, slot.TargetIndex, slot.InsertAfter);
        });

    private void BindCore(UIElement area, string format, DragDropEffects effect, Func<string, int> findSource,
        Func<Point, Hit?> locate, Action<int, InsertionSlot> reorder)
    {
        Point? pointer = null;
        if (area is FluentScrollViewer scroll)
        {
            scrolling = new ReorderAutoScroll(scroll);
            scroll.ScrollChanged += (_, _) =>
            {
                // Recalculate using the viewport point, not a recycled tile or
                // the content position captured before scrolling.
                if (source is { } drag && drag.Index >= 0 && pointer is { } point && locate(point) is { } hit)
                    Show(hit.Space, hit.Slot.Mark);
                else { scrolling.Stop(); Hide(); }
            };
            scroll.Unloaded += (_, _) => Reset();
            scroll.IsVisibleChanged += (_, _) => { if (!scroll.IsVisible) Reset(); };
        }
        area.AllowDrop = true;
        area.AddHandler(DragDrop.DragEnterEvent, new DragEventHandler(Update), handledEventsToo: true);
        area.AddHandler(DragDrop.DragOverEvent, new DragEventHandler(Update), handledEventsToo: true);
        area.AddHandler(DragDrop.DragLeaveEvent, new DragEventHandler((_, e) =>
        {
            if (e.Data.GetDataPresent(format, autoConvert: false) && leave is null)
            {
                scrolling?.Stop();
                pointer = null;
                leave = layer.Dispatcher.BeginInvoke(new Action(Hide), DispatcherPriority.Render);
            }
        }), handledEventsToo: true);
        area.AddHandler(DragDrop.DropEvent, new DragEventHandler((_, e) => Process(e, drop: true)), handledEventsToo: true);

        void Update(object sender, DragEventArgs e) => Process(e, drop: false);
        void Process(DragEventArgs e, bool drop)
        {
            if (!e.Data.GetDataPresent(format, autoConvert: false) || e.Data.GetData(format, autoConvert: false) is not string id)
            { scrolling?.Stop(); pointer = null; return; }
            pointer = e.GetPosition(area);
            e.Handled = true;
            e.Effects = DragDropEffects.None;
            if ((e.AllowedEffects & effect) != 0)
            {
                if (source is not { } drag || drag.Id != id) source = (id, findSource(id));
                int index = source.Value.Index;
                if (index >= 0 && locate(pointer.Value) is { } hit)
                {
                    e.Effects = effect;
                    if (!drop)
                    {
                        Show(hit.Space, hit.Slot.Mark);
                        scrolling?.Update(pointer.Value);
                    }
                    else
                    {
                        Reset();
                        reorder(index, hit.Slot);
                    }
                    return;
                }
            }
            if (drop) Reset();
            else { scrolling?.Stop(); Hide(); }
        }
    }

    private void Show(UIElement space, Rect bounds)
    {
        leave?.Abort();
        leave = null;
        var origin = space.TranslatePoint(bounds.Location, layer);
        var mark = new Rect(origin, bounds.Size);
        if (shownMark == mark) return;
        shownMark = mark;
        Canvas.SetLeft(line, origin.X);
        Canvas.SetTop(line, origin.Y);
        line.Width = bounds.Width;
        line.Height = bounds.Height;
        line.Visibility = Visibility.Visible;
    }

    internal void Hide()
    {
        leave?.Abort();
        leave = null;
        shownMark = null;
        line.Visibility = Visibility.Collapsed;
    }

    internal void Reset()
    {
        scrolling?.Stop();
        source = null;
        Hide();
    }
}
