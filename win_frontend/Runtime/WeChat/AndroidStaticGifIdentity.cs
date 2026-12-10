using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows.WeChat;

// Byte-compatible with Android Suzu's PngToGifConverter, not the Windows
// sender. Reconstruct the sent-file MD5; never compare perceptual similarity.
internal static class AndroidStaticGifIdentity
{
    internal static (int Width, int Height)? DeliveredSize(Stream input, CancellationToken token)
    {
        input.Position = 0;
        var header = new byte[10];
        int count = input.Read(header, 0, header.Length);
        input.Position = 0;
        if (count == 10 && (header.AsSpan(0, 6).SequenceEqual("GIF89a"u8) || header.AsSpan(0, 6).SequenceEqual("GIF87a"u8)))
        {
            token.ThrowIfCancellationRequested();
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
            return decoder.Frames.Count == 1 ? (header[6] | header[7] << 8, header[8] | header[9] << 8) : null;
        }
        return Size(input, token);
    }

    internal static (int Width, int Height)? Size(Stream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        input.Position = 0;
        var signature = new byte[12];
        int count = input.Read(signature, 0, signature.Length);
        input.Position = 0;
        bool png = count >= 8 && signature.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        bool jpeg = count >= 3 && signature[0] == 255 && signature[1] == 216 && signature[2] == 255;
        if (!png && !jpeg)
            return NativeWebp.Available && NativeWebp.IsWebp(input) && NativeWebp.Dimensions(input, token) is { Animated: false } size
                ? (size.Width, size.Height) : null;
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
        input.Position = 0;
        if (decoder.Frames.Count != 1 || png && ApngDecoder.HasAnimationControl(input)) return null;
        return (decoder.Frames[0].PixelWidth, decoder.Frames[0].PixelHeight);
    }

    internal static BitmapSource Read(Stream input, CancellationToken token)
    {
        input.Position = 0;
        if (NativeWebp.Available && NativeWebp.IsWebp(input)) return NativeWebp.Still(NativeWebp.Read(input, token), token);
        input.Position = 0;
        return BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
    }

    internal static byte[] Encode(BitmapSource source, CancellationToken token)
    {
        int width = source.PixelWidth, height = source.PixelHeight;
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[checked(width * height * 4)];
        converted.CopyPixels(pixels, width * 4, 0);
        int reserve = ReserveColor(pixels), count = pixels.Length / 4;
        bool transparent = false;
        var rgb = new byte[count * 3];
        for (int i = 0; i < count; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            int p = i * 4, q = i * 3;
            if (pixels[p + 3] < 128)
            {
                transparent = true;
                rgb[q] = (byte)(reserve >> 16); rgb[q + 1] = (byte)(reserve >> 8); rgb[q + 2] = (byte)reserve;
            }
            else { rgb[q] = pixels[p + 2]; rgb[q + 1] = pixels[p + 1]; rgb[q + 2] = pixels[p]; }
        }
        var quantizer = new NeuQuant(rgb, token);
        byte[] palette = quantizer.Process(), indices = new byte[count];
        int transparentIndex = transparent ? Closest(palette, reserve) : 0;
        for (int i = 0; i < count; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            int p = i * 3;
            int index = quantizer.Map(rgb[p], rgb[p + 1], rgb[p + 2]);
            if (transparent)
            {
                if (pixels[i * 4 + 3] < 128) index = transparentIndex;
                else if (index == transparentIndex)
                    index = Closest(palette, (rgb[p] << 16) | (rgb[p + 1] << 8) | rgb[p + 2], transparentIndex);
            }
            indices[i] = (byte)index;
        }
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("GIF89a"u8.ToArray());
        writer.Write((ushort)width); writer.Write((ushort)height);
        writer.Write(new byte[] { 0xf7, 0, 0 }); writer.Write(palette);
        writer.Write(new byte[] { 0x21, 0xf9, 4, transparent ? (byte)9 : (byte)0, 0, 0, (byte)transparentIndex, 0, 0x2c });
        writer.Write(0u); writer.Write((ushort)width); writer.Write((ushort)height); writer.Write((byte)0);
        // Android uses 254-byte GIF subblocks. The dictionary/clear/code-size
        // rules are the same, but the Windows sender's 255-byte blocks are not.
        StaticGifCache.WriteImageData(writer, indices, token, blockSize: 254);
        writer.Write((byte)0x3b);
        return output.ToArray();
    }

    internal static string Hash(BitmapSource source, CancellationToken token)
    {
        using var md5 = MD5.Create();
        return BitConverter.ToString(md5.ComputeHash(Encode(source, token))).Replace("-", "").ToLowerInvariant();
    }

    private static int ReserveColor(byte[] pixels)
    {
        int[] candidates = [0xff00ff, 0x00ffff, 0xffff00, 0x00ff00, 0x0000ff, 0xff0000, 0, 0xffffff];
        int best = candidates[0], bestDistance = -1, step = Math.Max(1, pixels.Length / 4 / 2000);
        foreach (int candidate in candidates)
        {
            int minimum = int.MaxValue;
            for (int i = 0; i < pixels.Length / 4; i += step)
            {
                int p = i * 4;
                if (pixels[p + 3] < 128) continue;
                int r = (candidate >> 16) - pixels[p + 2], g = ((candidate >> 8) & 255) - pixels[p + 1], b = (candidate & 255) - pixels[p];
                minimum = Math.Min(minimum, r * r + g * g + b * b);
                if (minimum == 0) break;
            }
            if (minimum > bestDistance) { bestDistance = minimum; best = candidate; }
        }
        return best;
    }

