using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SuzuEmojy.Windows;

internal static class ImportIndexTests
{
    internal static async Task Run(string output)
    {
        string root = Path.Combine(output, "import-index-" + Guid.NewGuid().ToString("N"));
        NativeGalleryFixture.Create(root, 240, false);
        string data = Path.Combine(root, "data");
        var token = CancellationToken.None;
        var timer = Stopwatch.StartNew();
        Require(LibraryImportIndex.Warm(data, token) == 240, "Old-library indexing missed files.");
        Console.WriteLine($"Import DB: one-time fixture indexing = {timer.ElapsedMilliseconds} ms.");
        Require(LibraryImportIndex.Warm(data, token) == 0, "Restart maintenance rebuilt unchanged file identities.");
        var entries = RuntimePrimitives.DirectoryEntries(Path.Combine(data, "images"), token).ToDictionary(entry => entry.Name);
        var indexed = LibraryImportIndex.Read(data, token).Files;
        Require(entries.Count == indexed.Count && indexed.All(pair => entries.TryGetValue(pair.Key, out var file) &&
            (file.Revision is null || file.Revision == pair.Value.Revision)),
            "Directory enumeration lost entries or produced versions different from open handles.");
        string png = Directory.GetFiles(Path.Combine(data, "images"), "*.png").First();
        if (entries.Values.All(file => file.Revision is not null))
        {
            // Neither startup nor an indexed miss needs to open unrelated originals on NTFS.
            var temp = Directory.CreateDirectory(Path.Combine(root, "startup-temp")).FullName;
            using var lockedPng = File.Open(png, FileMode.Open, FileAccess.Read, FileShare.None);
            using var lockedGif = File.Open(Directory.GetFiles(Path.Combine(data, "images"), "*.gif").First(),
                FileMode.Open, FileAccess.Read, FileShare.None);
            Require(LibraryImportIndex.Warm(data, token, temp) == 0, "Startup reopened an unchanged original.");
            var lookup = new SuzuEmojy.Windows.WeChat.WeChatOriginalMatch();
            string target = Path.Combine(root, "no-match");
            string miss = new string('0', 32);
            Require(!lookup.TryStage(data, miss, target, token) && !lookup.TryStageAndroid(data, miss, target, (128, 128), token) &&
                lookup.HashedBytes == 0 && lookup.AndroidEncodes == 0 && !File.Exists(target),
                "An indexed miss reopened unrelated originals or produced a false match.");
        }
        // Resume with only a partial final batch missing, including a case-only rename.
        using (var db = WindowsSqlite.OpenForWrite(Path.Combine(data, "features.db")))
            db.Execute($"DELETE FROM {LibraryImportIndex.AndroidTable} WHERE image_path = ?", token, Path.GetFileName(png));
        var renamed = Path.ChangeExtension(png, ".PNG");
        File.Move(png, renamed);
        Require(LibraryImportIndex.Warm(data, token) == 1 && LibraryImportIndex.Warm(data, token) == 0,
            "An interrupted conversion was not resumed exactly once.");
        File.Move(renamed, png);
        string cache = Path.Combine(data, "cache", "gif_output");
        string sent = StaticGifCache.TryPrepare(png, cache, token)!;
        Require(File.Exists(sent) && LibraryImportIndex.Read(data, token).Sends.Count == 1,
            "A send did not persist its exact-file and pixel relationships.");
        Require(LibraryImportIndex.Warm(data, token) == 0, "Sending left the durable index incomplete.");
        using (var db = WindowsSqlite.OpenForWrite(Path.Combine(data, "features.db")))
            db.Execute($"DELETE FROM {LibraryImportIndex.SendsTable}", token);
        Require(LibraryImportIndex.Warm(data, token) == 1 &&
            LibraryImportIndex.Read(data, token).Sends[Path.GetFileName(png)].GifPath == sent,
            "A pre-existing send cache was not reindexed.");
        CheckCacheMaintenance(data, png, sent, token);
        for (int trial = 0; trial < 3; trial++)
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "SuzuEmojy.Windows.Tests.exe"),
                "--import-index-cold-worker " + WindowsCommandLine.QuoteArgument(data))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            if (!process.WaitForExit(30000))
            {
                process.Kill();
                throw new TimeoutException("Cold-process lookup did not finish.");
            }
            Require(process.ExitCode == 0, "Fresh-process import lookup rebuilt or lost its durable index: " + process.StandardError.ReadToEnd());
            Console.Write(process.StandardOutput.ReadToEnd());
        }

        string replaced = Path.Combine(root, "same-metadata-copy.png");
        File.Move(png, replaced);
        File.Copy(replaced, png);
        Require(LibraryImportIndex.Warm(data, token) == 1,
            "Replacing a file while preserving size/time reused its old file-identity receipt.");

        string gif = Directory.GetFiles(Path.Combine(data, "images"), "*.gif").First();
        byte[] before = File.ReadAllBytes(gif);
        byte[] changed = [.. before, 7];
        File.WriteAllBytes(gif, changed);
        Require(LibraryImportIndex.Warm(data, token) == 1, "One changed file rebuilt unrelated entries.");
        var matcher = new SuzuEmojy.Windows.WeChat.WeChatOriginalMatch();
        string staged = Path.Combine(root, "changed-stage");
        Require(matcher.TryStage(data, WeChatOriginalMatchTests.Md5(changed), staged, token) && matcher.HashedBytes == changed.Length,
            "Changed-file indexing failed to verify just the selected file.");
        Require(LibraryImportIndex.Read(data, token).Files[Path.GetFileName(gif)].Md5 == WeChatOriginalMatchTests.Md5(changed),
            "The old file identity remained indexed after replacement.");

        var commands = new LibraryCommands(root, data);
        var deleted = await commands.Run(new ImageDeletion.Selected([gif]), false);
        Require(deleted.Result.Error is null && !LibraryImportIndex.Read(data, token).Files.ContainsKey(Path.GetFileName(gif)),
            "Deletion left a live derived identity behind.");

        var scheduler = new LibraryCommandScheduler();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var background = scheduler.Run(LibraryCommandScheduler.Lane(new ImportIndexWarmup(Startup: true)), async () =>
        { entered.SetResult(true); await release.Task; return 1; }, token);
        await entered.Task;
        try
        {
            var importing = scheduler.Run(CommandLane.Library, () => 2, token);
            Require(await Task.WhenAny(importing, Task.Delay(3000)) == importing && await importing == 2,
                "Import queued behind background identity construction.");
        }
        finally { release.SetResult(true); await background; }
        Console.WriteLine("Import SQLite index passed: cold processes, incremental updates/sends, exact candidates, deletion, and independent background lane.");
    }

    private static void CheckCacheMaintenance(string data, string png, string sent, CancellationToken token)
    {
        var cache = Path.Combine(data, "cache");
        var old = DateTime.UtcNow.AddDays(-10);
        string Copy(string name)
        {
            var path = Path.Combine(cache, "gif_output", name);
            File.Copy(sent, path);
            File.SetLastWriteTimeUtc(path, old);
            return path;
        }
        var orphan = Copy(new string('a', 64) + ".gif");
        var pending = Copy($".gif-{Guid.NewGuid():N}.tmp");
        var unknown = Copy("other.gif");
        var recent = Copy(new string('b', 64) + ".gif");
        File.SetLastWriteTimeUtc(recent, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(sent, old);
        var temp = Directory.CreateDirectory(Path.Combine(data, "test-temp"));
        var empty = temp.CreateSubdirectory($"suzu-native-import-{Guid.NewGuid():N}");
        var occupied = temp.CreateSubdirectory($"suzu-wechat-{Guid.NewGuid():N}");
        var fresh = temp.CreateSubdirectory($"suzu-wechat-{Guid.NewGuid():N}");
        File.WriteAllText(Path.Combine(occupied.FullName, "keep"), "keep");
        empty.LastWriteTimeUtc = occupied.LastWriteTimeUtc = old;
        var path = Path.Combine(cache, "similarity-v1.db");
        using (var db = WindowsSqlite.OpenForWrite(path))
        {
            db.Execute("CREATE TABLE similarity_v1 (path TEXT PRIMARY KEY, payload TEXT)", token);
            db.Execute("INSERT INTO similarity_v1 VALUES (?, 'live')", token, Path.GetFullPath(png));
            db.Execute("BEGIN", token);
            for (int i = 0; i < 1507; i++)
                db.Execute("INSERT INTO similarity_v1 VALUES (?, zeroblob(512))", token, $"previous/{i}.png");
            db.Execute("COMMIT", token);
        }
        long before = new FileInfo(path).Length;
        LibraryImportIndex.Warm(data, token, temp.FullName);
        Require(File.Exists(sent) && File.Exists(unknown) && File.Exists(recent) &&
            !File.Exists(orphan) && !File.Exists(pending), "Wrong GIF cache entries removed.");
        Require(!Directory.Exists(empty.FullName) && Directory.Exists(occupied.FullName) &&
            Directory.Exists(fresh.FullName), "Wrong temp directories removed.");
        using var check = WindowsSqlite.OpenIfPresent(path)!;
        Require(check.Read("SELECT path FROM similarity_v1", 1, token).Single()[0] == Path.GetFullPath(png) &&
            new FileInfo(path).Length < before, "Stale similarity entries or pages left behind.");
        Console.WriteLine($"Cache cleanup: similarity {before} -> {new FileInfo(path).Length} bytes; live send preserved.");
    }

    internal static void ColdProcess(string data)
    {
        var token = CancellationToken.None;
        var timer = Stopwatch.StartNew();
        var matcher = new SuzuEmojy.Windows.WeChat.WeChatOriginalMatch();
        Require(!matcher.TryStage(data, new string('0', 32), Path.Combine(data, "not-published"), token) && matcher.HashedBytes == 0,
            "A fresh-process miss hashed the old library again.");
        var index = LibraryImportIndex.Read(data, token);
        var candidates = index.Files.Select(pair => (Path: Path.Combine(data, "images", pair.Key), pair.Value.Revision)).ToArray();
        using var sent = new SentImageMatch(data);
        using var noPixels = new MemoryStream();
        Require(sent.Find("p:" + new string('0', 32), noPixels, candidates, token) is null && sent.FallbackDecodes == 0,
            "A fresh process decoded old send caches to build an in-memory index.");
        var gif = index.Files.First(pair => pair.Value.GifMd5 is not null);
        byte[] bytes = File.ReadAllBytes(Path.Combine(data, "images", gif.Key));
        bytes[13] ^= 1;
        using var db = WindowsSqlite.OpenIfPresent(Path.Combine(data, "features.db"));
        var gifs = new GifContentMatch(db, candidates.Where(candidate => Path.GetExtension(candidate.Path) == ".gif"), token);
        using var incoming = new MemoryStream(bytes);
        Require(gifs.Find(incoming, token) is null &&
            gifs.ParsedCandidates == 0, "A fresh process parsed unrelated stored GIFs instead of querying SQLite.");
        var android = index.Androids.Where(pair => pair.Value.Md5 is not null).GroupBy(pair => pair.Value.Md5)
            .First(group => group.Count() == 1).Single();
        string staged = Path.Combine(data, "android-staged");
        var size = (android.Value.Width, android.Value.Height);
        Require(!matcher.TryStageAndroid(data, new string('0', 32), staged, size, token) && matcher.AndroidEncodes == 0,
            "An Android miss reconstructed the old library in a fresh process.");
        Require(matcher.TryStageAndroid(data, android.Value.Md5, staged, size, token) && matcher.AndroidEncodes == 0 &&
            matcher.HashedBytes == new FileInfo(Path.Combine(data, "images", android.Key)).Length,
            "A cold Android hit did not use its persisted identity and verify just its candidate.");
        File.Delete(staged);
        Console.WriteLine($"Fresh-process lookups = {timer.ElapsedMilliseconds} ms; unrelated original hashes = 0, old cache decodes = 0, stored GIF parses = 0, Android encodes = 0.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
