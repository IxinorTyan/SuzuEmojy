using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SuzuEmojy.Windows;

internal static class LibrarySnapshotReader
{
    private static readonly StringComparer FileNames = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> PictureFormats = new(FileNames) { ".png", ".apng", ".jpg", ".jpeg", ".gif", ".webp", ".webm", ".tgs" };
    internal static bool IsImageName(string name) => PictureFormats.Contains(Extension(name));
    private static readonly HashSet<string> AnimatedFormats = new(FileNames) { ".gif", ".apng", ".webp" };
    private static readonly HashSet<string> IconFormats = new(FileNames) { ".png", ".gif", ".jpg", ".jpeg", ".webp", ".bmp" };
    internal static bool IsIconImage(string name) => IconFormats.Contains(Extension(name));
    internal static bool Reserved(string name) => name is "全部表情" or "未分类" or "新建分类";

    internal static LibrarySnapshot Read(string data, CancellationToken token)
    {
        var root = Path.GetFullPath(data);
        if (Directory.Exists(root)) root = RuntimePrimitives.ExistingPath(root);
        var groups = new List<(string Name, string? Icon, List<string> Members)>();
        ReadCategories(root, ReadObject(root, "category_icons.json"), groups, token);
        var images = ReadImages(root, groups, token, out var byName);
        var categories = new List<Category>();
        foreach (var group in groups)
        {
            if (Reserved(group.Name)) continue;
            string? icon = group.Icon;
            string? iconPath = null;
            if (icon is not null && IconFormats.Contains(Extension(icon)))
            {
                iconPath = IconPath(root, icon);
                icon = null;
            }
            categories.Add(new(group.Name, icon, iconPath));
        }

        return new(ReadObject(root, "config.json"), LibraryPalettes.Create(), categories.ToArray(),
            images, ReadRecent(root, byName, token), ReadWallpaper(root));
    }

    internal static Sticker[] ReadImages(string root, List<(string Name, string? Icon, List<string> Members)> groups,
        CancellationToken token, out Dictionary<string, (string Path, string Name)> byName)
    {
        var paths = OrderedImages(root, token, out byName);
        var membership = new Dictionary<string, List<string>>(Math.Min(byName.Count, groups.Sum(g => g.Members.Count)), FileNames);
        foreach (var group in groups)
        {
            if (Reserved(group.Name)) continue;
            foreach (var name in group.Members)
            {
                if (!byName.ContainsKey(name)) continue;
                if (!membership.TryGetValue(name, out var list)) membership.Add(name, list = new());
                // Each group is visited once, so duplicate links repeat the last group.
                if (list.Count == 0 || list[list.Count - 1] != group.Name) list.Add(group.Name);
            }
        }

        var keywords = ReadKeywords(root, byName, token);
        var stickers = new Sticker[paths.Count];
        for (int i = 0; i < paths.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var file = paths[i];
            stickers[i] = new(file.Path, file.Name, keywords.GetValueOrDefault(file.Name) ?? "",
                membership.TryGetValue(file.Name, out var list) ? list.ToArray() : [],
                AnimatedFormats.Contains(Path.GetExtension(file.Name)));
        }
        return stickers;
    }

    private static Dictionary<string, string> ReadKeywords(string root,
        Dictionary<string, (string Path, string Name)> byName, CancellationToken token)
    {
        using var db = WindowsSqlite.OpenIfPresent(Path.Combine(root, "metadata.db"));
        var keywords = new Dictionary<string, string>(byName.Count, FileNames);
        if (db is not null)
            foreach (var (path, value) in db.ReadPairs("SELECT image_path, keywords FROM image_metadata", token))
                keywords[Name(path)] = value ?? "";
        // Stale paths and aliases can hide missing images even when the row count matches.
        if (keywords.Count >= byName.Count && byName.Keys.All(keywords.ContainsKey)) return keywords;
        // The last JSON alias wins only for files without a database row.
        foreach (var (path, value) in ReadObject(root, "metadata.json").Reverse())
        {
            var name = Name(path);
            if (!keywords.ContainsKey(name)) keywords.Add(name, Keyword(value));
        }
        return keywords;
    }

