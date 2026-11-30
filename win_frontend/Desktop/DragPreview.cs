using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using SuzuEmojy.Windows.Controls;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace SuzuEmojy.Windows.Desktop;

// A separate, mouse-transparent surface keeps the drag image visible outside the source window.
internal sealed class DragPreview : IDisposable
{
    internal readonly record struct Payload(IDataObject Data, DragDropEffects Effects, FrameworkElement Artwork);
    private readonly HwndSource surface;
    private Forms.Screen? monitor;
    private Drawing.Point? lastCursor;
    private Drawing.Point? location;
    internal nint Handle => surface.Handle;

    internal DragPreview(FrameworkElement artwork, Drawing.Point cursor)
    {
        const int popup = unchecked((int)0x80000000);
        const int topmost = 0x8, transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
        surface = new HwndSource(new HwndSourceParameters("SuzuEmojy drag preview")
        {
            WindowStyle = popup, ExtendedWindowStyle = topmost | transparent | toolWindow | noActivate,
            UsesPerPixelOpacity = true, PositionX = cursor.X, PositionY = cursor.Y, Width = 1, Height = 1,
        });
        surface.SizeToContent = SizeToContent.WidthAndHeight;
        surface.RootVisual = artwork;
        artwork.UpdateLayout();
        MoveTo(cursor);
    }

    internal static void Attach(Button source, Func<Payload?> prepare, Action? pressed = null, Action? finished = null,
        Func<bool>? allowed = null)
    {
        Point? origin = null;
        source.PreviewMouseLeftButtonDown += (_, e) => { pressed?.Invoke(); origin = e.GetPosition(source); };
        source.PreviewMouseLeftButtonUp += (_, _) => origin = null;
        source.PreviewMouseMove += (_, e) =>
        {
            if (origin is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
            var delta = e.GetPosition(source) - start;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (allowed?.Invoke() == false) return;
            origin = null;
            e.Handled = true;
            source.ReleaseMouseCapture();
            try { if (prepare() is { } payload) Run(source, payload); }
            finally { finished?.Invoke(); }
        };
    }

    private static void Run(Button source, Payload payload)
    {
        using var preview = new DragPreview(payload.Artwork, Forms.Cursor.Position);
        void Follow(object sender, GiveFeedbackEventArgs e) => preview.MoveTo(Forms.Cursor.Position);
        source.GiveFeedback += Follow;
        try { DragDrop.DoDragDrop(source, payload.Data, payload.Effects); }
        finally { source.GiveFeedback -= Follow; }
    }

    internal void MoveTo(Drawing.Point cursor)
    {
        if (lastCursor == cursor) return;
        lastCursor = cursor;
        if (monitor is null || !monitor.Bounds.Contains(cursor)) monitor = Forms.Screen.FromPoint(cursor);
        var size = WindowPlacementNative.Bounds(Handle)!.Value.Size;
        var work = monitor.WorkingArea;
        var gap = (int)Math.Ceiling(16 * surface.CompositionTarget.TransformToDevice.M11);
        var next = CursorPlacement.Choose(cursor, work, size, gap);
        if (location == next) return;
        WindowPlacementNative.ShowAt(Handle, next);
        location = next;
    }

    internal static Border ForSticker(Button source, ImageSource? thumbnail, string name) => Frame(source, thumbnail is null
        ? Label(source, FluentGlyph.Create("tiles", 22, source), name)
        : new Image { Source = thumbnail, Width = 54, Height = 54, Stretch = Stretch.Uniform });

    internal static Border ForCategory(Button source, Category category) =>
        Frame(source, Label(source, CategoryIcon.Create(category, 22, source), category.Name));

    private static DockPanel Label(Button source, FrameworkElement icon, string name)
    {
        var tile = new Viewbox { Child = icon, Width = 22, Height = 22, StretchDirection = StretchDirection.DownOnly,
            Margin = new Thickness(0, 0, 7, 0) };
        DockPanel.SetDock(tile, Dock.Left);
        var row = new DockPanel { MaxWidth = 158 };
        row.Children.Add(tile);
        row.Children.Add(new TextBlock { Text = name, FontFamily = source.FontFamily, FontSize = source.FontSize,
            Foreground = source.Foreground, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return row;
    }

    private static Border Frame(Button source, UIElement child) => new()
    {
        Child = child, Padding = new Thickness(5), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
        Background = (Brush)source.FindResource("PreviewSurface"), BorderBrush = (Brush)source.FindResource("PreviewEdge"),
        IsHitTestVisible = false, UseLayoutRounding = true,
    };

    public void Dispose() => surface.Dispose();
}
