using System;
using System.Windows;

namespace SuzuEmojy.Windows;

// WPF's custom popup callback uses screen pixels for its size and returned offset.
internal readonly record struct HoverPreviewPlacement(Point Cursor, Rect Work, double Gap)
{
    internal double FitScale(Size size)
    {
        double horizontalRoom = Math.Max(Cursor.X - Work.Left, Work.Right - Cursor.X) - Gap;
        double verticalRoom = Math.Max(Cursor.Y - Work.Top, Work.Bottom - Cursor.Y) - Gap;
        double beside = Math.Min(horizontalRoom / size.Width, Work.Height / size.Height);
        double aboveOrBelow = Math.Min(Work.Width / size.Width, verticalRoom / size.Height);
        return Math.Min(1, Math.Max(beside, aboveOrBelow));
    }

    internal Point Offset(Size size) => new(
        PlaceAxis(Cursor.X, Work.Left, Work.Right, size.Width) - Cursor.X,
        PlaceAxis(Cursor.Y, Work.Top, Work.Bottom, size.Height) - Cursor.Y);

    private double PlaceAxis(double cursor, double start, double end, double extent)
    {
        double after = cursor + Gap, before = cursor - Gap - extent, last = end - extent;
        if (after >= start && after <= last) return after;
        if (before >= start && before <= last) return before;
        // The other axis can keep the pointer clear while this one is clamped.
        return RuntimePrimitives.Clamp(after, start, Math.Max(start, last));
    }
}
