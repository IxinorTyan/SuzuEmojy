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
    private readonly int plays;
    internal int FrameCount { get; }
    internal WriteableBitmap Bitmap { get; }

    private GifPreview(Stream source, Drawing.Image gif, int frameCount, int maxSide)
    {
        this.source = source;
        this.gif = gif;
        FrameCount = frameCount;
        delays = Property(gif, 0x5100);
        var loop = Property(gif, 0x5101);
        remaining = loop is { Length: >= 2 } ? BitConverter.ToUInt16(loop, 0) : -1;
        plays = remaining == 0 ? 0 : Math.Max(1, remaining + 1);
        if (remaining == 0) remaining = int.MaxValue;

        double scale = Math.Min(1.0, (double)maxSide / Math.Max(gif.Width, gif.Height));
        int width = Math.Max(1, (int)(gif.Width * scale));
        int height = Math.Max(1, (int)(gif.Height * scale));
        Bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
        pixels = new Drawing.Bitmap(width, height, PixelFormat);
        try { UpdatePixels(); }
        catch { pixels.Dispose(); throw; }
    }

    internal static GifPreview? Open(string path, int maxSide) =>
        Open(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), maxSide);

    // Owns the stream, including the no-animation and invalid-data paths.
    internal static GifPreview? Open(Stream source, int maxSide, bool bounded = false)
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
            if (bounded)
            {
                if (frames > 1200 || (long)gif.Width * gif.Height * frames > 160_000_000) return null;
                maxSide = Math.Min(maxSide, (int)Math.Sqrt(4_000_000 / frames));
            }
            var preview = new GifPreview(source, gif, frames, maxSide);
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

    internal TimeSpan Delay => TimeSpan.FromMilliseconds(delays is { } samples && frame < samples.Length / 4
        ? Math.Max(20, 10.0 * BitConverter.ToUInt32(samples, frame * 4)) : 100);

    // Decode/composite off the dispatcher, detach frame pixels and spend at
    // most 16 MB on each preview regardless of frame count or requested size.
    internal static PreviewFrames? DecodeFrames(Stream source, int maxSide, CancellationToken token)
    {
        using var owned = source;
        if (source.Length > StickerPreviewMedia.AnimationLimit) return null;
        token.ThrowIfCancellationRequested();
        using var decoded = Open(source, maxSide, bounded: true);
        if (decoded is null) return null;
        var bitmap = decoded.Bitmap;
        int w = bitmap.PixelWidth, h = bitmap.PixelHeight, stride = w * 4;
        var pixels = new byte[stride * h];
        var frames = new BitmapSource[decoded.FrameCount];
        var times = new int[frames.Length];
        for (int i = 0; i < frames.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            bitmap.CopyPixels(pixels, stride, 0);
            var frame = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, stride);
            frame.Freeze();
            frames[i] = frame;
            uint ticks = decoded.delays is { } delays && i < delays.Length / 4 ? BitConverter.ToUInt32(delays, i * 4) : 0;
            times[i] = ticks is > 0 and <= ushort.MaxValue ? (int)ticks * 10 : 100;
            if (i + 1 < frames.Length) decoded.Advance();
        }
        return new(frames, times, decoded.plays);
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
        UpdatePixels();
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

    private static void DrawFrame(Drawing.Image gif, Drawing.Bitmap pixels)
    {
        using (var graphics = Drawing.Graphics.FromImage(pixels))
        {
            graphics.CompositingMode = Drawing.Drawing2D.CompositingMode.SourceCopy;
            graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.Clear(Drawing.Color.Transparent);
            graphics.DrawImage(gif, 0, 0, pixels.Width, pixels.Height);
        }
    }

    private void UpdatePixels()
    {
        DrawFrame(gif, pixels);
        var data = pixels.LockBits(new Drawing.Rectangle(0, 0, pixels.Width, pixels.Height),
            DrawingImaging.ImageLockMode.ReadOnly, PixelFormat);
        try
        {
            Bitmap.WritePixels(new Int32Rect(0, 0, pixels.Width, pixels.Height),
                data.Scan0, data.Stride * data.Height, data.Stride);
        }
        finally { pixels.UnlockBits(data); }
    }

    public void Dispose()
    {
        pixels.Dispose();
        gif.Dispose();
        source.Dispose();
    }
}
