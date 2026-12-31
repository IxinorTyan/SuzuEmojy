using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Threading;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatFormatTests
{
    private const string Animated = "R0lGODlhBgAFAIEAAMg8tAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQACQAAACwAAAAABgAFAAAIDAABCBxIsKDBgwIDAgAh+QQBDwABACwAAAAABgAFAIEoZCgAAAAAAAAAAAAIDAABCBxIsKDBgwIDAgA7";

    internal static void Check()
    {
        byte[] gif = Convert.FromBase64String(Animated);
        byte[] trailer = [0x86, 0x4a, 0x44, 0x1a, 0xd3, 0xa8, 0x37, 3, 0x3b, 0];
        byte[] tailed = [.. gif, .. trailer];
        var one = GifContainer.Split(tailed);
        Require(one.Count == 1 && one[0].SequenceEqual(tailed), "A complete GIF with opaque trailing bytes must retain its exact original bytes.");
        var two = GifContainer.Split([.. gif, .. tailed]);
        Require(two.Count == 2 && two[0].SequenceEqual(gif) && two[1].SequenceEqual(tailed),
            "Concatenated GIFs must remain separate even when the last GIF has trailing bytes.");
        Reject(gif.Take(gif.Length - 1).ToArray());
        Reject([.. gif, .. "GIF89a"u8.ToArray()]);
        Reject([.. gif, .. "GIF89"u8.ToArray()]);
        Reject([.. gif.Take(20)]);

        foreach (int padding in new[] { 0, 17, 1234 })
        {
            byte[] prefix = [.. "wxgf"u8.ToArray(), 0x11, 0, 0, 1, 0x40, 1, 0x40, 0, 0, 0, 0, 1, 0x40, 0, .. new byte[padding]];
            byte[] video = [.. prefix, 0, 0, 0, 1, 0x40, 1, 0x0c, 1, 0xff];
            Require(WxgfContainer.VideoOffset(video) == prefix.Length,
                "WXGF video offset selected a false container marker or assumed a fixed header size.");
        }
        ContainerAndOpacity();
        PaletteRecords();
        try { WxgfContainer.VideoOffset([.. "wxgf"u8.ToArray(), 0, 0, 0, 1, 0x40, 0]); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An invalid HEVC NAL header was accepted as WXGF video.");

        static void Reject(byte[] bytes)
        {
            try { GifContainer.Split(bytes); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Truncated GIF data was accepted as a complete container.");
        }
    }

    private static void ContainerAndOpacity()
    {
        // Independently encoded synthetic 4x2 checkerboard; no user media.
        byte[] alpha = Convert.FromBase64String("AAABAAAAAAQAAAACAAAAAggAAxzQgP8C");
        byte[] expected = [0, 255, 0, 255, 255, 0, 255, 0];
        Require(WxgfOpacity.Decode(alpha, 4, 2).SequenceEqual(expected), "JBIG opacity polarity or pixel order changed.");
        Require(WxgfOpacity.Decode(alpha, 3, 1).SequenceEqual(new byte[] { 0, 255, 0 }), "Odd canvas crop changed opacity.");
        byte[] video = [0, 0, 0, 1, 0x40, 1, 0x0c, 1, 0xff];
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 0x77, 0x78, 0x67, 0x66, 0x11, 0, 0, 0, 4, 0, 2, 0, 1, 0, 0, 0x81, 0x44 }, 0, 17);
        Record(20, alpha, video); Record(30, alpha, []);
        byte[] source = stream.ToArray();
        var container = new WxgfContainer(source);
        Require(container.Width == 4 && container.Height == 2 && container.Frames.Length == 2 &&
            container.Frames.Sum(frame => frame.Delay) == 50 && container.Video.SequenceEqual(video) &&
            container.Frames.All(frame => frame.Alpha.SequenceEqual(alpha)), "WXGF frame demultiplexing changed.");
        try { _ = new WxgfContainer(source.Take(source.Length - 1).ToArray()); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Truncated WXGF accepted as complete.");

        void Record(int delay, byte[] mask, byte[] color)
        {
            stream.WriteByte((byte)(delay >> 8)); stream.WriteByte((byte)delay);
            Block(mask); Block(color);
        }
        void Block(byte[] data)
        {
            stream.WriteByte((byte)(data.Length >> 24)); stream.WriteByte((byte)(data.Length >> 16));
            stream.WriteByte((byte)(data.Length >> 8)); stream.WriteByte((byte)data.Length);
            stream.Write(data, 0, data.Length);
        }
    }

    private static void PaletteRecords()
    {
        byte[] alpha = Convert.FromBase64String("AAABAAAAAAQAAAACAAAAAggAAxzQgP8C");
        byte[] video = [0, 0, 0, 1, 0x40, 1, 0x0c, 1, 0xff];
        foreach (var variant in new[] { (Mode: 0x4b, Extended: false), (Mode: 0x41, Extended: false), (Mode: 0x41, Extended: true) })
        {
            using var stream = new MemoryStream();
            byte[] header = [0x77, 0x78, 0x67, 0x66, 0x12, 0, (byte)(variant.Extended ? 2 : 0), 0, 4, 0, 2, 0, 1, 0, 0, 0x81, (byte)variant.Mode];
            stream.Write(header, 0, header.Length);
            byte[] palette = new byte[variant.Mode == 0x4b ? 384 : 768];
            stream.Write(palette, 0, palette.Length);
            for (int index = 0; index < 2; index++)
            {
                bool selector = variant.Mode == 0x41;
                byte[] color = index == 0 ? video : [];
                if (variant.Extended)
                {
                    stream.WriteByte(0);
                    BigEndian(5 + 2 + (selector ? 1 : 0) + 8 + alpha.Length + color.Length);
                }
                int delay = variant.Extended ? 8 + index : 80 + index * 10;
                stream.WriteByte((byte)(delay >> 8)); stream.WriteByte((byte)delay);
                if (selector) stream.WriteByte(0);
                BigEndian(alpha.Length); stream.Write(alpha, 0, alpha.Length);
                BigEndian(color.Length); stream.Write(color, 0, color.Length);
            }
            var container = new WxgfContainer(stream.ToArray());
            Require(container.Frames.Select(frame => frame.Delay).SequenceEqual(new[] { 80, 90 }) &&
                container.Frames.All(frame => frame.Alpha.SequenceEqual(alpha)) && container.Video.SequenceEqual(video),
                "WXGF 128/256-color palette selector or extended/nonextended v2 delay units changed.");

            void BigEndian(int value)
            {
                stream.WriteByte((byte)(value >> 24)); stream.WriteByte((byte)(value >> 16));
                stream.WriteByte((byte)(value >> 8)); stream.WriteByte((byte)value);
            }
        }
    }

    // Local-only captured media stays outside Git. Exercise the actual provider,
    // ordinary cleaning, duplicate routing and scanner/export with the same bytes.
    internal static async Task Replay(string repo, string inputs, string output)
    {
        output = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(output), "format-replay-" + Guid.NewGuid().ToString("N"))).FullName;
        string[] paths = Directory.GetFiles(inputs).Where(path => Path.GetExtension(path) is ".gif" or ".wxgf").ToArray();
        Require(paths.Length > 0, "No captured GIF/WXGF media found.");
        var account = new Account(Path.Combine(output, "wechat", "account"));
        byte[] key = Enumerable.Range(0, 16).Select(i => (byte)(i + 1)).ToArray();
        using var service = new WeChatStickerOperations((root, _, _) => new(root, key), _ => [account]);
        var commands = new LibraryCommands(repo, Path.Combine(output, "library"), service);
        try
        {
            foreach (string path in paths)
            {
                byte[] bytes = File.ReadAllBytes(path);
                string category = Path.GetFileName(path);
                var imported = await commands.Run(new WeChatDropImport(Category: category, Files: [new(Path.GetFileName(path), Bytes: bytes)]), true);
                Require(imported.Result is { Error: null, Failed: 0 } && imported.Result.Count + imported.Result.Skipped == 1,
                    Path.GetFileName(path) + ": " + imported.Result.Error + string.Join(";", imported.Result.Warnings ?? []));
                var duplicate = await commands.Run(new WeChatDropImport(Category: "重复回归", Files: [new(Path.GetFileName(path), Bytes: bytes)]), true);
                Require(duplicate.Result is { Error: null, Count: 0, Skipped: 1, Failed: 0 }, "Captured media failed repeat-import deduplication.");
                Require(bytes.SequenceEqual(File.ReadAllBytes(path)), "Replay modified source media.");
                using var md5 = MD5.Create();
                string id = BitConverter.ToString(md5.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                string cache = Path.Combine(account.Path, "business", "emoticon", "Persist", id.Substring(0, 2), id);
                Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                using var aes = Aes.Create(); aes.Key = key; aes.IV = key;
                using var encryptor = aes.CreateEncryptor();
                File.WriteAllBytes(cache, encryptor.TransformFinalBlock(bytes, 0, bytes.Length));
                var image = imported.Snapshot!.Images.Single(item => item.Categories.Contains(category));
                if (Path.GetExtension(path) == ".gif")
                    Require(imported.Snapshot.Images.Any(item => File.ReadAllBytes(item.Path).SequenceEqual(bytes)),
                        "A captured animated GIF lost trailing data or changed its original identity.");
                using var input = File.OpenRead(image.Path);
                var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                Console.WriteLine($"Captured {Path.GetFileName(path)}: {decoder.Frames[0].PixelWidth}x{decoder.Frames[0].PixelHeight}, {decoder.Frames.Count} frames, import and duplicate passed.");
                if (Path.GetExtension(path) == ".wxgf")
                {
                    string raw = Path.Combine(Directory.CreateDirectory(Path.Combine(output, "decoded")).FullName, category);
                    File.WriteAllBytes(raw, bytes);
                    string converted = WeChatStickerOperations.ConvertWxgf(raw, StickerVideoConverter.Find(repo), CancellationToken.None);
                    CheckOpacity(bytes, converted, Path.Combine(output, category + ".png"));
                    if (new WxgfContainer(bytes).Frames.Length == 1)
                    {
                        string explicitGif = WeChatStickerOperations.ConvertWxgf(raw, StickerVideoConverter.Find(repo), CancellationToken.None, forceGif: true);
                        Require(File.ReadAllBytes(explicitGif).AsSpan().StartsWith("GIF89a"u8), "Explicit GIF export wrote PNG bytes.");
                        CheckOpacity(bytes, explicitGif, Path.Combine(output, category + "-gif.png"));
                    }
                    var prepared = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
                    byte[] rgba = new byte[prepared.PixelWidth * prepared.PixelHeight * 4];
                    prepared.CopyPixels(rgba, prepared.PixelWidth * 4, 0);
                    if (new WxgfContainer(bytes).Frames[0].Alpha.Length > 0)
                        Require(Enumerable.Range(0, rgba.Length / 4).Any(i => rgba[i * 4 + 3] > 0), "Imported image became empty.");
                }
            }
            var scan = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Scan, Account: account.Name), false);
            Require(scan.Result is { Error: null, Failed: 0 } && scan.Result.Count == paths.Length,
                "Captured-media scan failed: " + string.Join(";", scan.Result.Warnings ?? []) + scan.Result.Error);
            var items = ((StickerListResult)scan.Result).Items;
            foreach (var item in items)
            {
                var detail = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Detail, Items: [item]), false);
                Require(detail.Result is StickerPreviewResult { Error: null, Previews.Length: 1 }, "Captured-media detail failed.");
            }
            string exported = Path.Combine(output, "exported");
            var export = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Export, Items: items, Destination: exported), false);
            Require(export.Result is { Error: null, Failed: 0 } && export.Result.Count == paths.Length,
                "Captured-media export failed: " + string.Join(";", export.Result.Warnings ?? []) + export.Result.Error);
            Console.WriteLine($"Captured format replay passed: {paths.Length} sources; import, duplicate, encrypted scan, detail and export.");
            Console.WriteLine(output);
        }
        finally { await commands.ReleaseWeChat(); }
    }

    private static void CheckOpacity(byte[] bytes, string saved, string preview)
    {
        var container = new WxgfContainer(bytes);
        using var input = File.OpenRead(saved);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        int expectedTime = (int)Math.Round(container.Frames.Sum(frame => frame.Delay) / 10.0, MidpointRounding.AwayFromZero) * 10;
        int actualTime = 0, sourceFrame = 0, frameStart = 0;
        long transparent = 0, opaque = 0;
        for (int index = 0; index < decoder.Frames.Count; index++)
        {
            var frame = decoder.Frames[index];
            var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int width = frame.PixelWidth, height = frame.PixelHeight;
            var pixels = new byte[width * height * 4]; bgra.CopyPixels(pixels, width * 4, 0);
            // GIF may merge consecutive identical frames; compare each timeline
            // interval against every covered original opacity record.
            int delay = decoder.Frames.Count == 1 ? expectedTime :
                (ushort)((BitmapMetadata)frame.Metadata).GetQuery("/grctlext/Delay") * 10;
            actualTime += delay;
            do
            {
                byte[] alpha = WxgfOpacity.Decode(container.Frames[sourceFrame].Alpha, width, height);
                for (int p = 0; p < alpha.Length; p++)
                {
                    Require(pixels[p * 4 + 3] == alpha[p], $"WXGF opacity changed at source frame {sourceFrame}, pixel {p}.");
                    if (alpha[p] == 0) transparent++; else opaque++;
                }
                frameStart += container.Frames[sourceFrame++].Delay;
            } while (sourceFrame < container.Frames.Length &&
                (int)Math.Round(frameStart / 10.0, MidpointRounding.AwayFromZero) * 10 < actualTime);
            if (index == 0) File.WriteAllBytes(preview, StickerPreviewMedia.EncodePng(bgra));
        }
        Require(sourceFrame == container.Frames.Length && actualTime == expectedTime, "WXGF frame timeline changed.");
        Console.WriteLine($"  Opacity exact: {transparent} transparent / {opaque} opaque pixels; {actualTime} ms.");
    }

    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }
}
