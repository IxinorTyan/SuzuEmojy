using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace SuzuEmojy.Windows.Controls;

// Owns scrolling only while an internal reorder hovers at a viewport edge.
// A timer also advances a stationary OLE drag, without requiring MouseMove.
internal sealed class ReorderAutoScroll
{
    private readonly FluentScrollViewer scroll;
    private readonly DispatcherTimer timer;
    private Point pointer;
    private long previous;
    internal bool Active => timer.IsEnabled;

    internal ReorderAutoScroll(FluentScrollViewer scroll)
    {
        this.scroll = scroll;
        timer = new DispatcherTimer(DispatcherPriority.Input, scroll.Dispatcher) { Interval = TimeSpan.FromMilliseconds(16) };
        timer.Tick += (_, _) =>
        {
            long now = Stopwatch.GetTimestamp();
            Advance((now - previous) / (double)Stopwatch.Frequency);
            previous = now;
        };
        scroll.Unloaded += (_, _) => Stop();
        scroll.IsVisibleChanged += (_, _) => { if (!scroll.IsVisible) Stop(); };
    }

    internal static double Speed(Point point, double width, double height)
    {
        if (width <= 0 || height <= 0 || point.X < 0 || point.X > width || point.Y < 0 || point.Y > height) return 0;
        double band = Math.Min(48, height / 4);
        double depth = point.Y < band ? (point.Y - band) / band : point.Y > height - band ? (point.Y - height + band) / band : 0;
        return 960 * depth * Math.Abs(depth);
    }

    internal void Update(Point point)
    {
        pointer = point;
        double speed = Speed(point, scroll.ViewportWidth, scroll.ViewportHeight);
        if (speed == 0 || speed < 0 && scroll.VerticalOffset == 0 || speed > 0 && scroll.VerticalOffset >= scroll.ScrollableHeight)
        { Stop(); return; }
        if (Active) return;
        scroll.CancelScrollMotion();
        previous = Stopwatch.GetTimestamp();
        timer.Start();
    }

    internal void Advance(double seconds)
    {
        if (!Active) return;
        double speed = Speed(pointer, scroll.ViewportWidth, scroll.ViewportHeight);
        double next = RuntimePrimitives.Clamp(scroll.VerticalOffset + speed * RuntimePrimitives.Clamp(seconds, 0, 1.0 / 30), 0, scroll.ScrollableHeight);
        if (speed == 0 || next == scroll.VerticalOffset) { Stop(); return; }
        scroll.ScrollToVerticalOffset(next);
    }

    internal void Stop() => timer.Stop();
}
