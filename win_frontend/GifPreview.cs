using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using DrawingImaging = System.Drawing.Imaging;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows;

/// <summary>Decode one animated preview at a time without a PNG encode/decode per frame.</summary>
internal sealed class GifPreview : IDisposable
{
    private const DrawingImaging.PixelFormat PixelFormat = DrawingImaging.PixelFormat.Format32bppPArgb;
    private readonly Stream? ownedSource;
    private readonly Drawing.Image gif;
    private readonly Drawing.Bitmap pixels;
    private readonly byte[]? delays;
    private int remaining, frame;
    internal int Plays { get; }
    internal int FrameCount { get; }
    private const int PixelBudget = 16_000_000;
    internal bool Streaming { get; }
    private readonly bool nearNative;
    private WriteableBitmap? bitmap;
    internal WriteableBitmap Bitmap
    {
        get
        {
            if (bitmap is null)
            {
                bitmap = new WriteableBitmap(pixels.Width, pixels.Height, 96, 96, PixelFormats.Pbgra32, null);
                UpdatePixels();
            }
            return bitmap;
        }
    }

    private GifPreview(Stream? ownedSource, Drawing.Image gif, int frameCount, int maxSide, bool bounded)
    {
        this.ownedSource = ownedSource;
        this.gif = gif;
        FrameCount = frameCount;
        delays = Property(gif, 0x5100);
        var loop = Property(gif, 0x5101);
        remaining = loop is { Length: >= 2 } ? BitConverter.ToUInt16(loop, 0) : -1;
        Plays = remaining == 0 ? 0 : Math.Max(1, remaining + 1);
        if (remaining == 0) remaining = int.MaxValue;

        double scale = Math.Min(1.0, (double)maxSide / Math.Max(gif.Width, gif.Height));
        int width = Math.Max(1, (int)(gif.Width * scale));
        int height = Math.Max(1, (int)(gif.Height * scale));
        Streaming = bounded && (long)width * height * 4 * frameCount > PixelBudget;
        // Only streaming previews pay the sampling cost on every loop. At 1:1
        // GDI+ can return the active frame directly in premultiplied format.
        pixels = Streaming && width == gif.Width && height == gif.Height && gif is Drawing.Bitmap original
            ? original : new Drawing.Bitmap(width, height, PixelFormat);
        nearNative = Streaming && width >= gif.Width * 0.85 && height >= gif.Height * 0.85;
    }