    private static int Closest(byte[] palette, int color, int excluded = -1)
    {
        int best = 0, minimum = int.MaxValue;
        for (int i = 0; i < 256; i++)
        {
            int r = (color >> 16 & 255) - palette[i * 3], g = (color >> 8 & 255) - palette[i * 3 + 1], b = (color & 255) - palette[i * 3 + 2];
            int distance = r * r + g * g + b * b;
            if (i != excluded && distance < minimum) { minimum = distance; best = i; }
        }
        return best;
    }

    // Same integer arithmetic, training order and tie-breaking as the Android
    // implementation. The input and palette are RGB despite its b/g/r names.
    private sealed class NeuQuant
    {
        private readonly byte[] picture;
        private readonly CancellationToken token;
        private readonly int[][] network = new int[256][];
        private readonly int[] netindex = new int[256], bias = new int[256], freq = new int[256], radpower = new int[32];
        internal NeuQuant(byte[] picture, CancellationToken token)
        {
            this.picture = picture; this.token = token;
            for (int i = 0; i < 256; i++) { network[i] = [i * 16, i * 16, i * 16, 0]; freq[i] = 256; }
        }

        internal byte[] Process()
        {
            Learn();
            for (int i = 0; i < 256; i++)
            { for (int c = 0; c < 3; c++) network[i][c] >>= 4; network[i][3] = i; }
            int previous = 0, start = 0;
            for (int i = 0; i < 256; i++)
            {
                int[] p = network[i]; int small = i, value = p[1];
                for (int j = i + 1; j < 256; j++)
                    if (network[j][1] < value) { small = j; value = network[j][1]; }
                int[] q = network[small];
                if (i != small) for (int c = 0; c < 4; c++) { int v = q[c]; q[c] = p[c]; p[c] = v; }
                if (value != previous)
                {
                    netindex[previous] = (start + i) >> 1;
                    for (int j = previous + 1; j < value; j++) netindex[j] = i;
                    previous = value; start = i;
                }
            }
            netindex[previous] = (start + 255) >> 1;
            for (int j = previous + 1; j < 256; j++) netindex[j] = 255;
            byte[] palette = new byte[768];
            foreach (int[] p in network) for (int c = 0; c < 3; c++) palette[p[3] * 3 + c] = (byte)p[c];
            return palette;
        }

        private void Learn()
        {
            int length = picture.Length, sample = length < 1509 ? 1 : 10, decay = 30 + (sample - 1) / 3;
            int step = length % 499 != 0 ? 1497 : length % 491 != 0 ? 1473 : length % 487 != 0 ? 1461 : 1509;
            int samples = length / (3 * sample), delta = Math.Max(samples / 100, 1), alpha = 1024, radius = 2048, rad = 32, pixel = 0;
            Powers();
            for (int n = 0; n < samples; n++)
            {
                if ((n & 1023) == 0) token.ThrowIfCancellationRequested();
                int b = picture[pixel] << 4, g = picture[pixel + 1] << 4, r = picture[pixel + 2] << 4;
                int winner = Contest(b, g, r);
                int[] p = network[winner];
                p[0] -= alpha * (p[0] - b) / 1024; p[1] -= alpha * (p[1] - g) / 1024; p[2] -= alpha * (p[2] - r) / 1024;
                int lo = Math.Max(winner - rad, -1), hi = Math.Min(winner + rad, 256), j = winner + 1, k = winner - 1, m = 1;
                while (j < hi || k > lo)
                {
                    int a = radpower[m++];
                    if (j < hi) Alter(network[j++], a, b, g, r);
                    if (k > lo) Alter(network[k--], a, b, g, r);
                }
                pixel = (pixel + step) % length;
                if ((n + 1) % delta == 0)
                {
                    alpha -= alpha / decay; radius -= radius / 30; rad = radius >> 6;
                    if (rad <= 1) rad = 0;
                    Powers();
                }
            }
            void Powers() { for (int i = 0; i < rad; i++) radpower[i] = alpha * ((rad * rad - i * i) * 256 / (rad * rad)); }
        }

        private static void Alter(int[] p, int a, int b, int g, int r)
        { p[0] -= a * (p[0] - b) / 262144; p[1] -= a * (p[1] - g) / 262144; p[2] -= a * (p[2] - r) / 262144; }

        private int Contest(int b, int g, int r)
        {
            int minimum = int.MaxValue, biasedMinimum = int.MaxValue, best = -1, biasedBest = -1;
            for (int i = 0; i < 256; i++)
            {
                int[] p = network[i];
                int distance = Math.Abs(p[0] - b) + Math.Abs(p[1] - g) + Math.Abs(p[2] - r);
                if (distance < minimum) { minimum = distance; best = i; }
                int adjusted = distance - (bias[i] >> 12);
                if (adjusted < biasedMinimum) { biasedMinimum = adjusted; biasedBest = i; }
                int beta = freq[i] >> 10; freq[i] -= beta; bias[i] += beta << 10;
            }
            freq[best] += 64; bias[best] -= 65536;
            return biasedBest;
        }

        internal int Map(int b, int g, int r)
        {
            int minimum = 1000, best = -1, i = netindex[g], j = i - 1;
            while (i < 256 || j >= 0)
            {
                if (i < 256)
                {
                    int[] p = network[i]; int distance = p[1] - g;
                    if (distance >= minimum) i = 256;
                    else { i++; Consider(p, distance); }
                }
                if (j >= 0)
                {
                    int[] p = network[j]; int distance = g - p[1];
                    if (distance >= minimum) j = -1;
                    else { j--; Consider(p, distance); }
                }
            }
            return best;
            void Consider(int[] p, int distance)
            {
                int total = Math.Abs(distance) + Math.Abs(p[0] - b);
                if (total >= minimum) return;
                total += Math.Abs(p[2] - r);
                if (total < minimum) { minimum = total; best = p[3]; }
            }
        }
    }
}
