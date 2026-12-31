using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SuzuEmojy.Windows;

internal static class NativeSimilarityTests
{
    internal static async Task CheckFixtureGif(string fixture, string output)
    {
        var original = Path.Combine(fixture, "images", "0000.gif");
        var root = Path.Combine(output, $"动图感知哈希-{Guid.NewGuid():N}");
        var images = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
        var file = Path.Combine(images, "sample.gif");
        File.Copy(original, file);
        var result = (await new LibraryCommands(root, root).Run(new SimilarityScan(), false)).Result;
        Require(result is { Error: null, Failed: 0 }, "Native animated similarity did not read the GIF.");
        using var db = WindowsSqlite.OpenIfPresent(Path.Combine(root, "cache", "similarity-v1.db"))!;
        using var payload = JsonDocument.Parse(db.Read("SELECT payload FROM similarity_v1 WHERE path = ?", 1,
            CancellationToken.None, file).Single()[0]!);
        var hashes = payload.RootElement.GetProperty("hashes").EnumerateArray().Select(hash => hash.GetInt64()).ToArray();
        // Reference: Pillow similarity-v1, a transparent two-frame GIF with disposal to background.
        long[] expected = [7621390282008926782, 7621390282008926782, 7621390282008926782, 7621390282008926782,
            7633071630899583502, 7633071630899583502, 7633071630899583502, 7633071630899583502];
        Require(payload.RootElement.GetProperty("duration").GetInt32() == 360 && hashes.SequenceEqual(expected),
            $"Native GIF timing or v1 samples differ from the historical reader: {string.Join(", ", hashes)}.");
    }

