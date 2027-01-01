using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SuzuEmojy.Windows;

internal static class NativeEditTests
{
    internal static async Task Run(string output)
    {
        CheckRecentRefresh(output);
        await CheckKeywordAliases(output);
        await CheckSparseOrderEdit(output);
        CheckIndexCrashRecovery(output);
        await CheckRecoveryGuards(output);
        var root = Path.Combine(output, $"原生图库写入-{Guid.NewGuid():N}");
        var images = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
        var first = Path.Combine(images, "🫖甲.png");
        var second = Path.Combine(images, "乙.gif");
        var third = Path.Combine(images, "丙.png");
        var outsider = Path.Combine(root, "outside.png");
        foreach (var file in new[] { first, second, third, outsider }) File.WriteAllBytes(file, [1, 2, 3]);

        // Both an invalid backend and a non-ASCII data path exercise the real dispatch.
        var runtime = new LibraryCommands(Path.Combine(root, "does-not-exist"), root);
        File.WriteAllText(Path.Combine(root, "categories.json"),
            """{"旧分类":["C:/旧库/🫖甲.PNG","乙.gif"],"全部表情":["丙.png"],"另一个":["乙.gif"]}""");
        File.WriteAllText(Path.Combine(root, "category_icons.json"), """{"旧分类":"🫖甲.png","另一个":"🧁"}""");
        File.WriteAllText(Path.Combine(root, "metadata.json"), """{"🫖甲.PNG":"旧词  保留","乙.gif":{"unknown":42}}""");
        File.WriteAllText(Path.Combine(root, "order.json"), """["丙.png","🫖甲.png","乙.gif"]""");
        File.WriteAllText(Path.Combine(root, "recent.json"), """["乙.gif","丙.png","不存在.gif"]""");
        var before = await LibrarySnapshot.ReadAsync(root);
        await Fails(() => runtime.Run(new CategoryCreation("all"), true));
        Require((await LibrarySnapshot.ReadAsync(root)).Categories.SequenceEqual(before.Categories),
            "A rejected first operation made the old JSON index unreadable.");
        const string renamed = " 选 ' ? ";
        var afterRename = (await runtime.Run(new CategoryRename("旧分类", renamed), true)).Snapshot!;
        Require(afterRename.Categories[0].Name == renamed.Trim() && afterRename.Categories[0].IconPath == first &&
            afterRename.Images.Single(x => x.Path == first).Categories.SequenceEqual(new[] { renamed.Trim() }),
            "Renaming a JSON-only category lost its icon or member.");
        var created = (await runtime.Run(new CategoryCreation(" 新收藏 "), true)).Snapshot!;
        Require(created.Categories.Select(x => x.Name).SequenceEqual(new[] { renamed.Trim(), "另一个", "新收藏" }),
            "New categories must append without replacing older categories.");
        await Fails(() => runtime.Run(MembershipEdit.Add([first, outsider], "新收藏"), true));
        var added = await runtime.Run(MembershipEdit.Add([first, first], "新收藏"), false);
        var duplicate = await runtime.Run(MembershipEdit.Add([first], "新收藏"), false);
        var moved = await runtime.Run(MembershipEdit.Move([second], renamed.Trim(), "新收藏"), false);
        var removed = await runtime.Run(MembershipEdit.Remove([first], "新收藏"), false);
        var removedAgain = await runtime.Run(MembershipEdit.Remove([first], "新收藏"), false);
        Require(added.Result.Count == 1 && duplicate.Result.Count == 0 && moved.Result.Count == 1 &&
            removed.Result.Count == 1 && removedAgain.Result.Count == 0,
            "Membership changes should report affected images once and ignore duplicate operations.");
        await runtime.Run(CategoryIconEdit.FromImage("新收藏", second), false);
        var afterOrder = (await runtime.Run(new CategoryOrderEdit(["新收藏", "另一个", renamed.Trim()]), true)).Snapshot!;
        Require(afterOrder.Categories[0].IconPath == second &&
            afterOrder.Images.Single(x => x.Path == second).Categories.SequenceEqual(new[] { "新收藏", "另一个" }) &&
            afterOrder.Images.Single(x => x.Path == first).Categories.SequenceEqual(new[] { renamed.Trim() }),
            "Category membership, icon, or ordering changed across a move.");
        var batch = MembershipEdit.Add([second, first], "新收藏");
        var preview = LibraryEditPreview.For(batch)!.Apply(afterOrder);
        var saved = await runtime.Run(batch, true);
        Require(saved.Result.Count == 1 && preview.Images.Select(x => x.Path).SequenceEqual(afterOrder.Images.Select(x => x.Path)) &&
            preview.Images.All(x => x.Categories.SequenceEqual(saved.Snapshot!.Images.Single(y => y.Path == x.Path).Categories)) &&
            preview.Images.Single(x => x.Path == first).Categories.SequenceEqual(["新收藏", renamed.Trim()]),
            "A batch add must preview the persisted sidebar order, preserving existing memberships and gallery order.");
        await runtime.Run(MembershipEdit.Remove([first], "新收藏"), false);
        await runtime.Run(new CategoryIconEdit("新收藏"), false);

        await runtime.Run(new KeywordEdit([first], KeywordChange.Add, "新词 保留 新词"), false);
        using (var metadata = WindowsSqlite.OpenForWrite(Path.Combine(root, "metadata.db")))
            metadata.Execute("UPDATE image_metadata SET tags = ?, created_at = ?", CancellationToken.None, "legacy-raw", "2017-02-03");
        var afterTags = (await runtime.Run(new KeywordEdit([first], KeywordChange.Remove, "旧词"), true)).Snapshot!;
        Require(afterTags.Images.Single(x => x.Path == first).Keywords == "保留 新词",
            "The legacy tag separator, stable deduplication or Unicode was lost.");
        using (var metadata = WindowsSqlite.OpenIfPresent(Path.Combine(root, "metadata.db"))!)
            Require(metadata.Read("SELECT tags, created_at FROM image_metadata", 2, CancellationToken.None).Single()
                .SequenceEqual(new[] { "legacy-raw", "2017-02-03" }), "Updating keywords must not rewrite unrelated DB columns.");
        using (var mirror = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "metadata.json"))))
            Require(mirror.RootElement.GetProperty("乙.gif").GetProperty("unknown").GetInt32() == 42, "Unrelated legacy JSON fields were lost.");
        var afterStickerOrder = (await runtime.Run(new ImageOrderEdit.Subset([second, first]), true)).Snapshot!;
        Require(afterStickerOrder.Images.Select(x => x.Path).SequenceEqual(new[] { third, second, first }),
            "Reordering a subset must keep unselected positions unchanged.");
        // The caller may have observed a different order before this write.
        await runtime.Run(new ImageOrderEdit.Subset([second, third, first]), false);
        var anchored = (await runtime.Run(new ImageOrderEdit.Anchor(first, second, after: false), true)).Snapshot!;
        Require(anchored.Images.Select(x => x.Path).SequenceEqual(new[] { first, second, third }),
            "An anchored move must preserve the latest relative order of other images.");
        Require(LibraryOrder.IsAnchorNoOp(new[] { "a", "b", "c" }, "a", "b", false, x => x, StringComparer.Ordinal) &&
            LibraryOrder.IsAnchorNoOp(new[] { "a", "b", "c" }, "b", "a", true, x => x, StringComparer.Ordinal) &&
            !LibraryOrder.IsAnchorNoOp(new[] { "a", "hidden", "b" }, "a", "b", false, x => x, StringComparer.Ordinal),
            "Only an adjacent drop in the full order should be suppressed before storage.");
        // A true no-op must not replace the already-current JSON mirror.
        var orderMirror = Path.Combine(root, "order.json");
        using (File.Open(orderMirror, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var unchanged = (await runtime.Run(new ImageOrderEdit.Anchor(first, second, after: false), true)).Snapshot!;
            Require(unchanged.Images.Select(x => x.Path).SequenceEqual(new[] { first, second, third }),
                "A true no-op must not rewrite the current mirror.");
        }
        // Even a stale mirror should not be published for a satisfied anchor.
        File.WriteAllText(orderMirror, "[]");
        using (File.Open(orderMirror, FileMode.Open, FileAccess.Read, FileShare.Read))
            await runtime.Run(new ImageOrderEdit.Anchor(first, second, after: false), false);
        Require(File.ReadAllText(orderMirror) == "[]", "A satisfied anchor must leave mirror repair to a real edit.");
        await runtime.Run(new ImageOrderEdit.Anchor(second, first, after: false), false);
        Require(JsonSerializer.Deserialize<string[]>(File.ReadAllText(orderMirror))!
            .SequenceEqual(new[] { Path.GetFileName(second), Path.GetFileName(first), Path.GetFileName(third) }),
            "An actual move must publish the new order.");
        await runtime.Run(new ImageOrderEdit.Anchor(first, second, after: false), false);
        await Fails(() => runtime.Run(new ImageOrderEdit.Anchor(first, outsider, after: true), true));

        var front = (await runtime.Run(new ImageOrderEdit.Edge([third, first], Front: true), true)).Snapshot!;
        Require(front.Images.Select(x => x.Path).SequenceEqual(new[] { first, third, second }),
            "Move to front must use the latest order rather than the selection order.");
        var back = (await runtime.Run(new ImageOrderEdit.Edge([third, first], Front: false), true)).Snapshot!;
        Require(back.Images.Select(x => x.Path).SequenceEqual(new[] { second, first, third }),
            "Move to end must preserve order within the selected group.");
        using (File.Open(orderMirror, FileMode.Open, FileAccess.Read, FileShare.Read))
            await runtime.Run(new ImageOrderEdit.Edge([first, third], Front: false), false);
        await runtime.Run(new ImageOrderEdit.Anchor(first, second, after: false), false);

        var recent = ((RecentResult)(await runtime.Run(new RecentUse(first, 3), false)).Result).Names;
        Require(recent.SequenceEqual(new[] { Path.GetFileName(first), Path.GetFileName(second), Path.GetFileName(third) }),
            "Promoting a JSON-only recent history dropped its existing order.");
        var smaller = (await runtime.Run(new RecentUse(third, 2), true));
        var latest = ((RecentResult)smaller.Result).Names;
        Require(latest.SequenceEqual(smaller.Snapshot!.Recent) &&
            latest.SequenceEqual(new[] { Path.GetFileName(third), Path.GetFileName(first) }),
            $"DB and recently used result disagree after promoting an entry. Expected: {Path.GetFileName(third)}, {Path.GetFileName(first)}; " +
            $"result: {string.Join(", ", latest)}; snapshot: {string.Join(", ", smaller.Snapshot!.Recent)}.");
        var legacy = Path.Combine(root, "旧版最近使用");
        var fixtures = Directory.CreateDirectory(Path.Combine(legacy, "images"));
        File.Copy(first, Path.Combine(fixtures.FullName, Path.GetFileName(first)));
        File.Copy(second, Path.Combine(fixtures.FullName, Path.GetFileName(second)));
        using (var db = WindowsSqlite.OpenForWrite(Path.Combine(legacy, "recent.db")))
        {
            db.Execute("CREATE TABLE recent_history(id INTEGER PRIMARY KEY, image_path TEXT, used_at TEXT)", CancellationToken.None);
            db.Execute("INSERT INTO recent_history VALUES (1, ?, '2020-01-01')", CancellationToken.None, Path.GetFileName(second));
        }
        var reopened = await new LibraryCommands(Path.Combine(root, "missing"), legacy)
            .Run(new RecentUse(Path.Combine(fixtures.FullName, Path.GetFileName(first)), 2), true);
        Require(reopened.Snapshot!.Recent.SequenceEqual(new[] { Path.GetFileName(first), Path.GetFileName(second) }),
            "The old used_at table was not migrated in place.");
        await CheckLegacyRecentLimit(root);

        var clock = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(1234560);
        Require(LibraryEdits.NextRecentTimestamp(clock.AddTicks(9), "2020-01-01 00:00:00.123456") ==
            "2020-01-01 00:00:00.123457", "Two updates in one persisted microsecond must not tie.");

        var iconMirror = Path.Combine(root, "category_icons.json");
        var originalBytes = File.ReadAllBytes(iconMirror);
        // Deny replacement of the second mirror; the first publication and DB changes must roll back.
        using (File.Open(Path.Combine(root, "categories.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Fails(() => runtime.Run(new CategoryRename("另一个", "不应保存"), true), io: true);
        Require(originalBytes.SequenceEqual(File.ReadAllBytes(iconMirror)) &&
            (await LibrarySnapshot.ReadAsync(root)).Categories.Any(x => x.Name == "另一个") &&
            !Directory.EnumerateFiles(root, ".index-*").Any(), "A mirror failure left a partial edit.");

        await Fails(() => runtime.Run(new BatchCategoryRemoval(["新收藏", "已不存在"]), true));
        var removedBatch = await runtime.Run(new BatchCategoryRemoval(["新收藏", "新收藏"]), true);
        Require(removedBatch.Result.Count == 1 && removedBatch.Snapshot!.Images.Length == 3 &&
            removedBatch.Snapshot.Categories.Select(item => item.Name).SequenceEqual(["另一个", renamed.Trim()]),
            "A stale batch must fail as a whole; a repeated category should count once and preserve originals.");

        foreach (var category in afterOrder.Categories)
            await runtime.Run(new CategoryRemoval(category.Name), false);
        var final = await LibrarySnapshot.ReadAsync(root);
        Require(final.Categories.Length == 0 && new[] { first, second, third }.All(file => File.ReadAllBytes(file).SequenceEqual(new byte[] { 1, 2, 3 })) &&
            !LibraryEdits.Handles(new ImageDeletion.WithCategory("另一个")),
            "Removing a folder must not remove image originals or fall back to a stale JSON list.");
    }

    private static void CheckRecentRefresh(string output)
    {
        var root = Path.Combine(output, "recent-refresh");
        var first = new Sticker(Path.Combine(root, "a.png"), "a.png", "original", ["folder"], false);
        var removed = first with { Name = "b.png", Path = Path.Combine(root, "b.png") };
        var last = first with { Name = "c.png", Path = Path.Combine(root, "c.png") };
        var library = new LibrarySnapshot(new() { ["recent_limit"] = JsonSerializer.SerializeToElement(2) },
            new(), [], [first, removed, last], ["b.png", "a.png"]);
        var results = new QuickPanelResults(library);
        results.Record(first);
        var refreshed = first with { Categories = ["folder"] };
        results.Refresh(library with { Images = [last, refreshed], Recent = ["c.png", "A.PNG"] });
        Require(results.Find("").SequenceEqual([refreshed, last]),
            "An in-memory send takes priority; deleted and duplicate names must not consume the history limit.");
        results.Record(first);
        var recent = results.Find("");
        Require(recent.Length == 2 && ReferenceEquals(recent[0], refreshed) && recent[1] == last,
            "Sending from a retained card must promote the current record once and keep the next surviving recent.");
    }

    private static async Task CheckKeywordAliases(string output)
    {
        var root = Path.Combine(output, $"keywords-{Guid.NewGuid():N}");
        var images = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
        var first = Path.Combine(images, "Ä.png");
        var second = Path.Combine(images, "second.png");
        foreach (var path in new[] { first, second }) File.WriteAllBytes(path, [1]);
        var commands = new LibraryCommands(root, root);
        var token = CancellationToken.None;
        var database = Path.Combine(root, "metadata.db");
        var mirror = Path.Combine(root, "metadata.json");
        File.WriteAllText(mirror, """{"Ä.png":"keep","old/ä.PNG":"stale","second.png":"other"}""");
        using (var db = WindowsSqlite.OpenForWrite(database))
        {
            db.Execute(LibraryEdits.CreateMetadata, token);
            db.Execute("INSERT INTO image_metadata(image_path,keywords) VALUES (?, 'stale'), (?, 'keep'), (?, 'other')",
                token, @"old\ä.PNG", "Ä.png", "second.png");
            db.Execute("CREATE TRIGGER reject_rewrite BEFORE UPDATE ON image_metadata WHEN OLD.keywords=NEW.keywords " +
                "BEGIN SELECT RAISE(ABORT, 'Unchanged keyword'); END", token);
        }

        var add = new KeywordEdit([first], KeywordChange.Add, "keep");
        using (File.Open(mirror, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Fails(() => commands.Run(add, false), io: true);
        using (var db = WindowsSqlite.OpenIfPresent(database)!)
            Require(db.Read("SELECT keywords FROM image_metadata WHERE image_path = ?", 1, token, @"old\ä.PNG").Single()[0] == "stale",
                "A failed keyword mirror publication must roll back the alias edit.");

        await commands.Run(add, false);
        using (var db = WindowsSqlite.OpenIfPresent(database)!)
            Require(db.Read("SELECT keywords FROM image_metadata ORDER BY rowid", 1, token).Select(row => row[0]).SequenceEqual(["keep", "keep", "other"]),
                "Matching the last alias must not hide a stale earlier alias.");
        var saved = LibrarySnapshotReader.ReadObject(root, "metadata.json");
        Require(saved.Count == 2 && saved["Ä.png"].GetString() == "keep" && saved["second.png"].GetString() == "other",
            "The mirror must collapse legacy aliases and preserve unselected keywords.");
        using (File.Open(mirror, FileMode.Open, FileAccess.Read, FileShare.Read))
            await commands.Run(add, false);

        var batch = (await commands.Run(new KeywordEdit([first, second], KeywordChange.Add, "keep"), true)).Snapshot!;
        Require(batch.Images.Single(item => item.Path == second).Keywords == "other keep",
            "An unchanged selection must not suppress another image's keyword edit.");
    }

    private static async Task CheckSparseOrderEdit(string output)
    {
        var root = Path.Combine(output, $"order-{Guid.NewGuid():N}");
        var images = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
        var paths = Enumerable.Range(0, 5).Select(i => Path.Combine(images, $"{i}.png")).ToArray();
        foreach (var path in paths) File.WriteAllBytes(path, [1]);
        var commands = new LibraryCommands(root, root);
        await commands.Run(new ImageOrderEdit.Subset(paths), false);
        var database = Path.Combine(root, "order.db");
        var mirror = Path.Combine(root, "order.json");
        var token = CancellationToken.None;
        using (var db = WindowsSqlite.OpenForWrite(database))
            db.Execute("CREATE TRIGGER keep_slots BEFORE DELETE ON item_orders WHEN OLD.sort_order IN (0,2,4) " +
                "BEGIN SELECT RAISE(ABORT, 'Rewrote unselected slot'); END", token);

        var swap = new ImageOrderEdit.Subset([paths[3], paths[1]]);
        using (File.Open(mirror, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Fails(() => commands.Run(swap, false), io: true);
        Require((await LibrarySnapshot.ReadAsync(root)).Images.Select(item => item.Path).SequenceEqual(paths),
            "A failed order mirror publication must roll back the changed slots.");
        var edited = (await commands.Run(swap, true)).Snapshot!;
        string[] expected = ["0.png", "3.png", "2.png", "1.png", "4.png"];
        Require(edited.Images.Select(item => item.Name).SequenceEqual(expected) &&
            JsonSerializer.Deserialize<string[]>(File.ReadAllText(mirror))!.SequenceEqual(expected),
            "A filtered swap must preserve unselected positions in both indexes.");

        using (var db = WindowsSqlite.OpenForWrite(database))
        {
            db.Execute("DROP TRIGGER keep_slots", token);
            db.Execute("UPDATE item_orders SET sort_order = 12 WHERE sort_order = 4", token);
        }
        await commands.Run(new ImageOrderEdit.Anchor(paths[1], paths[2], after: false), false);
        using var check = WindowsSqlite.OpenIfPresent(database)!;
        Require(check.Read("SELECT sort_order FROM item_orders ORDER BY sort_order", 1, token)
            .Select(row => row[0]).SequenceEqual(["0", "1", "2", "3", "4"]),
            "A real move must normalize gaps in legacy order indexes.");
    }

    private static async Task CheckLegacyRecentLimit(string output)
    {
        var root = Path.Combine(output, "legacy-large-recent");
        var images = Directory.CreateDirectory(Path.Combine(root, "images")).FullName;
        var names = Enumerable.Range(0, 800).Select(i => $"history-{i:D4}.png").ToArray();
        foreach (var name in names) File.WriteAllBytes(Path.Combine(images, name), [1, 2, 3]);
        File.WriteAllText(Path.Combine(root, "config.json"), """{"recent_limit":999}""");
        File.WriteAllText(Path.Combine(root, "recent.json"), JsonSerializer.Serialize(names));
        using (var db = WindowsSqlite.OpenForWrite(Path.Combine(root, "recent.db")))
        {
            db.Execute("CREATE TABLE recent_history(id INTEGER PRIMARY KEY, image_path TEXT UNIQUE, updated_at TIMESTAMP)", CancellationToken.None);
            db.Execute("BEGIN IMMEDIATE", CancellationToken.None);
            foreach (var name in names.Reverse())
                db.Execute("INSERT INTO recent_history(image_path, updated_at) VALUES (?, '2020-01-01')", CancellationToken.None, name);
            db.Execute("COMMIT", CancellationToken.None);
        }

        var runtime = new LibraryCommands(Path.Combine(root, "missing"), root);
        var before = await LibrarySnapshot.ReadAsync(root);
        Require(before.RecentLimit == 999 && new QuickPanelResults(before).Find("").Length == 800,
            "The legacy recent limit or history was truncated on read.");
        var newest = Path.Combine(images, "new.png");
        File.WriteAllBytes(newest, [1, 2, 3]);
        var result = await runtime.Run(new RecentUse(newest, before.RecentLimit), true);
        var expected = new[] { "new.png" }.Concat(names).ToArray();
        Require(result.Result is RecentResult historyResult && historyResult.Names.SequenceEqual(expected) && result.Snapshot!.Recent.SequenceEqual(expected),
            "Sending a sticker must preserve all 800 legacy recent entries.");
        Require(JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(root, "recent.json")))!.SequenceEqual(expected),
            "The JSON mirror lost legacy recent entries.");
        Require((await runtime.SaveSettings(new System.Collections.Generic.Dictionary<string, object> { ["recent_limit"] = 999 }))["recent_limit"].GetInt32() == 999,
            "The legacy maximum must be accepted by settings persistence.");
        await Fails(() => runtime.SaveSettings(new System.Collections.Generic.Dictionary<string, object> { ["recent_limit"] = 1000 }));
        await Fails(() => runtime.Run(new RecentUse(newest, 1000), false));
    }

    private static void CheckIndexCrashRecovery(string output)
    {
        foreach (var checkpoint in new[] { "staged", "category_icons.json", "categories.json", "committed", "retired" })
        {
            var root = Directory.CreateDirectory(Path.Combine(output, $"crash-{Guid.NewGuid():N}")).FullName;
            File.WriteAllText(Path.Combine(root, "category_icons.json"), "{}");
            File.WriteAllText(Path.Combine(root, "categories.json"), "{\"old\":[]}");
            using (var db = LibraryEdits.Open(root, "categories.db", CancellationToken.None,
                LibraryEdits.CreateCategories, LibraryEdits.CreateMembership))
            {
                db.Execute("INSERT INTO categories(name) VALUES ('old')", CancellationToken.None);
                db.Execute("COMMIT", CancellationToken.None);
            }
            var exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            if (exe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) exe = Path.ChangeExtension(exe, ".exe");
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe,
                $"--index-crash-worker \"{root}\" {checkpoint}") { UseShellExecute = false, CreateNoWindow = true })!;
            if (!child.WaitForExit(15000)) { child.Kill(); throw new InvalidOperationException("Crash worker timed out."); }
            Require(child.ExitCode == 73, $"Crash worker exited unexpectedly: {child.ExitCode}.");
            IndexEditRecovery.Recover(root);
            IndexEditRecovery.Recover(root);
            bool committed = checkpoint is "committed" or "retired";
            using var read = WindowsSqlite.OpenIfPresent(Path.Combine(root, "categories.db"))!;
            Require(read.Read("SELECT name FROM categories", 1, CancellationToken.None).Single()[0] == (committed ? "new" : "old"),
                "Database did not recover to the expected transaction.");
            var names = LibrarySnapshotReader.ReadObject(root, "categories.json");
            var icons = LibrarySnapshotReader.ReadObject(root, "category_icons.json");
            Require(names.ContainsKey(committed ? "new" : "old") && icons.ContainsKey("new") == committed &&
                !Directory.EnumerateFiles(root, ".index-*").Any(), "Mirror recovery disagrees with SQLite or left a journal.");
        }
    }

    private static async Task CheckRecoveryGuards(string output)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, $"guards-{Guid.NewGuid():N}")).FullName;
        using (var lease = LibraryRootLease.Acquire(root))
        {
            bool denied = false;
            try { using var second = LibraryRootLease.Acquire(root); }
            catch (IOException) { denied = true; }
            Require(denied, "The same library must not be opened by another writer.");
        }
        using (LibraryRootLease.Acquire(root)) { }
        var lockFile = Path.Combine(root, ".suzu-library.lock");
        File.SetAttributes(lockFile, FileAttributes.ReadOnly);
        try
        {
            using var reader = LibraryRootLease.AcquireForRead(root);
            using var anotherReader = LibraryRootLease.AcquireBackupRead(root);
            Require(anotherReader is not null, "An existing read-only lock must support backup readers.");
        }
        finally { File.SetAttributes(lockFile, FileAttributes.Normal); }
        using (var reader = LibraryRootLease.AcquireForRead(root))
        {
            bool denied = false;
            try { using var writer = LibraryRootLease.Acquire(root); }
            catch (IOException) { denied = true; }
            Require(denied, "A backup reader must exclude live writers.");
        }
        var journal = Path.Combine(root, ".index-edit-journal.json");
        using (var db = LibraryEdits.Open(root, "order.db", CancellationToken.None, LibraryEdits.CreateOrder))
        {
            db.Execute("INSERT INTO item_orders VALUES ('a.png', 0)", CancellationToken.None);
            IndexEditRecovery.CommitCore(db, root, "order.db", CancellationToken.None,
                step => { if (step == "committed") throw new IOException("injected cleanup failure"); },
                ("order.json", new[] { "a.png" }));
        }
        Require(File.Exists(journal), "Committed edit must retain its journal on cleanup failure.");
        IndexEditRecovery.Recover(root);
        Require(!File.Exists(journal) && File.ReadAllText(Path.Combine(root, "order.json")).Contains("a.png"),
            "Recovery must preserve a committed edit.");

        // A journal that cannot be read/recovered must prevent each writer
        // from advancing the library. Use a locked file instead of a real peer.
        File.WriteAllText(journal, "{}");
        using (File.Open(journal, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var runtime = new LibraryCommands(Path.Combine(root, "missing"), root);
            using var stream = new MemoryStream();
            await Fails(() => runtime.Synchronize(stream, _ => {}, CancellationToken.None), io: true);
            await Fails(() => runtime.RefurbishOnStartup(CancellationToken.None), io: true);
            await Fails(() => runtime.SaveSettings(new System.Collections.Generic.Dictionary<string, object>()), io: true);
            Require(stream.Length == 0, "A failed recovery must prevent sync from sending a revision.");
            var images = Directory.CreateDirectory(Path.Combine(root, "images"));
            var original = Path.Combine(images.FullName, "salvage.png");
            File.WriteAllBytes(original, [1, 2, 3]);
            var destination = Directory.CreateDirectory(Path.Combine(output, $"salvage-{Guid.NewGuid():N}"));
            var exported = await runtime.Run(new FileExport([original], destination.FullName), false);
            Require(exported.Result.Count == 1 && File.ReadAllBytes(Path.Combine(destination.FullName, "salvage.png"))
                .SequenceEqual(new byte[] { 1, 2, 3 }), "Recovery failure must not prevent safe raw image export.");
        }
        File.Delete(journal);
    }

    internal static void CrashWorker(string root, string checkpoint)
    {
        using var lease = LibraryRootLease.Acquire(root);
        using var db = LibraryEdits.Open(root, "categories.db", CancellationToken.None,
            LibraryEdits.CreateCategories, LibraryEdits.CreateMembership);
        db.Execute("UPDATE categories SET name='new'", CancellationToken.None);
        IndexEditRecovery.CommitCore(db, root, "categories.db", CancellationToken.None,
            step => { if (step == checkpoint) Environment.Exit(73); },
            ("category_icons.json", new System.Collections.Generic.Dictionary<string, string> { ["new"] = "icon" }),
            ("categories.json", new System.Collections.Generic.Dictionary<string, string[]> { ["new"] = [] }));
        throw new InvalidOperationException("Crash checkpoint was not reached.");
    }

    private static async Task Fails(Func<Task> run, bool io = false)
    {
        try { await run(); }
        catch (Exception e) when (io ? e is IOException : e is ArgumentException) { return; }
        throw new InvalidOperationException("An invalid edit unexpectedly succeeded.");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
