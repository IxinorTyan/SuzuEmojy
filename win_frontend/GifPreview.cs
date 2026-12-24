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
    private readonly Stream source;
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

    private GifPreview(Stream source, Drawing.Image gif, int frameCount, int maxSide, bool bounded)
    {
        this.source = source;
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

    // Owns the stream, including the no-animation and invalid-data paths.
    internal static GifPreview? Open(Stream source, int maxSide, int bufferedFrames = 0)
    {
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
            var preview = new GifPreview(source, gif, frames, maxSide, bufferedFrames > 0);
            keep = true;
            return preview;
        }
        finally
        {
            if (!keep) { gif?.Dispose(); source.Dispose(); }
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

    internal static byte[]? Resize(Stream source, GifBitmapDecoder decoder, int limit, CancellationToken token)
    {
        var (width, height, _) = ImageDetails.Read(source, decoder);
        var (w, h) = ImportImageSize.Target(width, height, limit);
        if ((w, h) == (width, height)) return null;
        if (!LegacyAnimatedGif.Available) throw new NotSupportedException("suzu-legacy-palette.dll");
        // GDI+ invents a repeat count of 1 when no loop extension exists.
        var metadata = decoder.Metadata as BitmapMetadata;
        int? repeats = metadata?.GetQuery("/appext/application") is byte[] app &&
            (app.AsSpan().SequenceEqual("NETSCAPE2.0"u8) || app.AsSpan().SequenceEqual("ANIMEXTS1.0"u8)) &&
            metadata.GetQuery("/appext/data") is byte[] { Length: >= 4 } data && data[1] == 1
            ? BitConverter.ToUInt16(data, 2) : null;
        source.Position = 0;
        using var image = Drawing.Image.FromStream(source);
        using var scaled = new Drawing.Bitmap(w, h, DrawingImaging.PixelFormat.Format32bppArgb);
        var timing = Property(image, 0x5100);
        int count = image.GetFrameCount(DrawingImaging.FrameDimension.Time);
        var bgra = new byte[w * h * 4];
        return LegacyAnimatedGif.Build((add, loop) =>
        {
            loop(repeats);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (i > 0) image.SelectActiveFrame(DrawingImaging.FrameDimension.Time, i);
                DrawFrame(image, scaled);
                var data = scaled.LockBits(new Drawing.Rectangle(0, 0, w, h),
                    DrawingImaging.ImageLockMode.ReadOnly, scaled.PixelFormat);
                try { System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bgra, 0, bgra.Length); }
                finally { scaled.UnlockBits(data); }
                var delay = timing is not null && i < timing.Length / 4 ? BitConverter.ToUInt32(timing, i * 4) : 0;
                add(bgra, w, h, delay * 10d);
            }
        }, removeHiddenRgb: true, token, fullFrames: true, preserveTiming: true);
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
        source.Dispose();
    }
}
