using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;
using Drawing = System.Drawing;

internal static class DragPreviewTests
{
    internal static void Run(LibrarySnapshot library)
    {
        var button = new Button();
        var owner = new Window { Content = button };
        try
        {
            FluentTheme.Apply(owner, library);
            var thumbnail = new DrawingImage(new GeometryDrawing(Brushes.Orange, null, new RectangleGeometry(new Rect(0, 0, 20, 20))));
            var sticker = DragPreview.ForSticker(button, thumbnail, "测试.png");
            var category = DragPreview.ForCategory(button, new Category("测试收藏夹", "🦊", null));
            var fallback = DragPreview.ForSticker(button, null, "看得到文件名.webp");
            Require(sticker.Child is Image image && ReferenceEquals(image.Source, thumbnail),
                "The dragged image must use the sticker's thumbnail.");
            Require(category.Child is DockPanel folder && folder.Children[0] is Viewbox { Child: TextBlock { Text: "🦊" } } &&
                folder.Children[1] is TextBlock { Text: "测试收藏夹" }, "The dragged folder must carry its own icon and name.");
            Require(fallback.Child is DockPanel file && file.Children[1] is TextBlock { Text: "看得到文件名.webp" },
                "A sticker without a decoded thumbnail must still be identifiable.");

            var work = WindowPlacementNative.Displays().Single(display => display.Primary).WorkArea;
            CheckWindow(sticker, work);
            CheckWindow(category, work);
        }
        finally { owner.Close(); }
    }

    private static void CheckWindow(Border artwork, Drawing.Rectangle work)
    {
        artwork.Opacity = 0;
        var start = new Drawing.Point(work.Left + 5, work.Top + 5);
        var edge = new Drawing.Point(work.Right - 2, work.Bottom - 2);
        nint handle;
        using (var preview = new DragPreview(artwork, start))
        {
            handle = preview.Handle;
            const int styles = 0x00080000 | 0x08000000 | 0x80 | 0x20 | 0x8;
            Require((GetWindowLongW(handle, -20) & styles) == styles && IsWindowVisible(handle),
                "Drag feedback must be layered, topmost, non-activating, absent from the taskbar, and mouse-transparent.");
            var first = WindowPlacementNative.Bounds(handle)!.Value;
            Require(first.Width > 20 && first.Height > 20 && first.Left > start.X && first.Top > start.Y,
                $"The drag image must open next to the pointer at its measured size: {first}.");
            preview.MoveTo(edge);
            var moved = WindowPlacementNative.Bounds(handle)!.Value;
            Require(work.Contains(moved) && moved.Size == first.Size && moved.Right < edge.X && moved.Bottom < edge.Y,
                "The drag image must follow the pointer and turn inward at a screen edge.");
        }
        Require(!IsWindow(handle), "Finishing or cancelling a drag must destroy the preview window.");
    }

    private static void Require(bool check, string message)
    {
        if (!check) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool IsWindow(nint window);
}
