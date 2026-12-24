using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

internal static class ImportImageSize
{
    internal const int MaxSide = 720;
    internal const string Setting = "import_max_side";

    // Zero or absent keeps the original policy: cap stills only, pass animations through.
    internal static int? Configured(Dictionary<string, JsonElement> settings) =>
        settings.TryGetValue(Setting, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int side) && side > 0 ? Math.Min(side, MaxSide) : null;

    internal static (int Width, int Height) Target(int width, int height, int limit)
    {
        if (limit is < 1 or > MaxSide) throw new ArgumentOutOfRangeException(nameof(limit));
        int longest = Math.Max(width, height);
        if (longest <= limit) return (width, height);
        double scale = (double)limit / longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    internal static BitmapSource Fit(BitmapSource source, int limit = MaxSide)
    {
        int width = source.PixelWidth, height = source.PixelHeight;
        var (w, h) = Target(width, height, limit);
        if (w == width && h == height) return source;
        // Scale premultiplied pixels so invisible RGB does not bleed at the edges.
        var premultiplied = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        var scaled = new TransformedBitmap(premultiplied, new ScaleTransform((double)w / width, (double)h / height));
        return new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
    }
}
