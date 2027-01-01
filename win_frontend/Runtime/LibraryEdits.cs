using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using static SuzuEmojy.Windows.LibrarySnapshotReader;

namespace SuzuEmojy.Windows;

// Legacy DBs stay independently readable; writes that touch two indexes never
// pretend to be one SQLite transaction. Each action below owns a single DB.
internal static class LibraryEdits
{
    private static readonly StringComparer FileNames = LibraryImagePaths.Comparer;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static bool Handles(LibraryCommand command) => command is
        CategoryCreation or CategoryRename or CategoryIconEdit or CategoryRemoval or BatchCategoryRemoval or
        MembershipEdit or KeywordEdit or ImageOrderEdit or CategoryOrderEdit or RecentUse;

    internal static LibraryResult Run(string data, LibraryCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(data);
        IndexEditRecovery.Recover(root);
        string[] names = command.Paths is { Length: > 0 } paths
            ? LibraryImagePaths.Validate(RuntimePrimitives.ExistingPath(Path.Combine(root, "images")), paths, token)
                .Select(path => Path.GetFileName(path)!).ToArray()
            : [];
        Directory.CreateDirectory(root);
        int changed = 0;
        switch (command)
        {
            case KeywordEdit keywords:
                EditTags(root, keywords, names, token);
                break;
            case ImageOrderEdit order:
                EditOrder(root, order, names, token);
                break;
            case RecentUse use:
                if (names.Length != 1 || use.HistoryLimit is < 0 or > LibrarySnapshot.MaxRecentLimit) throw new ArgumentException("无效的最近使用记录");
                return new RecentResult(AddRecent(root, names[0], use.HistoryLimit, token));
            default:
                changed = EditCategories(root, command, names, token);
                break;
        }
        return new(changed);
    }

    internal const string CreateCategories = "CREATE TABLE IF NOT EXISTS categories (id INTEGER PRIMARY KEY AUTOINCREMENT, " +
        "name TEXT UNIQUE NOT NULL, icon_path TEXT, sort_order INTEGER DEFAULT 0)";
    internal const string CreateMembership = "CREATE TABLE IF NOT EXISTS category_images (category_name TEXT, image_path TEXT, " +
        "PRIMARY KEY(category_name, image_path))";
    internal const string CreateMetadata = "CREATE TABLE IF NOT EXISTS image_metadata (image_path TEXT PRIMARY KEY, tags TEXT, keywords TEXT, " +
        "created_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP)";
    internal const string CreateOrder = "CREATE TABLE IF NOT EXISTS item_orders (image_path TEXT PRIMARY KEY, sort_order INTEGER NOT NULL)";

