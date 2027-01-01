using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

internal readonly record struct ImageDetails(int Width, int Height, long Bytes)
{
    internal static ImageDetails Read(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        return Read(stream, token);
    }

    internal static ImageDetails Read(Stream stream, CancellationToken token)
    {
        stream.Position = 0;
        // Library-wide filtering only needs the PNG IHDR or GIF logical canvas.
        var header = new byte[24];
        var bytes = header.AsSpan(0, stream.Read(header, 0, header.Length));
        if (bytes.Length == 24 && bytes[0] == 0x89 && bytes.Slice(1, 7).SequenceEqual("PNG\r\n\x1a\n"u8) &&
            bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
            return new(BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16)),
                BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20)), stream.Length);
        if (bytes.Length >= 13 && (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)))
            return new(BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6)),
                BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(8)), stream.Length);
        stream.Position = 0;
        if (NativeWebp.Available && NativeWebp.IsWebp(stream) && NativeWebp.Dimensions(stream, token) is { } webp)
            return new(webp.Width, webp.Height, stream.Length);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        return Read(stream, decoder);
    }

    internal static ImageDetails Read(Stream stream, BitmapDecoder decoder)
    {
        if (decoder is not GifBitmapDecoder)
            return new(decoder.Frames[0].PixelWidth, decoder.Frames[0].PixelHeight, stream.Length);
        // A GIF's first frame may occupy only part of the logical canvas.
        stream.Position = 6;
        using var header = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        return new(header.ReadUInt16(), header.ReadUInt16(), stream.Length);
    }
}

// Viewport prefetch and pointer previews can each have their own concurrency budget.
internal sealed class ThumbnailDecoder(int concurrency)
{
    private readonly SemaphoreSlim slots = new(concurrency);
    internal bool HasCapacity => slots.CurrentCount > 0;

    internal async Task<BitmapSource?> LoadAsync(string path, int size, CancellationToken token,
        Action<ImageDetails>? details = null)
    {
        // Return the slot on the caller's context so a busy UI cannot accumulate
        // a queue of decoded bitmaps faster than it can present them.
        await slots.WaitAsync(token);
        try { return await Task.Run(() => MediaThumbnail.Load(path, size, token, details), token); }
        finally { slots.Release(); }
    }
}

internal static class MediaThumbnail
{
    internal static BitmapSource? Load(string path, int size, CancellationToken token = default,
        Action<ImageDetails>? details = null)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (NativeWebp.Available && NativeWebp.IsWebp(stream))
            {
                var full = NativeWebp.Still(NativeWebp.Read(stream, token), token);
                details?.Invoke(new(full.PixelWidth, full.PixelHeight, stream.Length));
                return NativeWebp.ResizeStill(full, size);
            }
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
            details?.Invoke(ImageDetails.Read(stream, decoder));
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            if (width >= height) bitmap.DecodePixelWidth = Math.Min(size, width);
            else bitmap.DecodePixelHeight = Math.Min(size, height);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or InvalidOperationException or FormatException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
