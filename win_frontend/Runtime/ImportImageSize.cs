using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

internal static class ImportImageSize
{
    internal const int MaxSide = 720;
    internal const string Setting = "import_max_side";

    // Zero or absent means no custom limit; ordinary imports still use MaxSide.
    internal static int? Configured(Dictionary<string, JsonElement> settings) =>
        settings.TryGetValue(Setting, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int side) && side > 0 ? Math.Min(side, MaxSide) : null;

    internal static (int Width, int Height) Target(int width, int height, int limit)
    {
        if (limit is < 1 or > MaxSide) throw new ArgumentOutOfRangeException(nameof(limit));
        int longest = Math.Max(width, height);
        if (longest <= limit) return (width, height);
        return (Fit(width), Fit(height));

        int Fit(int edge) => Math.Max(1, (int)Math.Round((double)edge * limit / longest));
    }

    internal static BitmapSource? Fit(FileStream file, BitmapSource image, CancellationToken token)
    {
        if (Math.Max(image.PixelWidth, image.PixelHeight) <= MaxSide) return image;
        return ResourceIdentityV1.DecodePng(new MemoryStream(Resize(file.Name, MaxSide, false, token)), token);
    }

    // Both the Android JNI entry point and this one decode the original file in native/resize.
    internal static byte[] Resize(string path, int limit, bool animated, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int size = suzu_resize_v1(path, path.Length, limit, animated ? 1 : 0,
            () => token.IsCancellationRequested ? 1 : 0, out var data);
        if (size < 0) throw new IOException(path);
        if (size == 0)
        {
            token.ThrowIfCancellationRequested();
            throw new FormatException();
        }
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, size);
            return bytes;
        }
        finally { suzu_resize_free(data, size); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Cancelled();
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("suzu_resize.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int suzu_resize_v1(string path, int chars, int limit, int animated, Cancelled cancelled, out IntPtr data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("suzu_resize.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void suzu_resize_free(IntPtr data, int size);
}
