using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.WeChat;

internal static class ImportPerformanceTests
{
    internal static void ProfileCopy(string data, string output)
    {
        output = Path.GetFullPath(output);
        string copy = Path.Combine(output, "library-copy-" + Guid.NewGuid().ToString("N"));
        string images = Directory.CreateDirectory(Path.Combine(copy, "images")).FullName;
        string cache = Directory.CreateDirectory(Path.Combine(copy, "cache", "gif_output")).FullName;
        foreach (var file in LibrarySnapshotReader.ImageFiles(data, CancellationToken.None))
        {
            string target = Path.Combine(images, file.Name);
            File.Copy(file.Path, target);
            using var original = File.OpenRead(file.Path);
            string sent = StaticGifCache.CachePath(file.Path, RuntimePrimitives.Revision(original.SafeFileHandle), Path.Combine(data, "cache", "gif_output"));
            if (!File.Exists(sent)) continue;
            using var copied = File.OpenRead(target);
            File.Copy(sent, StaticGifCache.CachePath(target, RuntimePrimitives.Revision(copied.SafeFileHandle), cache));
        }
        var timer = Stopwatch.StartNew();
        int indexed = LibraryImportIndex.Warm(copy, CancellationToken.None);
        Console.WriteLine($"Import profile: one-time isolated SQLite indexing = {timer.ElapsedMilliseconds} ms, files = {indexed}");
        Require(LibraryImportIndex.Warm(copy, CancellationToken.None) == 0, "Unchanged copied files were reindexed.");
        Console.WriteLine("Isolated indexed library: " + copy);
        ProfileReadOnly(copy, Path.Combine(output, "sqlite-first-process"));
    }

    // Existing libraries are read-only. Staged files and reports belong to the output folder.
    internal static void ProfileReadOnly(string data, string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var timings = new List<object>();
        var token = CancellationToken.None;
        var files = LibrarySnapshotReader.ImageFiles(data, token);
        var candidates = files.Select(file =>
        {
            using var stream = File.OpenRead(file.Path);
            return (file.Path, Revision: RuntimePrimitives.Revision(stream.SafeFileHandle));
        }).ToArray();
        var originals = new WeChatOriginalMatch();
        string identity = Guid.NewGuid().ToString("N");
        Measure("wechat-original-cold", () => originals.TryStage(data, identity, Path.Combine(output, "staged-cold"), token));
        Measure("wechat-original-warm", () => originals.TryStage(data, identity, Path.Combine(output, "staged-warm"), token));
        Console.WriteLine($"Import profile: original bytes hashed = {originals.HashedBytes}");

        byte[] gif = Convert.FromBase64String("R0lGODlhBgAFAIEAAMg8tAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQACQAAACwAAAAABgAFAAAIDAABCBxIsKDBgwIDAgAh+QQBDwABACwAAAAABgAFAIEoZCgAAAAAAAAAAAAIDAABCBxIsKDBgwIDAgA7");
        byte[] label = System.Text.Encoding.ASCII.GetBytes(identity);
        gif = gif.Take(gif.Length - 1).Concat(new byte[] { 0x21, 0xfe, (byte)label.Length }).Concat(label).Concat(new byte[] { 0, 0x3b }).ToArray();
        using var incomingGif = new MemoryStream(gif);
        using var db = WindowsSqlite.OpenIfPresent(Path.Combine(data, "features.db"));
        GifContentMatch? gifMatcher = null;
        var gifCandidates = candidates.Where(file => Path.GetExtension(file.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase)).ToArray();
        Measure("gif-content-cold", () =>
        {
            gifMatcher = new GifContentMatch(db, gifCandidates, token);
            return gifMatcher.Find(incomingGif, token);
        });
        Measure("gif-content-warm", () => gifMatcher!.Find(incomingGif, token));
        Console.WriteLine($"Import profile: stored GIF parses = {gifMatcher!.ParsedCandidates}");

        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 13, 53, 117, 255 }, 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var incomingPng = new MemoryStream(); encoder.Save(incomingPng);
        var pngCandidates = candidates.Where(file => !Path.GetExtension(file.Path).Equals(".gif", StringComparison.OrdinalIgnoreCase)).ToArray();
        using var sentMatcher = new SentImageMatch(data);
        string key = ResourceIdentityV1.HashPixels(bitmap, token);
        Measure("sent-pixels-cold", () => sentMatcher.Find(key, incomingPng, pngCandidates, token));
        Measure("sent-pixels-warm", () => sentMatcher.Find(key, incomingPng, pngCandidates, token));
        Console.WriteLine($"Import profile: legacy send-cache decodes = {sentMatcher.FallbackDecodes}");
        Measure("library-snapshot", () => LibrarySnapshotReader.Read(data, token));
        File.WriteAllText(Path.Combine(output, "import-profile.json"), JsonSerializer.Serialize(new
        {
            Images = files.Count, GifImages = gifCandidates.Length,
            Bytes = files.Sum(file => new FileInfo(file.Path).Length),
            originals.HashedBytes, gifMatcher!.ParsedCandidates, sentMatcher.FallbackDecodes, Timings = timings
        }, new JsonSerializerOptions { WriteIndented = true }));

        void Measure<T>(string stage, Func<T> run)
        {
            var timer = Stopwatch.StartNew();
            run();
            double elapsed = timer.Elapsed.TotalMilliseconds;
            timings.Add(new { Stage = stage, Milliseconds = elapsed });
            Console.WriteLine($"Import profile: {stage} = {elapsed:F1} ms");
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
