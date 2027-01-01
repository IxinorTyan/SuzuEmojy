using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Desktop;

internal static class SendRoundtripTests
{
    internal static async Task Run(string output)
    {
        string root = Directory.CreateDirectory(Path.Combine(output, "send-roundtrip-" + Guid.NewGuid().ToString("N"))).FullName;
        foreach (string mode in new[] { "opaque-two-colors", "opaque-gradient", "partial-alpha", "hidden-transparent-rgb", "oversized" })
        {
            string data = Path.Combine(root, mode);
            string images = Directory.CreateDirectory(Path.Combine(data, "images")).FullName;
            string original = Path.Combine(images, "old-library.png");
            Save(original, mode);
            byte[] originalBytes = File.ReadAllBytes(original);
            string identity = ResourceIdentityV1.TryRead(original, CancellationToken.None)!;
            var commands = new LibraryCommands(root, data);
            await commands.Run(new IdentityWarmup(), false);
            string?[] receipt;
            using (var db = WindowsSqlite.OpenIfPresent(Path.Combine(data, "features.db"))!)
                receipt = db.Read("SELECT md5, sync_key, file_size, mtime_ns FROM image_features WHERE image_path = ?", 4,
                    CancellationToken.None, Path.GetFileName(original)).Single();
            var sent = await new StickerSendMedia(Path.Combine(data, "cache", "gif_output"), true).Prepare(original, CancellationToken.None);
            Require(Path.GetExtension(sent.Path) == ".gif", "The actual sender did not convert the static image.");
            // Simulate a previously sent file with a different name and GIF comment.
            string downloaded = Path.Combine(root, mode + "-download.gif");
            byte[] gif = File.ReadAllBytes(sent.Path);
            File.WriteAllBytes(downloaded, gif.Take(gif.Length - 1).Concat(new byte[] { 0x21, 0xfe, 3, 65, 66, 67, 0, 0x3b }).ToArray());
            // A new command instance must recognize sends made before the current session.
            commands = new(root, data);
            var returned = await commands.Run(new WeChatDropImport(Category: "回收", Files: [new("download.gif", Bytes: File.ReadAllBytes(downloaded))]), true);
            Require(returned.Result is { Count: 0, Skipped: 1, Failed: 0 } && returned.Snapshot!.Images.Single().Path == original &&
                returned.Snapshot.Images[0].Categories.Contains("回收"), "Send/reimport did not reuse the old original: " + mode);
            // The same round trip as a re-encoded PNG must also match.
            using (var input = File.OpenRead(downloaded))
            {
                var frame = new GifBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand).Frames.Single();
                var decoded = SingleFrameGif.Decode(input, frame, CancellationToken.None)!;
                var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(decoded));
                using var target = File.Create(Path.Combine(root, mode + "-return.png")); png.Save(target);
            }
            var pngReturn = await commands.Run(new ImageImport([Path.Combine(root, mode + "-return.png")]), true);
            Require(pngReturn.Result is { Count: 0, Skipped: 1, Failed: 0 }, "Re-encoded PNG did not match: " + mode);
            Require(File.ReadAllBytes(original).SequenceEqual(originalBytes) && ResourceIdentityV1.TryRead(original, CancellationToken.None) == identity,
                "The fix rewrote an old image or v1 identity.");
            using (var db = WindowsSqlite.OpenIfPresent(Path.Combine(data, "features.db"))!)
                Require(db.Read("SELECT md5, sync_key, file_size, mtime_ns FROM image_features WHERE image_path = ?", 4,
                    CancellationToken.None, Path.GetFileName(original)).Single().SequenceEqual(receipt), "An old index receipt changed.");
            // A one-pixel difference must survive; no perceptual match is permitted.
            string changed = Path.Combine(root, mode + "-different.png");
            using (var input = File.OpenRead(Path.Combine(root, mode + "-return.png")))
            {
                var image = ImportImageSize.Fit(input, ResourceIdentityV1.DecodePng(input, CancellationToken.None)!, CancellationToken.None)!;
                var pixels = new byte[image.PixelWidth * image.PixelHeight * 4]; image.CopyPixels(pixels, image.PixelWidth * 4, 0);
                pixels[0] ^= 1;
                Write(changed, image.PixelWidth, image.PixelHeight, pixels);
            }
            var distinct = await commands.Run(new ImageImport([changed]), true);
            Require(distinct.Result is { Count: 1, Skipped: 0, Failed: 0 }, "A distinct image was swallowed: " + mode);
            // Replacing the source invalidates the old send-cache association.
            Save(original, "replacement");
            var stale = await commands.Run(new ImageImport([downloaded]), true);
            Require(stale.Result is { Count: 1, Skipped: 0, Failed: 0 }, "A stale source revision was accepted: " + mode);
        }
        CheckPixelBatch(root);
        await Ambiguous(root);
        NativeIdentityTests.Run(root);
        Console.WriteLine("Send roundtrip passed: legacy originals/indexes unchanged; gradient, alpha, hidden RGB, oversized images, GIF metadata and PNG returns; distinct pixels, stale sources and ambiguous conversions retained.");
    }

    private static void CheckPixelBatch(string root)
    {
        var token = CancellationToken.None;
        string data = Path.Combine(root, "pixel-batch");
        string images = Directory.CreateDirectory(Path.Combine(data, "images")).FullName;
        string cache = Path.Combine(data, "cache", "gif_output");
        string a = Path.Combine(images, "a.png"), b = Path.Combine(images, "b.png");
        Write(a, 1, 1, [0, 0, 255, 140]); Write(b, 1, 1, [255, 0, 0, 140]);
        string first = StaticGifCache.TryPrepare(a, cache, token)!;
        string second = StaticGifCache.TryPrepare(b, cache, token)!;
        string third = Path.Combine(images, "c.png");
        Write(third, 1, 1, [0, 0, 255, 200]);
        LibraryImportIndex.Warm(data, token);
        var index = LibraryImportIndex.Read(data, token);
        var originals = index.Files.Select(pair => (Path.Combine(images, pair.Key), pair.Value.Revision)).ToArray();
        string red = Path.Combine(root, "red.png"), blue = Path.Combine(root, "blue.png");
        Write(red, 1, 1, [0, 0, 255, 255]); Write(blue, 1, 1, [255, 0, 0, 255]);

        using var matcher = new SentImageMatch(data);
        string? Lookup(string path)
        {
            using var input = File.OpenRead(path);
            return matcher.Find(ResourceIdentityV1.TryRead(input, token)!, input, originals, token);
        }

        using (var locked = RuntimePrimitives.DirectoryEntries(cache, token).All(entry => entry.Revision is not null)
            ? File.Open(second, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            Require(Lookup(red) == a, "An unrelated send cache blocked pixel matching.");
        Require(Lookup(blue) == b && matcher.FallbackDecodes == 0, "An indexed send was missed or rebuilt.");

        // The sender publishes the GIF before it can acquire the import transaction's write lock.
        string pending = StaticGifCache.CachePath(third, index.Files["c.png"].Revision, cache);
        File.Copy(first, pending);
        Require(Lookup(red) is null, "A newly published send without a database row was ignored.");
        File.Delete(pending);

        var modified = File.GetLastWriteTimeUtc(second);
        File.Move(second, second + ".old");
        File.Copy(first, second);
        File.SetLastWriteTimeUtc(second, modified);
        Require(Lookup(red) is null && Lookup(blue) is null,
            "A replaced cache left a stale or ambiguous pixel match in the batch.");
        File.Delete(first);
        Require(Lookup(red) == b, "The remaining unindexed send did not identify its original.");
    }

    private static async Task Ambiguous(string root)
    {
        string data = Path.Combine(root, "ambiguous");
        string images = Directory.CreateDirectory(Path.Combine(data, "images")).FullName;
        string a = Path.Combine(images, "a.png"), b = Path.Combine(images, "b.png");
        Write(a, 1, 1, [0, 0, 255, 140]); Write(b, 1, 1, [0, 0, 255, 200]);
        var sender = new StickerSendMedia(Path.Combine(data, "cache", "gif_output"), true);
        var sent = await sender.Prepare(a, CancellationToken.None); await sender.Prepare(b, CancellationToken.None);
        var result = await new LibraryCommands(root, data).Run(new ImageImport([sent.Path]), true);
        Require(result.Result is { Count: 1, Skipped: 0 }, "Ambiguous sent pixels chose an arbitrary original.");
    }

    private static void Save(string path, string mode)
    {
        int width = mode == "oversized" ? 900 : 64, height = 64;
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
        {
            int i = (y * width + x) * 4;
            pixels[i] = (byte)(x * 4); pixels[i + 1] = (byte)(y * 4); pixels[i + 2] = (byte)((x + y) * 2); pixels[i + 3] = 255;
            if (mode == "opaque-two-colors") { pixels[i] = pixels[i + 1] = 0; pixels[i + 2] = (byte)(255 * (x % 2)); }
            if (mode == "partial-alpha") { pixels[i] = pixels[i + 1] = 0; pixels[i + 2] = 255; pixels[i + 3] = (byte)(x * 4); }
            if (mode == "hidden-transparent-rgb") { pixels[i] = 19; pixels[i + 1] = 71; pixels[i + 2] = 123; pixels[i + 3] = (byte)(255 * (x % 2)); }
            if (mode == "replacement") { pixels[i] = 231; pixels[i + 1] = 53; pixels[i + 2] = 31; }
        }
        Write(path, width, height, pixels);
    }

    private static void Write(string path, int width, int height, byte[] pixels)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output);
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