    internal static async Task Run(string output, string? legacy = null)
    {
        (int Width, int Height, long Hash)[] fixtures =
        [
            (3, 1, 35), (32, 32, 5221780853609094260), (13, 51, 896785238144728522),
            (314, 127, 3351359297684143782), (1, 77, 141287244169216), (41, 7, 3252815706903767063),
            (128, 128, 149610623284203258), (33, 31, 7560369637616049542), (1024, 255, 35957420381405226),
            (45, 32, 8976805180221357046)
        ];
        var root = Path.Combine(output, $"感知哈希-{Guid.NewGuid():N}");
        var images = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
        var token = CancellationToken.None;
        for (int test = 0; test < fixtures.Length; test++)
        {
            var (width, height, expected) = fixtures[test];
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int offset = (y * width + x) * 4;
                    pixels[offset] = (byte)(x * y * 11 + test * 17);
                    pixels[offset + 1] = (byte)(x * 3 + y * 33 + test * 5);
                    pixels[offset + 2] = (byte)(x * 37 + y * 13 + test * 61);
                    pixels[offset + 3] = (byte)(x * 67 + y * 23 + test * 11);
                }
            var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            long key = SimilarityV1Hash.Compute(source, token);
            Require(key == expected, $"Native similarity hash differs from legacy for {width}x{height}: {key} != {expected}.");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var file = File.Create(Path.Combine(images, $"{test}.png"));
            encoder.Save(file);
        }
        File.Copy(Path.Combine(images, "0.png"), Path.Combine(images, "0-copy.png"));
        var commands = new LibraryCommands(Path.Combine(root, "missing"), root);
        var groups = ((SimilarityResult)(await commands.Run(new SimilarityScan(Threshold: 0), reload: false)).Result).Groups;
        Require(groups.Length == 1 && groups[0].Length == 2 &&
            groups[0].SequenceEqual(groups[0].OrderBy(image => image.Path, StringComparer.Ordinal)), "Native grouping did not keep anchor ordering.");
        LibrarySimilarity.Feature Item(string name, long hash) => new(name, 1, 2, 1, 1, [hash], 0);
        Require(LibrarySimilarity.Group([Item("A", 0), Item("B", 1), Item("C", 3)], 1, token)
            .Single().Select(item => item.Path).SequenceEqual(new[] { "A", "B" }), "Similarity is not a transitive group.");
        CheckAnimatedThresholds();
        await CheckWarmIndexAndScope(output);
        if (legacy is not null)
        {
            // Existing Python still consumes the same cache data; independent
            // golden keys above also cover varying source size and alpha.
            string result = await PythonBridge.Request(legacy, "services.gallery_commands",
                """{"action":"similarity","threshold":0}""", root, token, null);
            using var json = JsonDocument.Parse(result);
            Require(json.RootElement.GetProperty("similarity_groups").GetArrayLength() == 1 &&
                json.RootElement.GetProperty("failed").GetInt32() == 0, "Legacy similarity was unable to consume native cache records.");
        }
    }

    private static void CheckAnimatedThresholds()
    {
        static LibrarySimilarity.Feature Gif(string name, long[] hashes) => new(name, 1, 2, 1, 1, hashes, 800);
        var anchor = Gif("A", new long[8]);
        long mask = 0;
        for (int threshold = 0; threshold <= 16; threshold++)
        {
            // Spread differences across bytes, including the highest bit of a v1 feature.
            long over = mask | (1L << (62 - 3 * threshold));
            for (int sample = 0; sample < 8; sample++)
            {
                var oneMiss = Enumerable.Repeat(mask, 8).ToArray();
                oneMiss[sample] = over;
                var twoMisses = oneMiss.ToArray();
                twoMisses[(sample + 1) % 8] = over;
                var groups = LibrarySimilarity.Group([Gif("C", twoMisses), anchor, Gif("B", oneMiss)], threshold, CancellationToken.None);
                Require(groups is [[{ Path: "A" }, { Path: "B" }]],
                    $"Expected exactly seven matching samples at threshold {threshold}, miss at {sample}.");
            }
            mask = over;
        }
    }

    private static async Task CheckWarmIndexAndScope(string output)
    {
        var fixture = Path.Combine(output, $"similarity-scope-{Guid.NewGuid():N}");
        NativeGalleryFixture.Create(fixture, 261, dark: false);
        var data = Path.Combine(fixture, "data");
        var warm = LibrarySimilarity.WarmIndex(data, CancellationToken.None);
        var token = CancellationToken.None;
        using (var db = WindowsSqlite.OpenForWrite(Path.Combine(data, "cache", "similarity-v1.db")))
        {
            Require(warm is { Failed: 0, Groups: [] } &&
                db.Read("SELECT COUNT(*) FROM similarity_v1", 1, token).Single()[0] == "261",
                "Index-only maintenance must persist the final partial batch without grouping duplicates.");
            db.Execute("CREATE TRIGGER reject_rewrite BEFORE INSERT ON similarity_v1 " +
                "BEGIN SELECT RAISE(ABORT, 'Unexpected cache miss'); END", token);
        }
        var all = LibrarySimilarity.Run(data, new SimilarityScan(Filter: SimilarityKind.Animated, Threshold: 0), token, null);
        Require(all is { Failed: 0, Groups: [{ Length: 53 }] },
            "A warm scan must reuse cached features across batches and group matching GIFs together.");

        var commands = new LibraryCommands(fixture, data);
        var animated = await commands.Run(new SimilarityScan("收藏", SimilarityKind.Animated, 0), false);
        Require(animated.Result is SimilarityResult { Groups: [var matches] } &&
            matches.Select(item => Path.GetFileName(item.Path)).SequenceEqual(Enumerable.Range(0, 18).Select(i => $"{15 * i:D4}.gif")),
            "A warm scan must apply both the selected category and animated-only filter.");
        var still = await commands.Run(new SimilarityScan("动图", SimilarityKind.Static), false);
        Require(still.Result is SimilarityResult { Groups: [] }, "A static-only scan must exclude animated matches.");

        using (var db = WindowsSqlite.OpenForWrite(Path.Combine(data, "categories.db")))
        {
            db.Execute("CREATE TABLE categories(id INTEGER, name TEXT, icon_path TEXT, sort_order INTEGER)", token);
            db.Execute("CREATE TABLE category_images(category_name TEXT, image_path TEXT)", token);
            db.Execute("INSERT INTO categories VALUES(1, '收藏', NULL, 0)", token);
            db.Execute("INSERT INTO category_images VALUES('收藏', 'old/0255.GIF'), ('收藏', '0005.gif'), ('收藏', '0005.GIF')", token);
        }
        var scoped = LibrarySimilarity.Run(data, new SimilarityScan("收藏"), token, null);
        Require(scoped.Groups.Single().Select(item => Path.GetFileName(item.Path)).SequenceEqual(["0005.gif", "0255.gif"]),
            "SQLite membership must override JSON, resolve old paths and deduplicate names in scan order.");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