    internal static GifPreview? Open(string path, int maxSide) =>
        Open(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), maxSide);

    // By default owns the stream, including the no-animation and invalid-data paths.
    internal static GifPreview? Open(Stream source, int maxSide, int bufferedFrames = 0, bool leaveOpen = false)
    {
        var ownedSource = leaveOpen ? null : source;
        Drawing.Image? gif = null;
        var keep = false;
        try
        {
            gif = Drawing.Image.FromStream(source);
            if (Array.IndexOf(gif.FrameDimensionsList, DrawingImaging.FrameDimension.Time.Guid) < 0)
                return null;
            var frames = gif.GetFrameCount(DrawingImaging.FrameDimension.Time);
            if (frames < 2) return null;
            if (bufferedFrames > 0)
            {
                if (frames > 1200 || (long)gif.Width * gif.Height * frames > 160_000_000) return null;
                int retained = Math.Min(bufferedFrames, frames);
                double scale = Math.Sqrt(PixelBudget / (4d * retained * gif.Width * gif.Height));
                if (scale < 1) maxSide = Math.Min(maxSide, (int)(Math.Max(gif.Width, gif.Height) * scale));
            }
            var preview = new GifPreview(ownedSource, gif, frames, maxSide, bufferedFrames > 0);
            keep = true;
            return preview;
        }
        finally
        {
            if (!keep) { gif?.Dispose(); ownedSource?.Dispose(); }
        }
    }

    private static byte[]? Property(Drawing.Image image, int id) =>
        Array.IndexOf(image.PropertyIdList, id) < 0 ? null : image.GetPropertyItem(id)?.Value;

    internal TimeSpan Delay => TimeSpan.FromMilliseconds(DelayMs);

    // Decode/composite off the dispatcher, detach frame pixels and spend at
    // most 16 MB on each preview regardless of frame count or requested size.
    internal static PreviewFrames? DecodeFrames(Stream source, int maxSide, CancellationToken token)
    {
        using var owned = source;
        if (source.Length > StickerPreviewMedia.AnimationLimit) return null;
        token.ThrowIfCancellationRequested();
        using var decoded = Open(source, maxSide, bufferedFrames: int.MaxValue);
        if (decoded is null) return null;
        var frames = new BitmapSource[decoded.FrameCount];
        var times = new int[frames.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            frames[i] = decoded.Snapshot();
            times[i] = decoded.DelayMs;
            if (i + 1 < frames.Length) decoded.Advance();
        }
        return new(frames, times, decoded.Plays);
    }

    internal int DelayMs
    {
        get
        {
            uint ticks = delays is { } samples && frame < samples.Length / 4 ? BitConverter.ToUInt32(samples, frame * 4) : 0;
            return ticks is > 0 and <= ushort.MaxValue ? (int)ticks * 10 : 100;
        }
    }

    internal int SimilarityDelay(int index)
    {
        uint ticks = delays is { } samples && index < samples.Length / 4 ? BitConverter.ToUInt32(samples, index * 4) : 0;
        return ticks is < 2 or > ushort.MaxValue ? 100 : (int)ticks * 10;
    }

    internal bool Advance()
    {
        var next = frame + 1;
        if (next == FrameCount)
        {
            if (remaining <= 0) return false;
            if (remaining < int.MaxValue) remaining--;
            next = 0;
        }
        frame = next;
        gif.SelectActiveFrame(DrawingImaging.FrameDimension.Time, frame);
        if (bitmap is not null) UpdatePixels();
        return true;
    }


    private static void DrawFrame(Drawing.Image gif, Drawing.Bitmap pixels, bool nearNative = false)
    {
        using (var graphics = Drawing.Graphics.FromImage(pixels))
        {
            graphics.CompositingMode = Drawing.Drawing2D.CompositingMode.SourceCopy;
            if (nearNative)
            {
                // Align pixel centers for slight reductions; retain the wider bicubic filter below 85%.
                graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.Bilinear;
                graphics.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;
            }
            else graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.Clear(Drawing.Color.Transparent);
            graphics.DrawImage(gif, 0, 0, pixels.Width, pixels.Height);
        }
    }

    private DrawingImaging.BitmapData LockFrame()
    {
        if (pixels != gif) DrawFrame(gif, pixels, nearNative);
        return pixels.LockBits(new Drawing.Rectangle(0, 0, pixels.Width, pixels.Height),
            DrawingImaging.ImageLockMode.ReadOnly, PixelFormat);
    }

    // Copy directly from the composited GDI frame; no dispatcher-bound intermediate.
    internal BitmapSource Snapshot()
    {
        var data = LockFrame();
        try
        {
            var result = BitmapSource.Create(data.Width, data.Height, 96, 96, PixelFormats.Pbgra32,
                null, data.Scan0, data.Stride * data.Height, data.Stride);
            result.Freeze();
            return result;
        }
        finally { pixels.UnlockBits(data); }
    }

    private void UpdatePixels()
    {
        var data = LockFrame();
        try
        {
            bitmap!.WritePixels(new Int32Rect(0, 0, pixels.Width, pixels.Height),
                data.Scan0, data.Stride * data.Height, data.Stride);
        }
        finally { pixels.UnlockBits(data); }
    }

    public void Dispose()
    {
        if (pixels != gif) pixels.Dispose();
        gif.Dispose();
        ownedSource?.Dispose();
    }
}
