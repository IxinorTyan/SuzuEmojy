using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatOriginalMatchTests
{
    internal static async Task ReplayGifReturn(string repo, string original, string returned, string output)
    {
        string root = Directory.CreateDirectory(Path.Combine(output, "gif-return-" + Guid.NewGuid().ToString("N"))).FullName;
        string data = Path.Combine(root, "library");
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(data, "images")).FullName, "original.gif");
        byte[] before = File.ReadAllBytes(original), incoming = File.ReadAllBytes(returned);
        File.WriteAllBytes(path, before);
        string delivered = Path.Combine(root, "returned.gif"); File.WriteAllBytes(delivered, incoming);
        using var service = new WeChatStickerOperations { Diagnostics = Console.WriteLine };
        var commands = new LibraryCommands(repo, data, service);
        try
        {
            foreach (string action in new[] { "wx_drag", "import", "without-identity" })
            {
                var result = await commands.Run(action == "wx_drag"
                    ? new WeChatDropImport([new("returned.gif", Bytes: incoming, ResourceId: Md5(incoming))], action)
                    : new ImageImport([delivered], action, action == "without-identity" ? null : Md5(incoming)), true);
                Require(result.Result is { Count: 0, Skipped: 1, Failed: 0, Error: null } &&
                    result.Snapshot!.Images.Length == 1 && result.Snapshot.Images.Single().Path == path &&
                    result.Snapshot.Images.Single().Categories.Contains(action) && File.ReadAllBytes(path).SequenceEqual(before),
                    "GIF return did not reuse the unchanged original: " + action);
                Console.WriteLine($"GIF return {action}: added=0, skipped=1; original bytes unchanged.");
            }
        }
        finally { await commands.ReleaseWeChat(); }
        Console.WriteLine("Exact GIF return replay passed. " + root);
    }

    internal static async Task ReplayAndroidStatic(string repo, string original, string returned, string identity, string output, string? existingData = null)
    {
        string root = Directory.CreateDirectory(Path.Combine(output, "android-static-" + Guid.NewGuid().ToString("N"))).FullName;
        byte[] bytes;
        using (var input = File.OpenRead(original))
        {
            var frame = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
            var timer = System.Diagnostics.Stopwatch.StartNew();
            bytes = AndroidStaticGifIdentity.Encode(frame, CancellationToken.None);
            Console.WriteLine($"Android static GIF: {frame.PixelWidth}x{frame.PixelHeight}, MD5={Md5(bytes)}, bytes={bytes.Length}, encodeMs={timer.ElapsedMilliseconds}");
        }
        File.WriteAllBytes(Path.Combine(root, "android-reconstructed.gif"), bytes);
        Require(Md5(bytes) == identity, "Reconstructed Android GIF is not byte-identical to the actual sent resource.");
        string library = existingData ?? Path.Combine(root, "library"), images = Directory.CreateDirectory(Path.Combine(library, "images")).FullName;
        string originalPath = Path.Combine(images, Path.GetFileName(original));
        if (existingData is null) File.Copy(original, originalPath);
        string originalMd5 = Md5(File.ReadAllBytes(original));
        var before = (await LibrarySnapshot.ReadAsync(library)).Images.ToDictionary(item => item.Path, item => Md5(File.ReadAllBytes(item.Path)));
        string standard = returned;
        if (Path.GetExtension(returned) == ".wxgf")
        {
            string copied = Path.Combine(root, "delivered.wxgf"); File.Copy(returned, copied);
            standard = WeChatStickerOperations.ConvertWxgf(copied, StickerVideoConverter.Find(repo), CancellationToken.None);
        }
        using var service = new WeChatStickerOperations { Diagnostics = Console.WriteLine };
        var commands = new LibraryCommands(repo, library, service);
        try
        {
            foreach (var entry in new[] { (Action: "wx_drag", Path: standard, Category: "wx_drag"),
                (Action: "import", Path: standard, Category: "import"),
                (Action: "import", Path: Path.Combine(root, "android-reconstructed.gif"), Category: "untranscoded-gif") })
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var result = await commands.Run(entry.Action == "wx_drag"
                    ? new WeChatDropImport([new(identity, Bytes: File.ReadAllBytes(returned), ResourceId: identity)], entry.Category)
                    : new ImageImport([entry.Path], entry.Category, identity), true);
                Require(result.Result is { Count: 0, Skipped: 1, Failed: 0, Error: null } &&
                    result.Snapshot!.Images.Length == before.Count &&
                    result.Snapshot.Images.Single(item => item.Path == originalPath).Categories.Contains(entry.Category) && Md5(File.ReadAllBytes(originalPath)) == originalMd5,
                    "Actual Android static return was not a duplicate with unchanged original: " + entry.Category);
                Console.WriteLine($"Actual Android static {entry.Category}: added=0, skipped=1, failed=0, elapsedMs={timer.ElapsedMilliseconds}.");
            }
            if (existingData is null)
            {
                var ordinary = await commands.Run(new ImageImport([standard], Category: "without-identity"), true);
                Require(ordinary.Result is { Count: 1, Skipped: 0, Failed: 0 } && ordinary.Snapshot!.Images.Length == 2 &&
                    !ordinary.Snapshot.Images.Single(item => item.Path == originalPath).Categories.Contains("without-identity"),
                    "Unidentified lossy pixels were guessed to be the original.");
            }
            foreach (var item in before) Require(Md5(File.ReadAllBytes(item.Key)) == item.Value, "Static replay changed an existing original.");
            Require(service.KeyReads == 0, "Decoded-payload replay unnecessarily read WeChat session keys.");
        }
        finally { await commands.ReleaseWeChat(); }
        string? existingLibrary = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(original))!);
        if (existingLibrary is not null && Path.GetFileName(Path.GetDirectoryName(original)) == "images")
        {
            var matcher = new WeChatOriginalMatch();
            for (int i = 0; i < 2; i++)
            {
                int previousEncodes = matcher.AndroidEncodes;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                string staged = Path.Combine(root, "existing-staged-" + i);
                using var input = File.OpenRead(original);
                var size = AndroidStaticGifIdentity.Size(input, CancellationToken.None)!.Value;
                Require(matcher.TryStageAndroid(existingLibrary, identity, staged, size, CancellationToken.None) &&
                    Md5(File.ReadAllBytes(staged)) == originalMd5, "Actual existing library could not recover the static original.");
                Require(i == 0 || matcher.AndroidEncodes == previousEncodes, "Warm original lookup reencoded unchanged images.");
                Console.WriteLine($"Actual existing library: pass={i + 1}, encoded={matcher.AndroidEncodes - previousEncodes}, elapsedMs={timer.ElapsedMilliseconds}, original bytes unchanged.");
            }
        }
        Console.WriteLine("Actual Android static resource identity and both shared import paths passed. " + root);
    }

    // Inputs are user-authorized local sample pairs, never checked into Git.
    internal static async Task Replay(string repo, string samples, string output, string? existingData = null)
    {
        string root = Directory.CreateDirectory(Path.Combine(output, "original-replay-" + Guid.NewGuid().ToString("N"))).FullName;
        using var service = new WeChatStickerOperations();
        string data = existingData ?? Path.Combine(root, "library");
        var commands = new LibraryCommands(repo, data, service);
        try
        {
            int count = 0;
            foreach (string gif in Directory.GetFiles(samples, "*.gif"))
            {
                string id = Md5(File.ReadAllBytes(gif));
                string cache = Path.Combine(samples, id + ".wxgf");
                Require(File.Exists(cache), "No WXGF pair for original " + id);
                if (existingData is null)
                {
                    var added = await commands.Run(new ImageImport([gif], Category: "originals"), true);
                    Require(added.Result is { Count: 1, Failed: 0 }, "Original sample import failed.");
                }
                else
                {
                    var matcher = new WeChatOriginalMatch();
                    string staged = Path.Combine(root, id + ".existing");
                    if (!matcher.TryStage(data, id, staged, CancellationToken.None))
                    { Console.WriteLine("Not in existing library, no seed or inferred match: " + id); continue; }
                    File.Delete(staged);
                }
                var snapshot = await LibrarySnapshot.ReadAsync(data);
                var before = snapshot.Images.ToDictionary(item => item.Path, item => WeChatOriginalMatchTests.Md5(File.ReadAllBytes(item.Path)));
                var returned = await commands.Run(new WeChatDropImport(Category: id, Files:
                    [new(id, Bytes: File.ReadAllBytes(cache), ResourceId: id)]), true);
                Require(returned.Result is { Count: 0, Skipped: 1, Failed: 0, Error: null } &&
                    returned.Snapshot!.Images.Length == before.Count &&
                    returned.Snapshot.Images.Count(item => item.Categories.Contains(id)) == 1,
                    "Real Android-to-WeChat return was not an exact duplicate: " + id);
                foreach (var original in before)
                    Require(Md5(File.ReadAllBytes(original.Key)) == original.Value, "Replay modified an original.");
                var standard = await commands.Run(new ImageImport([cache], Category: "standard-" + id, WeChatResourceId: id), true);
                Require(standard.Result is { Count: 0, Skipped: 1, Failed: 0 } &&
                    standard.Snapshot!.Images.Length == before.Count && standard.Snapshot.Images.Count(item => item.Categories.Contains("standard-" + id)) == 1,
                    "Original native identity was lost by standard file import: " + id);
                count++;
                Console.WriteLine($"Original {id}: wx_drag skipped=1, added=0; original GIF bytes preserved.");
            }
            Require(count > 0 && service.DropFileReads == 0 && service.KeyReads == 0 && service.ScannedFiles == 0,
                "Original return unnecessarily read/decrypted/scanned WeChat data.");
            Console.WriteLine($"Real original-identity replay passed: {count} pairs. {root}");
        }
        finally { await commands.ReleaseWeChat(); }
    }

    internal static async Task Run(string repo, string output)
    {
        string root = Directory.CreateDirectory(Path.Combine(output, "wechat-originals")).FullName;
        string source = Path.Combine(root, "animation.gif");
        byte[] original = Convert.FromBase64String("R0lGODlhBgAFAIEAAMg8tAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQACQAAACwAAAAABgAFAAAIDAABCBxIsKDBgwIDAgAh+QQBDwABACwAAAAABgAFAIEoZCgAAAAAAAAAAAAIDAABCBxIsKDBgwIDAgA7");
        File.WriteAllBytes(source, original);
        string data = Path.Combine(root, "library");
        using var service = new WeChatStickerOperations();
        var commands = new LibraryCommands(repo, data, service);
        try
        {
            var added = await commands.Run(new ImageImport([source], Category: "original"), true);
            Require(added.Result is { Count: 1, Failed: 0, Error: null }, "Could not seed original GIF.");
            string path = added.Snapshot!.Images.Single().Path;
            // Private emoji ID is authoritative even when WeChat's delivered
            // representation is a different format or cannot be decoded.
            var drop = await commands.Run(new WeChatDropImport(Category: "returned", Files:
                [new("returned.wxgf", Bytes: "wxgf"u8.ToArray(), ResourceId: Md5(original))]), true);
            Require(drop.Result is { Count: 0, Skipped: 1, Failed: 0, Error: null } &&
                drop.Snapshot!.Images.Single().Path == path && drop.Snapshot.Images.Single().Categories.Contains("returned"),
                "Native original ID did not reach shared deduplication/category routing.");
            Require(File.ReadAllBytes(path).SequenceEqual(original) && service.DropFileReads == 0 && service.KeyReads == 0,
                "Exact original return reencoded the original or read/decrypted the WeChat cache.");
            string returnedFile = Path.Combine(root, "standard-return.png");
            WritePng(returnedFile, 70);
            var standard = await commands.Run(new ImageImport([returnedFile], Category: "standard-return", WeChatResourceId: Md5(original)), true);
            Require(standard.Result is { Count: 0, Skipped: 1, Failed: 0 } && standard.Snapshot!.Images.Single().Path == path &&
                standard.Snapshot.Images.Single().Categories.Contains("standard-return"), "Standard file drops lost the original native identity.");
            string legacyData = Path.Combine(root, "legacy-single-frame");
            string legacyPath = Path.Combine(Directory.CreateDirectory(Path.Combine(legacyData, "images")).FullName, "legacy.gif");
            string legacyPng = Path.Combine(root, "legacy-source.png"); WritePng(legacyPng, 20);
            string legacyGif = StaticGifCache.TryPrepare(legacyPng, Path.Combine(root, "legacy-send"), CancellationToken.None)!;
            byte[] legacyBytes = File.ReadAllBytes(legacyGif); File.WriteAllBytes(legacyPath, legacyBytes);
            var legacyCommands = new LibraryCommands(repo, legacyData, service);
            foreach (string action in new[] { "wx_drag", "import" })
            {
                var legacy = await legacyCommands.Run(action == "wx_drag"
                    ? new WeChatDropImport([new("legacy-return", Bytes: "wxgf"u8.ToArray(), ResourceId: Md5(legacyBytes))], action)
                    : new ImageImport([returnedFile], action, Md5(legacyBytes)), true);
                Require(legacy.Result is { Count: 0, Skipped: 1, Failed: 0 } && legacy.Snapshot!.Images.Single().Path == legacyPath &&
                    File.ReadAllBytes(legacyPath).SequenceEqual(legacyBytes), "Matched legacy single-frame GIF was re-cleaned as a new PNG.");
            }
            var invalid = await commands.Run(new WeChatDropImport(Files:
                [new("wrong.wxgf", Bytes: "wxgf"u8.ToArray(), ResourceId: new string('0', 32))]), true);
            Require(invalid.Result is { Count: 0, Skipped: 0, Failed: 1 }, "Unrelated resource ID matched an original.");
            string fresh = Path.Combine(root, "fresh.png");
            WritePng(fresh, 50);
            var mixed = await commands.Run(new WeChatDropImport(Category: "mixed", Files:
                [new("original", Bytes: "wxgf"u8.ToArray(), ResourceId: Md5(original)),
                 new("fresh", Bytes: File.ReadAllBytes(fresh)), new("failed", Error: "synthetic failure")]), true);
            Require(mixed.Result is { Count: 1, Skipped: 1, Failed: 1, Error: null } &&
                mixed.Snapshot!.Images.Count(item => item.Categories.Contains("mixed")) == 2 &&
                File.ReadAllBytes(path).SequenceEqual(original),
                "Mixed native original/new/failed media did not preserve shared import counts and categories.");
            var matcher = new WeChatOriginalMatch();
            string staged = Path.Combine(root, "staged");
            Require(matcher.TryStage(data, Md5(original), staged, CancellationToken.None), "Exact GIF MD5 was not found.");
            File.Delete(staged);
            File.WriteAllBytes(path, [.. original, 7]);
            Require(!matcher.TryStage(data, Md5(original), staged, CancellationToken.None) && !File.Exists(staged),
                "Changed original reused its stale cached hash.");
            Require(!matcher.TryStage(Path.Combine(root, "other-library"), Md5([.. original, 7]), staged, CancellationToken.None),
                "Original identity crossed library roots.");
            File.WriteAllBytes(path, original);
            string png = Path.Combine(Path.GetDirectoryName(path)!, "static.png");
            WritePng(png, 10);
            string cache = Path.Combine(data, "cache", "gif_output");
            string sent = StaticGifCache.TryPrepare(png, cache, CancellationToken.None)!;
            byte[] sentBytes = File.ReadAllBytes(sent);
            Require(matcher.TryStage(data, Md5(sentBytes), staged, CancellationToken.None) &&
                File.ReadAllBytes(staged).SequenceEqual(File.ReadAllBytes(png)), "Exact send-cache identity did not restore the static original.");
            File.Delete(staged);
            WritePng(png, 11);
            Require(!matcher.TryStage(data, Md5(sentBytes), staged, CancellationToken.None), "Stale send cache matched a changed original.");
            string ambiguous = Path.Combine(root, "ambiguous-library");
            string images = Directory.CreateDirectory(Path.Combine(ambiguous, "images")).FullName;
            string first = Path.Combine(images, "first.png"), second = Path.Combine(images, "second.png");
            WritePng(first, 10); WritePng(second, 10, 254);
            string firstSent = StaticGifCache.TryPrepare(first, Path.Combine(ambiguous, "cache", "gif_output"), CancellationToken.None)!;
            string secondSent = StaticGifCache.TryPrepare(second, Path.Combine(ambiguous, "cache", "gif_output"), CancellationToken.None)!;
            Require(!File.ReadAllBytes(first).SequenceEqual(File.ReadAllBytes(second)) &&
                File.ReadAllBytes(firstSent).SequenceEqual(File.ReadAllBytes(secondSent)), "Send-cache collision fixture was not ambiguous.");
            Require(!matcher.TryStage(ambiguous, Md5(File.ReadAllBytes(firstSent)), staged, CancellationToken.None) && !File.Exists(staged),
                "Identical lossy send caches selected an arbitrary distinct original.");
            Require(!matcher.TryStage(data, "../bad-id", staged, CancellationToken.None), "Malformed resource ID was used as a path.");
            CheckBatchSendCache(root);
            await CheckBatchReplacement(repo, root);
            VerifiedGifReceipts(root, original);
            AndroidStatic(root);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { matcher.TryStage(data, Md5(original), staged, cancelled.Token); }
            catch (OperationCanceledException)
            {
                Console.WriteLine("WeChat original identity passed: exact GIF and send-cache MD5, unchanged bytes, mixed shared import counts/categories, ambiguous send caches, stale revisions, library isolation and cancellation.");
                return;
            }
            throw new InvalidOperationException("Original matching ignored cancellation.");
        }
        finally { await commands.ReleaseWeChat(); }
    }

    private static void CheckBatchSendCache(string root)
    {
        string data = Path.Combine(root, "batch-send");
        string images = Directory.CreateDirectory(Path.Combine(data, "images")).FullName;
        string first = Path.Combine(images, "first.png"), second = Path.Combine(images, "second.png");
        WritePng(first, 10); WritePng(second, 90);
        string cache = Path.Combine(data, "cache", "gif_output");
        string a = StaticGifCache.TryPrepare(first, cache, CancellationToken.None)!;
        string b = StaticGifCache.TryPrepare(second, cache, CancellationToken.None)!;
        var bytes = File.ReadAllBytes(a);
        string id = Md5(bytes).ToUpperInvariant(), staged = Path.Combine(root, "batch-send-staged");
        var matcher = new WeChatOriginalMatch();
        using var batch = new WeChatOriginalMatch.Batch(data, CancellationToken.None);
        Require(id != Md5(File.ReadAllBytes(b)).ToUpperInvariant() && new FileInfo(b).Length == bytes.Length &&
            matcher.TryStage(batch, id, staged) && File.ReadAllBytes(staged).SequenceEqual(File.ReadAllBytes(first)),
            "An indexed send cache did not identify its original.");
        File.Delete(staged);
        // Combine an indexed hit with a replaced cache of identical size and timestamp.
        var modified = File.GetLastWriteTimeUtc(b);
        File.Move(b, b + ".old");
        File.WriteAllBytes(b, bytes);
        File.SetLastWriteTimeUtc(b, modified);
        Require(!matcher.TryStage(batch, id, staged) && !File.Exists(staged),
            "The batch missed an ambiguous replacement behind a stale send identity.");
        File.Delete(a);
        Require(matcher.TryStage(batch, id, staged) && File.ReadAllBytes(staged).SequenceEqual(File.ReadAllBytes(second)),
            "A missing send cache hid the new match or restored the wrong original.");
    }

    private static async Task CheckBatchReplacement(string repo, string root)
    {
        string data = Path.Combine(root, "batch");
        string images = Directory.CreateDirectory(Path.Combine(data, "images")).FullName;
        string first = Path.Combine(images, "first.png"), second = Path.Combine(images, "second.png");
        string replacement = Path.Combine(root, "replacement.png");
        WritePng(first, 10);
        WritePng(second, 20);
        WritePng(replacement, 30);
        LibraryImportIndex.Warm(data, CancellationToken.None);
        var bytes = File.ReadAllBytes(replacement);
        var modified = File.GetLastWriteTimeUtc(second);
        using var service = new WeChatStickerOperations();
        var commands = new LibraryCommands(repo, data, service);
        service.Diagnostics = _ =>
        {
            // The second original changes between two lookups in one drop.
            service.Diagnostics = null;
            File.Move(second, Path.Combine(root, "previous.png"));
            File.Move(replacement, second);
            File.SetLastWriteTimeUtc(second, modified);
        };
        var result = await commands.Run(new WeChatDropImport([
            new("first", Bytes: "wxgf"u8.ToArray(), ResourceId: Md5(File.ReadAllBytes(first))),
            new("second", Bytes: "wxgf"u8.ToArray(), ResourceId: Md5(bytes).ToUpperInvariant())], "batch"), true);
        Require(result.Result is { Skipped: 2, Count: 0, Failed: 0 } &&
            result.Snapshot!.Images.Count(item => item.Categories.Contains("batch")) == 2 &&
            File.ReadAllBytes(second).SequenceEqual(bytes), "A batch reused the original list after a replacement.");
    }

    private static void AndroidStatic(string root)
    {
        string data = Path.Combine(root, "android-static-library"), images = Directory.CreateDirectory(Path.Combine(data, "images")).FullName;
        string png = Path.Combine(images, "source.png"), staged = Path.Combine(root, "android-static-staged");
        WritePng(png, 10);
        string id;
        using (var input = File.OpenRead(png)) id = AndroidStaticGifIdentity.Hash(AndroidStaticGifIdentity.Read(input, CancellationToken.None), CancellationToken.None);
        var matcher = new WeChatOriginalMatch();
        Require(matcher.TryStageAndroid(data, id, staged, (2, 1), CancellationToken.None) &&
            Md5(File.ReadAllBytes(staged)) == Md5(File.ReadAllBytes(png)), "Android static GIF identity missed its source PNG.");
        File.Delete(staged);
        int encodes = matcher.AndroidEncodes;
        Require(matcher.TryStageAndroid(data, id, staged, (2, 1), CancellationToken.None) && matcher.AndroidEncodes == encodes,
            "Warm Android identity was unnecessarily recomputed.");
        File.Delete(staged);
        Require(!matcher.TryStageAndroid(data, id, staged, (3, 1), CancellationToken.None) && matcher.AndroidEncodes == encodes,
            "Wrong dimensions matched or encoded an unrelated candidate.");
        Require(!matcher.TryStageAndroid(Path.Combine(root, "android-other-library"), id, staged, (2, 1), CancellationToken.None),
            "Android identity crossed library roots.");
        WritePng(png, 11);
        Require(!matcher.TryStageAndroid(data, id, staged, (2, 1), CancellationToken.None) && !File.Exists(staged),
            "Changed PNG reused its Android identity.");
        WritePng(png, 10);
        string second = Path.Combine(images, "second.png"); WritePng(second, 10, 254);
        Require(!matcher.TryStageAndroid(data, id, staged, (2, 1), CancellationToken.None),
            "Distinct originals producing the same Android GIF selected an arbitrary source.");
        LibraryImportIndex.Warm(data, CancellationToken.None);
        using (var batch = new WeChatOriginalMatch.Batch(data, CancellationToken.None))
        {
            var indexed = new WeChatOriginalMatch();
            Require(!indexed.TryStageAndroid(batch, id, staged, (2, 1)), "Indexed Android collision selected an arbitrary source.");
            File.Delete(second);
            Require(!indexed.TryStageAndroid(batch, id, staged, (3, 1)) &&
                indexed.TryStageAndroid(batch, id.ToUpperInvariant(), staged, (2, 1)) && indexed.AndroidEncodes == 0 &&
                File.ReadAllBytes(staged).SequenceEqual(File.ReadAllBytes(png)), "Indexed Android match lost size, case or revision checks.");
            File.Delete(staged);
        }
        string gif = Path.Combine(images, "already-gif.gif");
        using (var input = File.OpenRead(png)) File.WriteAllBytes(gif, AndroidStaticGifIdentity.Encode(AndroidStaticGifIdentity.Read(input, CancellationToken.None), CancellationToken.None));
        using (var input = File.OpenRead(gif)) Require(AndroidStaticGifIdentity.Size(input, CancellationToken.None) is null,
            "An existing GIF was treated as an Android PNG-to-GIF conversion.");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        bool stopped = false;
        try { matcher.TryStageAndroid(data, id, staged, (2, 1), cancelled.Token); }
        catch (OperationCanceledException) { stopped = true; }
        Require(stopped && !File.Exists(staged), "Android identity ignored cancellation or published a partial match.");
        Console.WriteLine("Android static identity passed: exact source, transparent pixels, cached warm lookup, dimensions, revision invalidation, ambiguous lossy sources, GIF exclusion, library isolation and cancellation.");
    }

    private static void VerifiedGifReceipts(string root, byte[] gif)
    {
        string data = Path.Combine(root, "verified-gif-receipts");
        string images = Directory.CreateDirectory(Path.Combine(data, "images")).FullName;
        string first = Path.Combine(images, "first.gif"), second = Path.Combine(images, "second.gif");
        string staged = Path.Combine(root, "verified-gif-staged");
        File.WriteAllBytes(first, gif);
        byte[] other = [.. gif, 7]; File.WriteAllBytes(second, other);
        LibraryIndexWarmup.Run(data, CancellationToken.None);
        var matcher = new WeChatOriginalMatch();
        Require(!matcher.TryStage(data, new string('0', 32), staged, CancellationToken.None) && matcher.HashedBytes == 0,
            "A cold miss rehashed GIFs with current verified file identities.");
        Require(matcher.TryStage(data, Md5(gif), staged, CancellationToken.None) && matcher.HashedBytes == gif.Length &&
            File.ReadAllBytes(staged).SequenceEqual(gif), "An indexed hit did not verify the actual GIF bytes.");
        File.Delete(staged);
        byte[] changed = [.. gif, 8]; File.WriteAllBytes(second, changed);
        File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddSeconds(2));
        var stale = new WeChatOriginalMatch();
        Require(!stale.TryStage(data, Md5(other), staged, CancellationToken.None) && stale.HashedBytes == changed.Length,
            "A stale GIF receipt was trusted instead of hashing the changed source.");
        Require(stale.TryStage(data, Md5(changed), staged, CancellationToken.None) && File.ReadAllBytes(staged).SequenceEqual(changed),
            "A changed GIF became unfindable behind its old receipt.");
        File.Delete(staged);
        LibraryIndexWarmup.Run(data, CancellationToken.None);
        DateTime modified = File.GetLastWriteTimeUtc(second);
        File.Move(second, second + ".old");
        File.WriteAllBytes(second, other);
        File.SetLastWriteTimeUtc(second, modified);
        Require(stale.TryStage(data, Md5(other), staged, CancellationToken.None) &&
            File.ReadAllBytes(staged).SequenceEqual(other),
            "A same-size/time GIF replacement was hidden before the import index was warmed.");
        File.Delete(staged);
        LibraryImportIndex.Warm(data, CancellationToken.None);
        var replaced = new WeChatOriginalMatch();
        Require(replaced.TryStage(data, Md5(other), staged, CancellationToken.None) &&
            File.ReadAllBytes(staged).SequenceEqual(other),
            "An older size/time receipt overruled the durable identity of a replaced file.");
        File.Delete(staged);
        Console.WriteLine("Verified GIF lookup passed: zero unrelated GIF bytes hashed, exact hits verified, stale receipts invalidated.");
    }

    internal static string Md5(byte[] bytes)
    {
        using var md5 = MD5.Create();
        return BitConverter.ToString(md5.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }
    private static void WritePng(string path, byte color, byte alpha = 255)
    {
        byte[] pixels = [color, 30, 40, alpha, 0, 0, 0, 0];
        File.WriteAllBytes(path, StickerPreviewMedia.EncodePng(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 8)));
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
