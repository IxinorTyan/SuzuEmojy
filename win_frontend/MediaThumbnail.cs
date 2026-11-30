using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

// Viewport prefetch and pointer previews can each have their own concurrency budget.
internal sealed class ThumbnailDecoder(int concurrency)
{
    private readonly SemaphoreSlim slots = new(concurrency);

    internal async Task<BitmapSource?> LoadAsync(string path, int size, CancellationToken token)
    {
        // Return the slot on the caller's context so a busy UI cannot accumulate
        // a queue of decoded bitmaps faster than it can present them.
        await slots.WaitAsync(token);
        try { return await Task.Run(() => MediaThumbnail.Load(path, size, token), token); }
        finally { slots.Release(); }
    }
}

internal static class MediaThumbnail
{
    internal static BitmapSource? Load(string path, int size, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (NativeWebp.Available && NativeWebp.IsWebp(stream))
                return NativeWebp.ResizeStill(NativeWebp.Still(NativeWebp.Read(stream, token), token), size);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            var width = frame.PixelWidth;
            var height = frame.PixelHeight;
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