    internal static IEnumerable<FileInfo> EnumerateImages(string root, CancellationToken token)
    {
        var directory = Path.Combine(root, "images");
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            if (IsStoredImage(file)) yield return file;
        }
    }

    private static List<(string Path, string Name)> ImagePaths(string root, CancellationToken token, int capacity)
    {
        var directory = Path.GetFullPath(Path.Combine(root, "images"));
        if (!Directory.Exists(directory)) return [];
        var paths = new List<(string Path, string Name)>(capacity);
        if (RuntimePrimitives.TryReadDirectory(directory, token, Add, includeRevision: false)) return paths;
        return EnumerateImages(root, token).Select(file => (file.FullName, file.Name)).ToList();

        void Add(RuntimePrimitives.DirectoryEntry entry)
        {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.Directory) != 0 || !IsImageName(entry.Name)) return;
            var path = Path.Combine(directory, entry.Name);
            if ((entry.Attributes & FileAttributes.ReparsePoint) == 0 || File.Exists(path))
                paths.Add((path, entry.Name));
        }
    }

    internal static List<(string Path, string Name)> ImageFiles(string root, CancellationToken token)
    {
        var paths = ImagePaths(root, token, 0);
        paths.Sort((a, b) => CompareNames(b.Name, a.Name));
        return paths;
    }

    internal static bool HasImages(string root)
    {
        var directory = new DirectoryInfo(Path.Combine(root, "images"));
        return directory.Exists && directory.EnumerateFiles().Any(IsStoredImage);
    }

    private static bool IsStoredImage(FileInfo file) => IsImageName(file.Name) &&
        ((file.Attributes & FileAttributes.ReparsePoint) == 0 || File.Exists(file.FullName));

    internal static List<(string Path, string Name)> OrderedImages(string root, CancellationToken token) =>
        OrderedImages(root, token, out _);

    private static List<(string Path, string Name)> OrderedImages(string root, CancellationToken token,
        out Dictionary<string, (string Path, string Name)> byName)
    {
        const string query = "SELECT image_path FROM item_orders ORDER BY sort_order ASC";
        var order = ReadColumn(root, "order.db", query, token);
        return ApplyOrder(root, token, order, order.Count, out byName);
    }

    internal static List<(string Path, string Name)> ApplyOrder(string root, CancellationToken token, List<string?[]> order,
        out Dictionary<string, (string Path, string Name)> byName) =>
        ApplyOrder(root, token, order.Select(row => row[0]), order.Count, out byName);

    private static List<(string Path, string Name)> ApplyOrder(string root, CancellationToken token,
        IEnumerable<string?> order, int savedCount, out Dictionary<string, (string Path, string Name)> byName)
    {
        var paths = ImagePaths(root, token, savedCount);
        byName = new(paths.Count, FileNames);
        // Match the last entry of the former descending sort for case-only aliases.
        foreach (var item in paths)
            if (!byName.TryGetValue(item.Name, out var previous) || CompareNames(item.Name, previous.Name) < 0)
                byName[item.Name] = item;

        var ordered = new List<(string Path, string Name)>(Math.Min(savedCount, paths.Count));
        var seen = new HashSet<string>(ordered.Capacity, FileNames);
        foreach (var path in savedCount > 0 ? order : ReadNames(root, "order.json"))
            if (byName.TryGetValue(Name(path), out var file) && seen.Add(file.Name)) ordered.Add(file);

        // Only files missing from the saved order use descending Unicode order.
        if (ordered.Count == paths.Count) return ordered;
        if (ordered.Count != 0) paths.RemoveAll(file => seen.Contains(file.Name));
        paths.Sort((a, b) => CompareNames(b.Name, a.Name));
        paths.AddRange(ordered);
        return paths;
    }

    internal static void ReadCategories(string root, Dictionary<string, JsonElement> icons,
        List<(string Name, string? Icon, List<string> Members)> groups, CancellationToken token, Dictionary<string, string>? rowIds = null)
    {
        using var db = WindowsSqlite.OpenIfPresent(Path.Combine(root, "categories.db"));
        if (db is not null)
        {
            // Consume the links before committing so both tables describe the same revision.
            db.Execute("BEGIN", token);
            var rows = db.Read("SELECT name, icon_path, id FROM categories ORDER BY sort_order ASC, id ASC", 3, token);
            var relations = db.ReadPairs("SELECT category_name, image_path FROM category_images", token);
            PopulateCategories(icons, groups, rows, relations);
            db.Execute("COMMIT", token);
            if (rowIds is not null)
                foreach (var row in rows) rowIds.Add(row[0]!, row[2] ?? "");
            if (rows.Count != 0) return;
        }
        ReadLegacyCategories(root, icons, groups, token);
    }

    internal static void PopulateCategories(Dictionary<string, JsonElement> icons,
        List<(string Name, string? Icon, List<string> Members)> groups, List<string?[]> rows,
        IEnumerable<(string Category, string? Path)> relations)
    {
        var byCategory = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row[0] is not { } name || byCategory.ContainsKey(name)) continue;
            var members = new List<string>();
            byCategory.Add(name, members);
            groups.Add((name, string.IsNullOrEmpty(row[1]) ? Text(icons.GetValueOrDefault(name)) : row[1], members));
        }
        foreach (var (category, path) in relations)
            if (byCategory.TryGetValue(category, out var list)) list.Add(Name(path));
    }

    internal static void ReadLegacyCategories(string root, Dictionary<string, JsonElement> icons,
        List<(string Name, string? Icon, List<string> Members)> groups, CancellationToken token)
    {
        foreach (var (name, members) in ReadObject(root, "categories.json"))
        {
            token.ThrowIfCancellationRequested();
            groups.Add((name, Text(icons.GetValueOrDefault(name)), members.ValueKind == JsonValueKind.Array
                ? members.EnumerateArray().Select(value => Name(Text(value))).ToList() : []));
        }
    }

    private static string[] ReadRecent(string root, Dictionary<string, (string Path, string Name)> byName, CancellationToken token)
    {
        const string query = "SELECT image_path FROM recent_history ORDER BY ";
        List<string?> rows;
        try { rows = ReadColumn(root, "recent.db", query + "updated_at DESC, id DESC", token); }
        catch (LibrarySqliteException)
        {
            // Qt archives may still have used_at. Never run a migration just to display them.
            try { rows = ReadColumn(root, "recent.db", query + "used_at DESC, id DESC", token); }
            catch (LibrarySqliteException) { rows = []; }
        }
        return (rows.Count > 0 ? rows : ReadNames(root, "recent.json"))
            .Select(Name).Distinct(FileNames).Where(byName.ContainsKey).Select(name => byName[name].Name).ToArray();
    }

    private static List<string?> ReadColumn(string root, string name, string query, CancellationToken token)
    {
        using var db = WindowsSqlite.OpenIfPresent(Path.Combine(root, name));
        return db?.ReadColumn(query, token) ?? [];
    }

    internal static Dictionary<string, JsonElement> ReadObject(string root, string name) =>
        ReadJson<Dictionary<string, JsonElement>>(root, name) ?? new(StringComparer.Ordinal);

    internal static IEnumerable<string?> ReadNames(string root, string name) =>
        (ReadJson<JsonElement[]>(root, name) ?? []).Select(Text);

    private static T? ReadJson<T>(string root, string name) where T : class
    {
        try
        {
            using var file = File.Open(Path.Combine(root, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var text = new StreamReader(file); // Includes support for old Windows UTF-8 BOMs.
            return JsonSerializer.Deserialize<T>(text.ReadToEnd());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Keyword(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.True => "True",
        JsonValueKind.Number when value.TryGetDouble(out double number) && number != 0 => value.GetRawText(),
        _ => "",
    };

    internal static string Name(string? path) => path is null ? "" : path.Substring(Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1);

    private static string Extension(string name)
    {
        int index = name.LastIndexOf('.');
        return index > 0 && index < name.Length - 1 ? name.Substring(index) : "";
    }

    internal static string? IconPath(string root, string icon)
    {
        try
        {
            icon = icon.Replace('/', '\\');
            string path = RuntimePrimitives.IsAbsolutePath(icon) ? icon : Path.Combine(root,
                icon.StartsWith("category_icons\\", StringComparison.Ordinal) ? icon : Path.Combine("images", icon));
            return File.Exists(path) ? path : null;
        }
        catch (ArgumentException) { return null; }
    }

    private static WallpaperAsset? ReadWallpaper(string root)
    {
        var appearance = Path.Combine(root, ManagedWallpaper.Folder);
        var path = Path.Combine(appearance, ManagedWallpaper.FileName);
        try
        {
            if ((File.GetAttributes(appearance) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return null;
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new(path, RuntimePrimitives.Revision(file.SafeFileHandle));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // The Python reader sorts by Unicode scalar value, not locale/Windows UTF-16 code units.
    internal static int CompareNames(string a, string b)
    {
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            if (a[i] == b[i]) continue;
            bool upperA = char.IsSurrogatePair(a, i), upperB = char.IsSurrogatePair(b, i);
            if (upperA != upperB) return upperA ? 1 : -1;
            return a[i].CompareTo(b[i]);
        }
        return a.Length.CompareTo(b.Length);
    }
}