    internal static WindowsSqlite Open(string root, string dbName, CancellationToken token, params string[] schema)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(root, dbName);
        RuntimePrimitives.EnsureNotReparse(path);
        bool initialize = !File.Exists(path);
        var db = WindowsSqlite.OpenForWrite(path);
        try
        {
            // A canceled or rejected first edit must not leave an empty DB that a
            // read-only snapshot mistakes for a ready-to-use index.
            var opening = initialize ? CancellationToken.None : token;
            db.Execute("BEGIN IMMEDIATE", opening);
            foreach (var sql in schema) db.Execute(sql, opening);
            if (initialize)
            {
                db.Execute("COMMIT", opening);
                db.Execute("BEGIN IMMEDIATE", token);
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private sealed record CategoryRow(string Name, string? Icon, List<string> Members);

    private static int EditCategories(string root, LibraryCommand request, string[] names, CancellationToken token)
    {
        using var db = Open(root, "categories.db", token, CreateCategories, CreateMembership);
        // The old service also removes these virtual views from historical DBs.
        const string reserved = " IN ('全部表情', '未分类', '新建分类')";
        db.Execute("DELETE FROM categories WHERE name" + reserved, token);
        db.Execute("DELETE FROM category_images WHERE category_name" + reserved, token);

        var icons = ReadObject(root, "category_icons.json");
        var rows = db.Read("SELECT name, icon_path FROM categories ORDER BY sort_order, id", 2, token)
            .Select(row => new CategoryRow(row[0]!, string.IsNullOrEmpty(row[1]) ? Text(icons.GetValueOrDefault(row[0]!)) : row[1], [])).ToList();
        if (rows.Count == 0)
        {
            foreach (var pair in ReadObject(root, "categories.json"))
            {
                if (Reserved(pair.Key)) continue;
                var icon = Text(icons.GetValueOrDefault(pair.Key));
                var members = pair.Value.ValueKind == JsonValueKind.Array
                    ? pair.Value.EnumerateArray().Select(x => Name(Text(x))).Where(x => x.Length != 0).Distinct(FileNames).ToList()
                    : new List<string>();
                db.Execute("INSERT INTO categories(name, icon_path, sort_order) VALUES (?, ?, ?)", token, pair.Key, icon, rows.Count);
                foreach (var name in members)
                    db.Execute("INSERT OR IGNORE INTO category_images VALUES (?, ?)", token, pair.Key, name);
                rows.Add(new(pair.Key, icon, members));
            }
        }
        else
        {
            var lookup = rows.ToDictionary(row => row.Name, StringComparer.Ordinal);
            foreach (var (group, path) in db.ReadPairs("SELECT category_name, image_path FROM category_images ORDER BY category_name, image_path", token))
                if (path is not null && lookup.TryGetValue(group, out var match))
                    match.Members.Add(path);
        }

        CategoryRow? Find(string? name) => rows.Find(row => row.Name == name);
        CategoryRow Require(string? name) => Find(name) ?? throw new ArgumentException("分组不存在");
        void Remove(CategoryRow removed)
        {
            db.Execute("DELETE FROM category_images WHERE category_name = ?", token, removed.Name);
            db.Execute("DELETE FROM categories WHERE name = ?", token, removed.Name);
            rows.Remove(removed);
        }
        string ValidateName(string input, bool creating)
        {
            var name = input.Trim();
            if (name.Length == 0 || Reserved(name) || Find(name) is not null ||
                creating && (name is "全部" or "最近" || name.Equals("all", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("分组已存在或名称不合法");
            return name;
        }

        int changed = 0;
        switch (request)
        {
            case CategoryCreation create:
                var created = ValidateName(create.Name, creating: true);
                db.Execute("INSERT INTO categories(name, sort_order) VALUES (?, ?)", token, created, rows.Count);
                rows.Add(new(created, null, []));
                break;
            case CategoryRename rename:
                var replacement = ValidateName(rename.NewName, creating: false);
                var row = Require(rename.OldName);
                db.Execute("UPDATE categories SET name = ? WHERE name = ?", token, replacement, row.Name);
                db.Execute("UPDATE category_images SET category_name = ? WHERE category_name = ?", token, replacement, row.Name);
                rows[rows.IndexOf(row)] = row with { Name = replacement };
                break;
            case CategoryOrderEdit folders:
                var order = folders.Names;
                if (order.Length != rows.Count || order.Distinct(StringComparer.Ordinal).Count() != rows.Count)
                    throw new ArgumentException("分组已经变化");
                rows = order.Select(name => Find(name) ?? throw new ArgumentException("分组已经变化")).ToList();
                break;
            case CategoryIconEdit change:
                var target = Require(change.Name);
                var icon = names.FirstOrDefault() ?? change.Emoji;
                db.Execute("UPDATE categories SET icon_path = ? WHERE name = ?", token, icon, target.Name);
                rows[rows.IndexOf(target)] = target with { Icon = icon };
                break;
            case CategoryRemoval single:
                if (Find(single.Name) is { } existing) Remove(existing);
                break;
            case BatchCategoryRemoval batch:
                var removedRows = batch.Names.Distinct(StringComparer.Ordinal).Select(Require).ToArray();
                foreach (var removed in removedRows) Remove(removed);
                changed = removedRows.Length;
                break;
            case MembershipEdit edit:
                var source = edit.From is null ? null : Require(edit.From);
                var destination = edit.To is null ? null : Require(edit.To);
                var selected = new HashSet<string>(names, FileNames);
                var affected = new HashSet<string>(FileNames);
                if (source is not null)
                {
                    source.Members.RemoveAll(member =>
                    {
                        var name = Name(member);
                        if (!selected.Contains(name)) return false;
                        db.Execute("DELETE FROM category_images WHERE category_name = ? AND image_path = ?", token, source.Name, member);
                        affected.Add(name);
                        return true;
                    });
                }
                if (destination is not null)
                {
                    selected.ExceptWith(destination.Members.Select(Name));
                    foreach (var member in names)
                    {
                        if (!selected.Contains(member)) continue;
                        db.Execute("INSERT OR IGNORE INTO category_images VALUES (?, ?)", token, destination.Name, member);
                        destination.Members.Add(member);
                        affected.Add(member);
                    }
                }
                changed = affected.Count;
                break;
            default:
                throw new ArgumentException("Unsupported operation");
        }

        for (int i = 0; i < rows.Count; i++)
            db.Execute("UPDATE categories SET sort_order = ? WHERE name = ? AND sort_order IS NOT ?", token, i, rows[i].Name, i);
        IndexEditRecovery.Commit(db, root, "categories.db", token,
            ("category_icons.json", rows.Where(row => row.Icon is not null)
                .ToDictionary(row => row.Name, row => row.Icon, StringComparer.Ordinal)),
            ("categories.json", rows.ToDictionary(row => row.Name,
                row => row.Members.Select(Name).Where(x => x.Length > 0).Distinct(FileNames).ToArray(), StringComparer.Ordinal)));
        return changed;
    }

    private static void EditTags(string root, KeywordEdit request, string[] names, CancellationToken token)
    {
        using var db = Open(root, "metadata.db", token, CreateMetadata);
        var mirror = ReadObject(root, "metadata.json");
        // Legacy absolute paths and case aliases must use the same filename comparison as snapshots.
        var selected = new HashSet<string>(names, FileNames);
        bool Selected(string path) => selected.Contains(Name(path));
        var legacy = mirror.Where(pair => Selected(pair.Key)).ToLookup(pair => Name(pair.Key), FileNames);
        var records = db.ReadPairs("SELECT image_path, keywords FROM image_metadata", token, Selected)
            .ToLookup(row => Name(row.Key), FileNames);
        var tags = Tags(request.Text).ToArray();
        bool changed = false;
        foreach (var name in names)
        {
            var existing = records[name].LastOrDefault();
            var previous = existing.Key is not null ? existing.Value ?? "" : LegacyTag(legacy[name].LastOrDefault().Value);
            var updated = request.Change switch
            {
                KeywordChange.Add => string.Join(" ", Tags(previous).Union(tags, StringComparer.Ordinal)),
                KeywordChange.Remove => string.Join(" ", Tags(previous).Except(tags, StringComparer.Ordinal)),
                KeywordChange.Replace => request.Text,
                _ => throw new ArgumentOutOfRangeException(nameof(request.Change))
            };
            if (existing.Key is not null && records[name].All(row => row.Value == updated) &&
                legacy[name].Count() == 1 && mirror.TryGetValue(name, out var value) && Text(value) == updated)
                continue;

            changed = true;
            foreach (var entry in legacy[name]) mirror.Remove(entry.Key);
            mirror[name] = JsonSerializer.SerializeToElement(updated);
            if (existing.Key is null)
                db.Execute("INSERT INTO image_metadata(image_path, keywords) VALUES (?, ?)", token, name, updated);
            else
                foreach (var row in records[name]) // Update old case/absolute aliases without replacing other columns.
                    if (row.Value != updated)
                        db.Execute("UPDATE image_metadata SET keywords = ? WHERE image_path = ?", token, updated, row.Key);
        }
        if (changed) IndexEditRecovery.Commit(db, root, "metadata.db", token, ("metadata.json", mirror));
    }

    private static IEnumerable<string> Tags(string value) =>
        value.Split([' '], StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal);

    private static string LegacyTag(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        JsonValueKind.Null => "None",
        JsonValueKind.Undefined => "",
        _ => value.GetRawText()
    };

    private static void EditOrder(string root, ImageOrderEdit command, string[] names, CancellationToken token)
    {
        using var db = Open(root, "order.db", token, CreateOrder);
        var saved = db.Read("SELECT image_path, sort_order FROM item_orders ORDER BY sort_order", 2, token);
        var current = ApplyOrder(root, token, saved, out _).Select(item => item.Name).ToArray();
        var known = new HashSet<string>(current, FileNames);
        var selected = new HashSet<string>(names, FileNames);
        if (!selected.IsSubsetOf(known)) throw new ArgumentException("图片不存在或不在当前图库");
        var ordered = command switch
        {
            ImageOrderEdit.Anchor anchor when names.Length == 2 =>
                LibraryOrder.MoveAnchor(current, names[0], names[1], anchor.After, name => name, FileNames),
            ImageOrderEdit.Edge edge => LibraryOrder.MoveToEdge(current, selected, edge.Front, name => name),
            ImageOrderEdit.Subset => LibraryOrder.ApplySubset(current, names, selected, name => name),
            _ => throw new ArgumentException("无效的排序目标")
        };
        // If the full order already satisfies the move, do not rewrite its index or mirror.
        if (command is not ImageOrderEdit.Subset && ordered.SequenceEqual(current, FileNames))
            return;
        SaveOrder(db, saved, ordered, token);
        IndexEditRecovery.Commit(db, root, "order.db", token, ("order.json", ordered));
    }

    internal static void SaveOrder(WindowsSqlite db, List<string?[]> saved, IReadOnlyList<string> order,
        CancellationToken token, bool attached = false)
    {
        var table = attached ? "gallery_order.item_orders" : "item_orders";
        // Only a dense index has one saved row per slot. A legacy or incomplete
        // index still needs a full rewrite to remove stale paths and close gaps.
        var changed = new List<int>();
        bool rebuild = saved.Count != order.Count;
        for (int i = 0; !rebuild && i < order.Count; i++)
        {
            if (saved[i][1] != i.ToString(CultureInfo.InvariantCulture)) rebuild = true;
            else if (saved[i][0] != order[i]) changed.Add(i);
        }
        if (rebuild || changed.Count == order.Count)
            db.Execute($"DELETE FROM {table}", token);
        else if (changed.Count == 0) return;
        else
            // Only locally generated slot numbers enter the SQL. Delete all
            // moved paths before reinserting so swaps cannot collide.
            db.Execute($"DELETE FROM {table} WHERE CAST(sort_order AS INTEGER) IN ({string.Join(",", changed)})", token);

        var insert = $"INSERT INTO {table}(image_path, sort_order) VALUES (?, ?)";
        foreach (int i in rebuild ? Enumerable.Range(0, order.Count) : changed)
            db.Execute(insert, token, order[i], i);
    }

    private const string RecentSchema = " (id INTEGER PRIMARY KEY AUTOINCREMENT, image_path TEXT UNIQUE NOT NULL, " +
        "updated_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP)";
    private const string RecentSort = " ORDER BY updated_at DESC, id DESC";

    private static string[] AddRecent(string root, string name, int limit, CancellationToken token)
    {
        using var db = Open(root, "recent.db", token, "CREATE TABLE IF NOT EXISTS recent_history" + RecentSchema);
        if (!db.Read("PRAGMA table_info(recent_history)", 2, token).Any(column => column[1] == "updated_at"))
        {
            db.Execute("CREATE TABLE recent_history_native" + RecentSchema, token);
            db.Execute("INSERT OR REPLACE INTO recent_history_native(id, image_path, updated_at) " +
                "SELECT id, image_path, used_at FROM recent_history ORDER BY used_at, id", token);
            db.Execute("DROP TABLE recent_history", token);
            db.Execute("ALTER TABLE recent_history_native RENAME TO recent_history", token);
        }
        var rows = db.Read("SELECT image_path, updated_at FROM recent_history" + RecentSort, 2, token);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(FileNames) { name };
        var result = new List<string>();
        if (limit != 0)
        {
            result.Add(name);
            var images = Path.Combine(root, "images");
            var history = rows.Count != 0 ? rows.Select(row => row[0]) : ReadNames(root, "recent.json");
            foreach (var item in history)
            {
                if (result.Count == limit) break;
                var previous = Name(item);
                if (!IsImageName(previous) || !seen.Add(previous)) continue;
                var path = Path.Combine(images, previous);
                if (!File.Exists(path)) continue;
                result.Add(Path.GetFileName(RuntimePrimitives.ExistingPath(path)));
                kept.Add(item!);
            }
            if (rows.Count == 0)
                foreach (var previous in result.Skip(1).Reverse())
                    db.Execute("INSERT INTO recent_history(image_path, updated_at) VALUES (?, ?)", token,
                        previous, "1970-01-01 00:00:00");
            kept.Add(name);
            db.Execute("INSERT OR IGNORE INTO recent_history(image_path) VALUES (?)", token, name);
            db.Execute("UPDATE recent_history SET updated_at = ? WHERE image_path = ?", token,
                NextRecentTimestamp(DateTime.UtcNow, rows.FirstOrDefault()?[1]), name);
        }
        foreach (var row in rows)
            if (row[0] is { } previous && !kept.Contains(previous))
                db.Execute("DELETE FROM recent_history WHERE image_path = ?", token, previous);
        var order = result.ToArray();
        IndexEditRecovery.Commit(db, root, "recent.db", token, ("recent.json", order));
        return order;
    }

    internal static string NextRecentTimestamp(DateTime utc, string? previous)
    {
        const string format = "yyyy-MM-dd HH:mm:ss.ffffff";
        const DateTimeStyles styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        // SQLite sorts the persisted microsecond strings, not the underlying 100ns ticks.
        utc = utc.AddTicks(-(utc.Ticks % 10));
        if (DateTime.TryParseExact(previous, format, CultureInfo.InvariantCulture, styles, out var latest) ||
            DateTime.TryParse(previous, CultureInfo.InvariantCulture, styles, out latest))
        {
            latest = latest.AddTicks(-(latest.Ticks % 10));
            if (latest >= utc && latest.Ticks <= DateTime.MaxValue.Ticks - 10)
                utc = latest.AddTicks(10);
        }
        return utc.ToString(format, CultureInfo.InvariantCulture);
    }

    // Prepare every mirror before publication. Publish before committing the DB
    // so an empty SQLite table cannot fall back to an old, just-deleted JSON list.
    internal static void Commit(WindowsSqlite db, string root, CancellationToken token,
        params (string Name, object Data)[] mirrors)
    {
        var staged = new List<(string Temp, string Target, string? Backup)>();
        int published = 0;
        bool committed = false;
        try
        {
            foreach (var mirror in mirrors)
            {
                token.ThrowIfCancellationRequested();
                var temp = Path.Combine(root, $".index-{Guid.NewGuid():N}.tmp");
                var target = Path.Combine(root, mirror.Name);
                RuntimePrimitives.EnsureNotReparse(target);
                var backup = File.Exists(target) ? Path.Combine(root, $".index-{Guid.NewGuid():N}.bak") : null;
                staged.Add((temp, target, backup));
                using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
                JsonSerializer.Serialize(file, mirror.Data, Json);
                file.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            foreach (var item in staged)
            {
                if (item.Backup is { } backup) File.Copy(item.Target, backup);
                if (!RuntimePrimitives.CommitFile(item.Temp, item.Target, overwrite: item.Backup is not null, CancellationToken.None))
                    throw new IOException("图库索引已被其他程序修改。");
                published++;
            }
            db.Execute("COMMIT", CancellationToken.None);
            committed = true;
        }
        finally
        {
            for (int i = staged.Count - 1; i >= 0; i--)
            {
                var item = staged[i];
                RuntimePrimitives.DiscardTemporaryFile(item.Temp);
                if (!committed && i < published)
                {
                    try
                    {
                        if (item.Backup is { } backup)
                            RuntimePrimitives.CommitFile(backup, item.Target, overwrite: true, CancellationToken.None);
                        else File.Delete(item.Target);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Trace.TraceWarning("Could not restore index mirror {0}; backup: {1}. {2}",
                            item.Target, item.Backup, e.Message);
                        continue;
                    }
                }
                if (item.Backup is { } abandoned) RuntimePrimitives.DiscardTemporaryFile(abandoned);
            }
        }
    }
}
