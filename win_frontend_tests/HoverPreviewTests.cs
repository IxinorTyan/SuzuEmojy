using System;
using System.IO;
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
        CheckGalleryCache();
        await CheckPreviewReplacement(library);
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

            var many = library.Images.First() with {
                Categories = Enumerable.Range(1, 20).Select(i => $"分组 {i}").ToArray(),
                Keywords = string.Join(" ", Enumerable.Range(1, 200).Select(i => $"关键词{i}"))
            };
            var view = (StickerPreview)preview.Surface.Child;
            preview.ShowAt(many, sample, new Point(compact.Left + 2, compact.Top + 2), compact);
            view.UpdateLayout();
            Require(view.Categories.Text == string.Join("、", many.Categories) && view.Keywords.Text == many.Keywords &&
                view.Categories.ActualHeight > view.CategoryLabel.DesiredSize.Height &&
                view.Keywords.ActualHeight > view.KeywordLabel.DesiredSize.Height && view.Scroller.ScrollableHeight > 0,
                $"Long metadata must wrap and scroll: {view.Categories.ActualHeight}, {view.Keywords.ActualHeight}, {view.Scroller.ScrollableHeight}.");
            view.Scroller.ScrollToEnd();
            view.UpdateLayout();
            Require(view.Scroller.VerticalOffset > 0, "The last keywords must be reachable.");
            Open(work, new Point(work.Right - 3, work.Bottom - 3));
            Require(view.Scroller.VerticalOffset == 0, "The next preview must start at the picture.");

            if (FluentMotion.VisibleMotion(owner))
            {
                await CheckExit(preview.HideHover);
                await CheckExit(() => preview.Schedule(library.Images.First(), new Button()));
                await CheckReversal();
            }

            async Task CheckReversal()
            {
                var item = library.Images.First();
                var position = new Point(work.Left + 3, work.Top + 3);
                preview.ShowAt(item, sample, position, work);
                var child = (FrameworkElement)preview.Surface.Child;
                var source = PresentationSource.FromVisual(child);
                Require(child.Opacity == 0, "A new hover preview must start with a transparent frame.");
                await WaitFor(() => child.Opacity == 1);
                preview.HideHover();
                Require(child.Opacity == 1, "Hover dismissal must keep the visible first frame.");
                bool reopened = false, continuous = false;
                void Reopen(object? sender, EventArgs e)
                {
                    double current = child.Opacity;
                    if (reopened || current is <= .2 or >= .8) return;
                    reopened = true;
                    preview.ShowAt(item, sample, position, work);
                    continuous = child.Opacity == current && source == PresentationSource.FromVisual(child);
                }
                CompositionTarget.Rendering += Reopen;
                try { await WaitFor(() => reopened || !preview.Surface.IsOpen); }
                finally { CompositionTarget.Rendering -= Reopen; }
                Require(reopened && continuous,
                    "Reopening during fade-out must not reset opacity or recreate the preview window.");
                await WaitFor(() => child.Opacity == 1);
                Require(preview.Surface.IsOpen, "The old exit must not close a reopened preview.");
                preview.Hide();
            }

            static async Task WaitFor(Func<bool> ready)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!ready())
                {
                    Require(clock.Elapsed < TimeSpan.FromSeconds(2), "Timed out waiting for a hover animation frame.");
                    await Task.Delay(8);
                }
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
                bool sawPartialOpacity = false;
                void Sample(object? sender, EventArgs e) => sawPartialOpacity |= child.Opacity is > .08 and < .92;
                CompositionTarget.Rendering += Sample;
                try { await WaitFor(() => !preview.Surface.IsOpen); }
                finally { CompositionTarget.Rendering -= Sample; }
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

    private static async Task CheckPreviewReplacement(LibrarySnapshot library)
    {
        var image = new Image();
        var slot = new FilePreviewLoader(image, null);
        var still = library.Images.First(item => !item.Animated).Path;
        int discarded = 0, presented = 0;
        var old = slot.Load(still, 32, _ => discarded++);
        var latest = slot.Load(still, 64, source => { image.Source = source; presented++; });
        await Task.WhenAll(old, latest);
        Require(discarded == 0 && presented == 1 && image.Source is not null,
            "Replacing a preview must publish only the newest file request.");
        var original = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri(still));
        Require(slot.Details == new ImageDetails(original.PixelWidth, original.PixelHeight, new FileInfo(still).Length),
            "Preview metadata must describe the original file, not the resized bitmap.");
        var closing = slot.Load(still, 32, _ => discarded++);
        slot.Stop();
        await closing;
        Require(discarded == 0, "Closing a preview must suppress pending first frames.");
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

    private static void CheckGalleryCache()
    {
        var cache = new GalleryThumbnailCache();
        var small = new System.Windows.Media.Imaging.WriteableBitmap(96, 96, 96, 96, PixelFormats.Bgra32, null);
        for (int i = 0; i < 162; i++) cache.Put(i.ToString(), small, 96);
        Require(cache.TryGet("0", out var first, out _) && first == small,
            "Two 81-card views at 96 pixels fit together in the gallery cache.");

        // 32 larger thumbnails fill the 8 MiB budget. Touch the first before adding one more.
        var large = new System.Windows.Media.Imaging.WriteableBitmap(256, 256, 96, 96, PixelFormats.Bgra32, null);
        for (int i = 0; i < 32; i++) cache.Put("large" + i, large, 256);
        Require(!cache.TryGet("0", out _, out _) && cache.TryGet("large0", out _, out _),
            "Filling the byte budget must evict the old small thumbnails.");
        cache.Put("next", large, 256);
        Require(cache.TryGet("large0", out _, out _) && !cache.TryGet("large1", out _, out _),
            "At the byte limit the least recently used thumbnail must be evicted.");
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
