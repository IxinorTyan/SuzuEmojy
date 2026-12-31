using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using static SuzuEmojy.Windows.LibrarySnapshotReader;

namespace SuzuEmojy.Windows;

internal static class LibraryResourceIngest
{
    private static readonly StringComparer FileNames = LibraryImagePaths.Comparer;
    private sealed record Existing(string Path, string Revision);
    private sealed record Group(string Name, string? Icon, HashSet<string> Members);

    internal static LibraryResult? TryRun(string data, LibraryIngestPlan plan, CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(data);
        if (Directory.Exists(root)) root = RuntimePrimitives.ExistingPath(root);
        var images = Path.Combine(root, "images");
        var iconDirectory = Path.Combine(root, "category_icons");
        RuntimePrimitives.EnsureNotReparse(images);
        RuntimePrimitives.EnsureNotReparse(iconDirectory);
        RuntimePrimitives.EnsureNotReparse(Path.Combine(root, "features.db"));

        var existing = new Dictionary<string, List<Existing>>(StringComparer.Ordinal);
        var sentImages = new SentImageMatch(root);
        var gifContents = new GifContentMatch(root, token);
        var occupied = new HashSet<string>(FileNames);
        var cached = ReadVerifiedKeys(root, token);
        var refreshed = new List<(string Name, string Key, string Revision)>();
        if (Directory.Exists(images))
        {
            foreach (var file in RuntimePrimitives.DirectoryEntries(images, token).OrderBy(file => file.Name, FileNames))
            {
                token.ThrowIfCancellationRequested();
                occupied.Add(file.Name);
                if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                var path = Path.Combine(images, file.Name);
                bool known = cached.TryGetValue(file.Name, out var receipt);
                if (known && file.Revision is not null && file.Revision == receipt.Revision)
                {
                    Remember(receipt.Key, path, file.Revision);
                    continue;
                }
                using var source = File.OpenRead(path);
                var revision = RuntimePrimitives.Revision(source.SafeFileHandle);
                var key = known && revision == receipt.Revision ? receipt.Key : ResourceIdentityV1.TryRead(source, token);
                if (key is not null)
                {
                    Remember(key, path, revision);
                    // Bind legacy hints and same-size/time replacements to the file actually read.
                    if (known && revision != receipt.Revision && receipt.Size == source.Length &&
                        receipt.Modified == Modified(source) && !IsApng(source))
                        refreshed.Add((file.Name, key, revision));
                }
                else if (LooksLikePng(source) && !IsApng(source))
                    return null; // Don't duplicate a PNG the legacy codec might identify.
            }
        }

        // Initial empty schemas are durable: a rejected import can't leave an
        // empty DB file that prevents the read-only gallery from opening.
        Directory.CreateDirectory(images);
        using var db = LibraryDatabases.TryOpen(root, recent: false, token, out _);
        if (db is null) return null;
        InboxLibraryImport.EnsureFolders(root);
        foreach (var item in refreshed)
            db.Execute("UPDATE image_features SET sync_key = ?, sync_key_revision = ? WHERE image_path = ?",
                token, item.Key, item.Revision, item.Name);
        foreach (var row in db.Read("SELECT image_path FROM image_features", 1, token)) occupied.Add(Name(row[0]));
        var savedGroups = db.Read("SELECT name, icon_path, sort_order FROM category.categories ORDER BY sort_order, id", 3, token);
        var savedByName = savedGroups.ToLookup(row => row[0], StringComparer.Ordinal);
        var relations = db.Read("SELECT category_name, image_path FROM category.category_images", 2, token);
        var savedMembers = new HashSet<(string? Category, string? Path)>();
        foreach (var row in relations)
        {
            occupied.Add(Name(row[1]));
            savedMembers.Add((row[0], row[1]));
        }

        var groups = new List<(string Name, string? Icon, List<string> Members)>();
        PopulateCategories(root, ReadObject(root, "category_icons.json"), groups, savedGroups, relations, token);
        var categories = groups.Where(group => !Reserved(group.Name)).Select(group =>
            new Group(group.Name, group.Icon, new(group.Members.Where(member => member.Length != 0), FileNames))).ToList();
        var categoryMap = categories.ToDictionary(group => group.Name, StringComparer.Ordinal);
        var references = new Dictionary<int, string>();
        var orders = db.Read("SELECT image_path, sort_order FROM gallery_order.item_orders ORDER BY sort_order", 2, token);
        foreach (var row in orders) occupied.Add(Name(row[0]));
        var order = ApplyOrder(root, token, orders, out _).Select(file => file.Name).ToList();
        long nextOrder = plan.Promote || orders.Count == 0 ? 0 : ParseInt(orders[orders.Count - 1][1] ?? "-1") + 1;
        if (!plan.Promote && orders.Count == 0)
            foreach (var name in order)
                db.Execute("INSERT INTO gallery_order.item_orders VALUES (?, ?)", token, name, nextOrder++);
        var metadata = ReadObject(root, "metadata.json");
        var keywordsByPath = new Dictionary<string, string>(FileNames);
        foreach (var entry in metadata) keywordsByPath[Name(entry.Key)] = Text(entry.Value) ?? "";
        var keywordsDb = db.Read("SELECT image_path, keywords FROM meta.image_metadata", 2, token)
            .Where(row => row[0] is not null).ToLookup(row => Name(row[0]), FileNames);
        foreach (var aliases in keywordsDb)
        {
            occupied.Add(aliases.Key);
            keywordsByPath[aliases.Key] = aliases.Last()[1] ?? "";
        }
        var pendingKeywords = new HashSet<string>(FileNames);
        var files = new List<string>();
        var buffer = new byte[128 * 1024];
        int added = 0, duplicates = 0;
        var promoted = new List<string>();
        var needsIcon = new HashSet<string>(StringComparer.Ordinal);
        string phase = plan.Promote ? "import" : "exchange";
        bool committed = false, cancelled = false;
        // Imported files are never interrupted halfway through filesystem +
        // index publication. A cancel on local batches takes effect between
        // items; v1 ZIP remains an all-or-nothing operation.
        var persist = plan.Promote ? CancellationToken.None : token;
        try
        {
            foreach (var category in plan.Categories)
            {
                persist.ThrowIfCancellationRequested();
                string name = category.Name;
                int reference = category.Ref;
                if (Reserved(name)) continue;
                references.Add(reference, name);
                if (!categoryMap.TryGetValue(name, out var group))
                {
                    group = new(name, null, new(FileNames));
                    categoryMap.Add(name, group);
                    categories.Add(group);
                }
                if (ValidIcon(group.Icon, root)) continue;
                if (plan.Promote) needsIcon.Add(group.Name);
                var value = category.Icon?.Text;
                if (category.Icon is { Attachment: { } asset, AttachmentName: { } fileName })
                {
                    value = "category_icons/" + fileName;
                    Directory.CreateDirectory(iconDirectory);
                    var destination = Path.Combine(iconDirectory, fileName);
                    if (File.Exists(destination))
                    {
                        // The name is content-addressed; don't reuse a stale or redirected file.
                        RuntimePrimitives.EnsureNotReparse(destination);
                        using var current = File.OpenRead(destination);
                        using var sha = System.Security.Cryptography.SHA256.Create();
                        if (!BitConverter.ToString(sha.ComputeHash(current)).Replace("-", "")
                            .Equals(Path.GetFileNameWithoutExtension(fileName), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("本地图标附件校验失败");
                    }
                    else CopyAsset(asset, destination);
                }
                if (value is not null)
                {
                    var updated = group with { Icon = value };
                    categories[categories.IndexOf(group)] = updated;
                    categoryMap[name] = updated;
                }
            }

            for (int i = 0; i < plan.Resources.Length; i++)
            {
                if (plan.Promote && token.IsCancellationRequested) { cancelled = true; break; }
                persist.ThrowIfCancellationRequested();
                var item = plan.Resources[i];
                progress?.Report(new(phase, i, plan.Resources.Length, plan.Promote ? null : $"正在导入表情: {item.Name}"));
                if (plan.Promote && token.IsCancellationRequested) { cancelled = true; break; }
                string name;
                if (FindDuplicate(item) is { } duplicate)
                {
                    name = Path.GetFileName(duplicate.Path);
                    duplicates++;
                }
                else
                {
                    name = item.Name;
                    for (int suffix = 1; !occupied.Add(name); suffix++)
                        name = $"{Path.GetFileNameWithoutExtension(item.Name)}_{suffix}{Path.GetExtension(item.Name)}";
                    var destination = Path.Combine(images, name);
                    CopyAsset(item.Asset, destination);
                    using var saved = File.OpenRead(destination);
                    var entry = LibraryImportIndex.Inspect(saved, persist, item.Md5);
                    db.Execute("INSERT INTO image_features(image_path, md5, quality_score, sync_key, file_size, mtime_ns, sync_key_revision) VALUES (?, ?, ?, ?, ?, ?, ?)",
                        persist, name, item.Md5, item.Quality, item.SyncKey, entry.Size, entry.Modified, entry.Revision);
                    if (!plan.Promote)
                        db.Execute("INSERT INTO gallery_order.item_orders VALUES (?, ?)", persist, name, nextOrder++);
                    LibraryImportIndex.Record(db, name, entry, persist);
                    Remember(item.SyncKey, destination, entry.Revision);
                    order.Add(name);
                    added++;
                }
                if (item.Keywords.Length > 0 || !keywordsByPath.ContainsKey(name))
                {
                    string labels = string.Join(" ", Words(keywordsByPath.GetValueOrDefault(name) ?? "").Union(item.Keywords, StringComparer.Ordinal));
                    pendingKeywords.Add(name);
                    keywordsByPath[name] = labels;
                    metadata[name] = JsonSerializer.SerializeToElement(labels);
                }
                if (plan.Promote) promoted.Add(name);
                foreach (var reference in item.Categories)
                {
                    if (!references.TryGetValue(reference, out var category)) continue;
                    var group = categoryMap[category];
                    group.Members.Add(name);
                    if (needsIcon.Remove(category))
                    {
                        var updated = group with { Icon = name };
                        categories[categories.IndexOf(group)] = updated;
                        categoryMap[category] = updated;
                    }
                }
            }
            if (cancelled && added + duplicates == 0)
                return new(Warnings: [], Cancelled: 1);
            // Multiple resources can contribute keywords to the same original.
            foreach (var name in pendingKeywords)
            {
                var labels = keywordsByPath[name];
                if (!keywordsDb.Contains(name))
                    db.Execute("INSERT INTO meta.image_metadata(image_path, tags, keywords) VALUES (?, '', ?)", persist, name, labels);
                else
                    foreach (var row in keywordsDb[name])
                        if (row[1] != labels)
                            db.Execute("UPDATE meta.image_metadata SET keywords = ? WHERE image_path = ?", persist, labels, row[0]);
            }
            // Seed old JSON-only membership, then retain the DB's category row
            // IDs and add relations idempotently.
            for (int i = 0; i < categories.Count; i++)
            {
                var group = categories[i];
                var previous = savedByName[group.Name].FirstOrDefault();
                if (previous is null)
                    db.Execute("INSERT OR IGNORE INTO category.categories(name, icon_path, sort_order) VALUES (?, ?, ?)", persist, group.Name, group.Icon, i);
                else if (previous[1] != group.Icon || previous[2] != i.ToString(CultureInfo.InvariantCulture))
                    db.Execute("UPDATE category.categories SET icon_path = ?, sort_order = ? WHERE name = ?", persist, group.Icon, i, group.Name);
                foreach (var member in group.Members)
                    if (!savedMembers.Contains((group.Name, member)))
                        db.Execute("INSERT OR IGNORE INTO category.category_images VALUES (?, ?)", persist, group.Name, member);
            }
            if (plan.Promote)
            {
                order = promoted.Concat(order).Distinct(FileNames).ToList();
                SavePromotedOrder(db, orders, order, persist);
            }
            LibraryEdits.Commit(db, root, persist, ("metadata.json", metadata), ("order.json", order),
                ("category_icons.json", categories.Where(group => group.Icon is not null).ToDictionary(group => group.Name, group => group.Icon)),
                ("categories.json", categories.ToDictionary(group => group.Name, group => group.Members.ToArray())));
            committed = true;
        }
        finally
        {
            if (!committed)
                foreach (var file in files) RuntimePrimitives.DiscardTemporaryFile(file);
        }
        progress?.Report(new(phase, added + duplicates, plan.Resources.Length, plan.Promote ? null : "导入完成"));
        return new(added, duplicates, Cancelled: cancelled ? 1 : 0);

        void Remember(string key, string path, string revision)
        {
            if (!existing.TryGetValue(key, out var candidates)) existing.Add(key, candidates = []);
            if (plan.Promote || candidates.Count == 0)
                candidates.Add(new(path, revision));
        }

        Existing? FindDuplicate(IngestResource item)
        {
            using var prepared = plan.Promote ? item.Asset.Open() : null;
            var match = Find(item.SyncKey, prepared);
            if (match is null && plan.Promote && item.SyncKey.StartsWith("f:", StringComparison.Ordinal) &&
                gifContents.Find(prepared!, existing.Where(pair => pair.Key.StartsWith("f:", StringComparison.Ordinal))
                    .SelectMany(pair => pair.Value).Select(candidate => (candidate.Path, candidate.Revision)), persist) is { } gifOriginal)
                match = existing.Values.SelectMany(candidates => candidates).First(candidate => FileNames.Equals(candidate.Path, gifOriginal));
            if (match is null && plan.Promote && sentImages.Find(item.SyncKey, prepared!,
                existing.Where(pair => pair.Key.StartsWith("p:", StringComparison.Ordinal)).SelectMany(pair => pair.Value)
                    .Select(candidate => (candidate.Path, candidate.Revision)), persist) is { } sentOriginal)
                match = existing.Values.SelectMany(candidates => candidates).First(candidate => FileNames.Equals(candidate.Path, sentOriginal));
            if (match is not null || !plan.Promote || item.UnscaledSource is not { } source || !File.Exists(source.Path)) return match;
            // Failed/deferred or sync-protected migrations may still have the exact original in the live library.
            using var original = File.OpenRead(source.Path);
            if (RuntimePrimitives.Revision(original.SafeFileHandle) != source.Revision) return null;
            var key = ResourceIdentityV1.TryRead(original, persist);
            return key is not null && key != item.SyncKey ? Find(key, original) : null;

            Existing? Find(string key, Stream? contents)
            {
                if (!existing.TryGetValue(key, out var candidates)) return null;
                foreach (var candidate in candidates)
                {
                    using var current = File.Open(candidate.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (RuntimePrimitives.Revision(current.SafeFileHandle) != candidate.Revision)
                        throw new IOException("导入时图库图片已变化");
                    if (contents is null || LibraryContentMatch.Exact(current, contents, key, persist)) return candidate;
                }
                return null;
            }
        }

        void CopyAsset(IngestAsset asset, string destination)
        {
            var temp = Path.Combine(Path.GetDirectoryName(destination)!, $".asset-{Guid.NewGuid():N}.part");
            try
            {
                using (var source = asset.Open())
                using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    uint crc = Crc32.Start;
                    long size = 0;
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        persist.ThrowIfCancellationRequested();
                        size += count;
                        if (size > asset.Length) throw new InvalidDataException("资源长度已变化");
                        crc = Crc32.Update(crc, buffer.AsSpan(0, count));
                        target.Write(buffer, 0, count);
                    }
                    if (size != asset.Length || Crc32.Finish(crc) != asset.Crc) throw new InvalidDataException("资源校验失败");
                    target.Flush(flushToDisk: true);
                }
                if (!RuntimePrimitives.CommitFile(temp, destination, overwrite: false, persist))
                    throw new IOException("目标文件已存在");
                files.Add(destination);
            }
            finally { RuntimePrimitives.DiscardTemporaryFile(temp); }
        }
    }

    private static void SavePromotedOrder(WindowsSqlite db, List<string?[]> saved, List<string> order, CancellationToken token)
    {
        // Moving existing items to the front leaves a suffix at the same positions.
        int end = order.Count;
        if (saved.Count == order.Count)
        {
            end = 0;
            for (int i = 0; i < order.Count; i++)
            {
                if (saved[i][1] != i.ToString(CultureInfo.InvariantCulture)) { end = order.Count; break; }
                if (saved[i][0] != order[i]) end = i + 1;
            }
            if (end == 0) return;
        }
        if (end == order.Count) db.Execute("DELETE FROM gallery_order.item_orders", token);
        else db.Execute("DELETE FROM gallery_order.item_orders WHERE CAST(sort_order AS INTEGER) < ?", token, end);
        for (int i = 0; i < end; i++)
            db.Execute("INSERT INTO gallery_order.item_orders VALUES (?, ?)", token, order[i], i);
    }

    private const string KeyFormat = "^[pf]:[0-9a-f]{32}$";
    private static long Modified(FileStream stream) =>
        checked((RuntimePrimitives.LastWriteTimeUtc(stream.SafeFileHandle).Ticks - RuntimePrimitives.UnixEpoch.Ticks) * 100);
    internal readonly record struct KeyReceipt(string Key, long Size, long Modified, string? Revision);
    internal static Dictionary<string, KeyReceipt> ReadVerifiedKeys(string root, CancellationToken token)
    {
        var receipts = new Dictionary<string, KeyReceipt>(FileNames);
        try
        {
            using var db = WindowsSqlite.OpenIfPresent(Path.Combine(root, "features.db"));
            if (db is null) return receipts;
            string revision = db.Read("PRAGMA table_info(image_features)", 2, token)
                .Any(column => column[1] == "sync_key_revision") ? "sync_key_revision" : "NULL";
            foreach (var row in db.Read($"SELECT image_path, sync_key, file_size, mtime_ns, {revision} FROM image_features WHERE sync_key IS NOT NULL", 5, token))
                if (row[0] is { } name && row[1] is { } key && System.Text.RegularExpressions.Regex.IsMatch(key, KeyFormat) &&
                    long.TryParse(row[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size) &&
                    long.TryParse(row[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long modified))
                    receipts[name] = new(key, size, modified, row[4]);
        }
        catch (LibrarySqliteException) { } // Older feature DBs have no receipt columns.
        return receipts;
    }

    private static long ParseInt(string? text) => long.Parse(text!, NumberStyles.Integer, CultureInfo.InvariantCulture);
    internal static IEnumerable<string> Words(string value) => value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    private static bool ValidIcon(string? icon, string root) => !string.IsNullOrWhiteSpace(icon) &&
        (!IsIconImage(icon!) || IconPath(root, icon!) is { } path && MediaThumbnail.Load(path, 64) is not null);
    internal static bool ValidName(string name) => name.Length is > 0 and <= 200 && !name.EndsWith(".", StringComparison.Ordinal) &&
        !name.EndsWith(" ", StringComparison.Ordinal) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static bool LooksLikePng(Stream stream)
    {
        stream.Position = 0;
        var bytes = new byte[8];
        return stream.Read(bytes, 0, bytes.Length) == 8 &&
            bytes.AsSpan().SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
    }
    private static bool IsApng(Stream stream)
    {
        stream.Position = 0;
        return ApngDecoder.HasAnimationControl(stream);
    }
}
