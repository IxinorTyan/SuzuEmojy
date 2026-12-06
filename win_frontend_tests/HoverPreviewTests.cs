using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

internal static class HoverPreviewTests
{
    internal static async Task Run(LibrarySnapshot library)
    {
        CheckGeometry();
        await CheckThumbnailDecoder(library);
        var monitor = WindowPlacementNative.Displays().Single(display => display.Primary).WorkArea;
        var work = new Rect(monitor.X, monitor.Y, monitor.Width, monitor.Height);
        var owner = new Window { Width = 160, Height = 120, Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
        FluentTheme.Apply(owner, library);
        owner.Show();
        try
        {
            using var preview = new PreviewPopup(owner, library);
            var sample = new DrawingImage(new GeometryDrawing(Brushes.Red, null, new RectangleGeometry(new Rect(0, 0, 12, 12))));
            var full = Open(work, new Point(work.Right - 3, work.Bottom - 3));
            var compact = new Rect(work.Left + 10, work.Top + 10, Math.Min(360, work.Width / 2), Math.Min(240, work.Height / 2));
            var reduced = Open(compact, new Point(compact.Left + compact.Width / 2, compact.Top + compact.Height / 2));
            var restored = Open(work, new Point(work.Left + 3, work.Top + 3));
            Require(reduced.Width < full.Width && restored.Size == full.Size,
                "A quickly reopened preview must shrink and then restore its usual size before it is shown.");

            if (FluentMotion.VisibleMotion(owner))
            {
                await CheckExit(preview.HideHover);
                await CheckExit(() => preview.Schedule(library.Images.First(), new Button()));
            }

            async Task CheckExit(Action leave)
            {
                preview.ShowAt(library.Images.First(), sample, new Point(work.Left + 3, work.Top + 3), work);
                var child = (FrameworkElement)preview.Surface.Child;
                var entrance = System.Diagnostics.Stopwatch.StartNew();
                while (child.Opacity < .95 && entrance.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(15);
                bool wasOpen = preview.Surface.IsOpen;
                double wasOpacity = child.Opacity;
                Require(wasOpen && wasOpacity >= .95,
                    $"Hover entrance did not finish: {wasOpen}/{wasOpacity}, visual: {child.IsLoaded}/{child.IsVisible}, " +
                    $"animated: {child.HasAnimatedProperties}, base: {child.GetAnimationBaseValue(UIElement.OpacityProperty)}.");
                leave();
                Require(preview.Surface.IsOpen && child.HasAnimatedProperties,
                    $"Hover exit did not start: before {wasOpen}/{wasOpacity}, after {preview.Surface.IsOpen}/{child.Opacity}, " +
                    $"animated: {child.HasAnimatedProperties}, owner: {owner.IsLoaded}/{owner.IsVisible}/{FluentMotion.Enabled(owner)}.");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                bool sawPartialOpacity = false;
                while (preview.Surface.IsOpen && clock.Elapsed < TimeSpan.FromSeconds(2))
                {
                    await Task.Delay(15);
                    sawPartialOpacity |= child.Opacity is > .08 and < .92;
                }
                Require(sawPartialOpacity && !preview.Surface.IsOpen,
                    "The hover popup must paint at an intermediate opacity and then close.");
                preview.Hide();
            }

            Rect Open(Rect area, Point cursor)
            {
                preview.ShowAt(library.Images.First(), sample, cursor, area);
                var hwnd = ((HwndSource)PresentationSource.FromVisual(preview.Surface.Child)!).Handle;
                const int passThrough = 0x20, noActivate = 0x08000000;
                Require((GetWindowLongW(hwnd, -20) & (passThrough | noActivate)) == (passThrough | noActivate),
                    "The native hover window must pass mouse input through without activating.");
                var bounds = WindowPlacementNative.Bounds(hwnd)!.Value;
                var shown = new Rect(bounds.X, bounds.Y, bounds.Width, bounds.Height);
                Require(area.Contains(shown) && !shown.Contains(cursor) && !owner.IsActive,
                    $"The rendered preview {shown} must stay within {area} and clear of the pointer {cursor}.");
                preview.Hide();
                return shown;
            }
        }
        finally { owner.Close(); }
    }

    private static async Task CheckThumbnailDecoder(LibrarySnapshot library)
    {
        var decoder = new ThumbnailDecoder(1);
        var sample = library.Images.First(item => !item.Animated).Path;
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await decoder.LoadAsync(sample, 64, canceled.Token);
            throw new InvalidOperationException("Canceled thumbnail work should not reach the decoder.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        var thumbnail = await decoder.LoadAsync(sample, 64, CancellationToken.None);
        Require(thumbnail is { IsFrozen: true } && Math.Max(thumbnail.PixelWidth, thumbnail.PixelHeight) <= 64,
            "The next preview must still get a bounded bitmap safe to present on the UI thread.");
    }

    private static void CheckGeometry()
    {
        // A left-hand secondary display with a taskbar-reserved work area and scaled pixel sizes.
        var work = new Rect(-1600, -180, 1600, 900);
        var full = new Size(500, 550);
        foreach (bool left in new[] { true, false })
        foreach (bool top in new[] { true, false })
        {
            var cursor = new Point(left ? work.Left + 1 : work.Right - 1, top ? work.Top + 1 : work.Bottom - 1);
            var placement = new HoverPreviewPlacement(cursor, work, 19);
            var offset = placement.Offset(full);
            Require(placement.FitScale(full) == 1 && (offset.X > 0) == left && (offset.Y > 0) == top,
                "A preview should flip inward at all four screen corners without shrinking.");
            CheckBounds(placement, full);
        }

        var narrow = new HoverPreviewPlacement(new Point(200, 1000), new Rect(0, 0, 400, 1080), 15);
        var narrowPreview = new Size(360, 500);
        Require(narrow.FitScale(narrowPreview) == 1, "One clear axis should be enough to keep the original size.");
        CheckBounds(narrow, narrowPreview);
        var compact = new HoverPreviewPlacement(new Point(400, 300), new Rect(0, 0, 800, 600), 15);
        var oversized = new Size(1000, 1040);
        var scale = compact.FitScale(oversized);
        Require(scale is > 0 and < 1, "An oversized preview should shrink only when neither axis has space.");
        CheckBounds(compact, new Size(oversized.Width * scale, oversized.Height * scale));

        static void CheckBounds(HoverPreviewPlacement placement, Size size)
        {
            var offset = placement.Offset(size);
            var bounds = new Rect(placement.Cursor + (Vector)offset, size);
            Require(placement.Work.Contains(bounds) && !bounds.Contains(placement.Cursor),
                "The preview must be within the work area with the pointer outside its bounds.");
        }
    }

    private static void Require(bool check, string message)
    {
        if (!check) throw new InvalidOperationException(message);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);
}
