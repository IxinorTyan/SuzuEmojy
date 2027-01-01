using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace SuzuEmojy.Windows;

// Derived, durable lookup data. These tables do not replace any v1 identity,
// original, or legacy JSON mirror. Every selected candidate is still verified.
internal sealed class LibraryImportIndex
{
    internal const string FilesTable = "import_file_identities_v1";
    internal const string SendsTable = "import_sent_identities_v1";
    internal const string AndroidTable = "import_android_identities_v1";
    internal sealed record Entry(string Revision, long Size, long Modified, string Md5, string? GifMd5, long? GifLength, string? IndexedName = null);
    internal sealed record Sent(string SourceRevision, string GifPath, string GifRevision, long Size, long Modified, string Md5, string PixelKey);
    internal sealed record Android(string Revision, int Width, int Height, string? Md5);
    internal readonly Dictionary<string, Entry> Files = new(LibraryImagePaths.Comparer);
    internal readonly Dictionary<string, Sent> Sends = new(LibraryImagePaths.Comparer);
    internal readonly Dictionary<string, Android> Androids = new(LibraryImagePaths.Comparer);

    internal static void EnsureSchema(WindowsSqlite db, CancellationToken token)
    {
        db.Execute($"CREATE TABLE IF NOT EXISTS {FilesTable} (image_path TEXT PRIMARY KEY, revision TEXT NOT NULL, " +
            "file_size INTEGER NOT NULL, mtime_ns INTEGER NOT NULL, md5 TEXT NOT NULL, gif_md5 TEXT, gif_length INTEGER)", token);
        db.Execute($"CREATE INDEX IF NOT EXISTS idx_import_file_md5_v1 ON {FilesTable}(md5)", token);
        db.Execute($"CREATE INDEX IF NOT EXISTS idx_import_gif_md5_v1 ON {FilesTable}(gif_md5)", token);
        db.Execute($"CREATE TABLE IF NOT EXISTS {SendsTable} (image_path TEXT PRIMARY KEY, source_revision TEXT NOT NULL, " +
            "gif_path TEXT NOT NULL, gif_revision TEXT NOT NULL, file_size INTEGER NOT NULL, mtime_ns INTEGER NOT NULL, " +
            "md5 TEXT NOT NULL, pixel_key TEXT NOT NULL)", token);
        db.Execute($"CREATE INDEX IF NOT EXISTS idx_import_sent_md5_v1 ON {SendsTable}(md5)", token);
        db.Execute($"CREATE INDEX IF NOT EXISTS idx_import_sent_pixels_v1 ON {SendsTable}(pixel_key)", token);
        db.Execute($"CREATE TABLE IF NOT EXISTS {AndroidTable} (image_path TEXT PRIMARY KEY, revision TEXT NOT NULL, " +
            "width INTEGER NOT NULL, height INTEGER NOT NULL, md5 TEXT)", token);
        db.Execute($"CREATE INDEX IF NOT EXISTS idx_import_android_md5_v1 ON {AndroidTable}(md5, width, height)", token);
    }

    internal static LibraryImportIndex Read(string root, CancellationToken token)
    {
        var result = new LibraryImportIndex();
        using var db = WindowsSqlite.OpenIfPresent(Path.Combine(root, "features.db"));
        if (db is null || db.Read("SELECT name FROM sqlite_master WHERE type='table' AND name=?", 1, token, FilesTable).Count == 0)
            return result; // One-time upgrade has not reached this library yet.
        foreach (var row in db.Read($"SELECT image_path, revision, file_size, mtime_ns, md5, gif_md5, gif_length FROM {FilesTable}", 7, token))
            result.Files[row[0]!] = new(row[1]!, Number(row[2]), Number(row[3]), row[4]!, row[5], row[6] is null ? null : Number(row[6]), row[0]);
        foreach (var row in db.Read($"SELECT image_path, source_revision, gif_path, gif_revision, file_size, mtime_ns, md5, pixel_key FROM {SendsTable}", 8, token))
            result.Sends[row[0]!] = new(row[1]!, row[2]!, row[3]!, Number(row[4]), Number(row[5]), row[6]!, row[7]!);
        if (db.Read("SELECT name FROM sqlite_master WHERE type='table' AND name=?", 1, token, AndroidTable).Count != 0)
            foreach (var row in db.Read($"SELECT image_path, revision, width, height, md5 FROM {AndroidTable}", 5, token))
                result.Androids[row[0]!] = new(row[1]!, (int)Number(row[2]), (int)Number(row[3]), row[4]);
        return result;
    }

    internal static bool Current(string path, string? revision, Entry entry) =>
        revision is null ? Current(new FileInfo(path), entry) : revision == entry.Revision;

    private static bool Current(FileInfo file, Entry entry)
    {
        if (!file.Exists || file.Length != entry.Size || Modified(file.LastWriteTimeUtc) != entry.Modified) return false;
        using var input = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
        return RuntimePrimitives.Revision(input.SafeFileHandle) == entry.Revision;
    }
    internal static bool Current(Sent sent)
    {
        var file = new FileInfo(sent.GifPath);
        if (!file.Exists || file.Length != sent.Size || Modified(file.LastWriteTimeUtc) != sent.Modified) return false;
        using var input = File.Open(sent.GifPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return RuntimePrimitives.Revision(input.SafeFileHandle) == sent.GifRevision;
    }

    // Include unindexed files in their original positions so a partial index
    // cannot change which duplicate is selected.
    internal sealed class OrderedCandidates
    {
        private readonly Dictionary<string, List<int>> hits = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<int> pending = [];

        internal void Add(string id, int position)
        {
            if (!hits.TryGetValue(id, out var positions)) hits.Add(id, positions = []);
            positions.Add(position);
        }

        internal void IncludeUnindexed(int position) => pending.Add(position);

        internal IEnumerable<T> Find<T>(List<T> files, string id)
        {
            int next = 0;
            if (hits.TryGetValue(id, out var positions))
                foreach (int position in positions)
                {
                    while (next < pending.Count && pending[next] < position) yield return files[pending[next++]];
                    yield return files[position];
                }
            while (next < pending.Count) yield return files[pending[next++]];
        }
    }

    internal static Dictionary<string, string> SendRevisions(string data, CancellationToken token, out bool complete)
    {
        complete = false;
        var result = new Dictionary<string, string>(LibraryImagePaths.Comparer);
        var cache = Path.GetFullPath(Path.Combine(data, "cache"));
        var folder = Path.Combine(cache, "gif_output");
        try
        {
            if (!Directory.Exists(folder) || (File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return result;
            complete = true;
            foreach (var entry in RuntimePrimitives.DirectoryEntries(folder, token))
            {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.Directory) != 0) continue;
                if (entry.Revision is not null && (entry.Attributes & FileAttributes.ReparsePoint) == 0)
                    result[Path.Combine(folder, entry.Name)] = entry.Revision;
                else complete = false;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { complete = false; }
        return result;
    }

    internal static Dictionary<string, (string Revision, string? Md5)> ReadGifIdentities(WindowsSqlite? db, CancellationToken token)
    {
        var result = new Dictionary<string, (string, string?)>(LibraryImagePaths.Comparer);
        if (db is null || db.Read("SELECT name FROM sqlite_master WHERE type='table' AND name=?", 1, token, FilesTable).Count == 0)
            return result;
        foreach (var row in db.Read($"SELECT image_path, revision, gif_md5 FROM {FilesTable}", 3, token))
            result[row[0]!] = (row[1]!, row[2]);
        return result;
    }

    private static long Modified(DateTime time) => checked((time.Ticks - RuntimePrimitives.UnixEpoch.Ticks) * 100);
    private static long Number(string? value) => long.Parse(value!, CultureInfo.InvariantCulture);

    internal static Entry Inspect(FileStream input, CancellationToken token, string? knownMd5 = null)
    {
        string revision = RuntimePrimitives.Revision(input.SafeFileHandle);
        long size = input.Length, modified = Modified(RuntimePrimitives.LastWriteTimeUtc(input.SafeFileHandle));
        long? gifLength = GifSyncValidation.ContentLength(input, token);
        string md5 = knownMd5 ?? Hash(input, size, token);
        string? gifMd5 = gifLength is { } length ? length == size ? md5 : Hash(input, length, token) : null;
        if (gifLength is { } end)
        {
            input.Position = end;
            var next = new byte[3];
            if (input.Read(next, 0, next.Length) == 3 && next.AsSpan().SequenceEqual("GIF"u8))
            { gifLength = null; gifMd5 = null; }
        }
        return new(revision, size, modified, md5, gifMd5, gifLength);
    }

    internal static string Hash(Stream input, long length, CancellationToken token)
    {
        input.Position = 0;
        using var md5 = MD5.Create();
        var buffer = new byte[65536];
        while (length > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = input.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
            if (count == 0) throw new EndOfStreamException();
            md5.TransformBlock(buffer, 0, count, null, 0); length -= count;
        }
        md5.TransformFinalBlock([], 0, 0);
        return BitConverter.ToString(md5.Hash!).Replace("-", "").ToLowerInvariant();
    }

    internal static void Record(WindowsSqlite db, string name, Entry entry, CancellationToken token) =>
        db.Execute($"INSERT OR REPLACE INTO {FilesTable} VALUES (?, ?, ?, ?, ?, ?, ?)", token,
            name, entry.Revision, entry.Size, entry.Modified, entry.Md5, entry.GifMd5, entry.GifLength);
    private static void Record(WindowsSqlite db, string name, Sent sent, CancellationToken token) =>
        db.Execute($"INSERT OR REPLACE INTO {SendsTable} VALUES (?, ?, ?, ?, ?, ?, ?, ?)", token,
            name, sent.SourceRevision, sent.GifPath, sent.GifRevision, sent.Size, sent.Modified, sent.Md5, sent.PixelKey);
    internal static void RecordAndroid(string root, string name, Android entry, CancellationToken token)
    {
        using var db = OpenWriter(root, token);
        db.Execute($"INSERT OR REPLACE INTO {AndroidTable} VALUES (?, ?, ?, ?, ?)", token,
            name, entry.Revision, entry.Width, entry.Height, entry.Md5);
    }

    private static Android InspectAndroid(string path, CancellationToken token)
    {
        string revision;
        (int Width, int Height)? size;
        System.Windows.Media.Imaging.BitmapSource image;
        using (var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            revision = RuntimePrimitives.Revision(input.SafeFileHandle);
            try
            {
                size = WeChat.AndroidStaticGifIdentity.Size(input, token);
                if (size is not { } dimensions || dimensions.Width > ushort.MaxValue || dimensions.Height > ushort.MaxValue ||
                    (long)dimensions.Width * dimensions.Height > 16_000_000) return new(revision, 0, 0, null);
                image = WeChat.AndroidStaticGifIdentity.Read(input, token);
            }
            catch (Exception error) when (error is FormatException or NotSupportedException or ArgumentException or
                InvalidOperationException or System.Runtime.InteropServices.COMException)
            { return new(revision, 0, 0, null); }
        }
        return new(revision, size.Value.Width, size.Value.Height, WeChat.AndroidStaticGifIdentity.Hash(image, token));
    }

    private static Sent? InspectSend(string sourceRevision, string gif, CancellationToken token)
    {
        using var input = File.OpenRead(gif);
        if (SentImageMatch.Decode(input, token) is not { } image) return null;
        return new(sourceRevision, gif, RuntimePrimitives.Revision(input.SafeFileHandle), input.Length,
            Modified(RuntimePrimitives.LastWriteTimeUtc(input.SafeFileHandle)), Hash(input, input.Length, token),
            ResourceIdentityV1.HashPixels(image, token));
    }

    internal static void RecordSend(string source, string gif, CancellationToken token)
    {
        var directory = Directory.GetParent(Path.GetFullPath(source));
        if (directory?.Name != "images" || directory.Parent is null) return; // Not a library send.
        string root = directory.Parent.FullName;
        if (!RuntimePrimitives.IsWithin(Path.Combine(root, "cache", "gif_output"), Path.GetFullPath(gif))) return;
        var cached = Read(root, token);
        string name = Path.GetFileName(source);
        using var original = File.OpenRead(source);
        string revision = RuntimePrimitives.Revision(original.SafeFileHandle);
        if (cached.Sends.TryGetValue(name, out var previous) && previous.SourceRevision == revision && Current(previous)) return;
        var entry = cached.Files.TryGetValue(name, out var existing) && existing.Revision == revision ? existing : Inspect(original, token);
        var sent = InspectSend(revision, gif, token);
        using var db = OpenWriter(root, token);
        db.Execute("BEGIN IMMEDIATE", token);
        Record(db, name, entry, token);
        if (sent is not null) Record(db, name, sent, token);
        db.Execute("COMMIT", token);
    }

    internal static int Warm(string root, CancellationToken token, string? startupTemp = null)
    {
        var images = Path.GetFullPath(Path.Combine(root, "images"));
        if (!Directory.Exists(images)) return 0;
        var cached = Read(root, token);
        using var db = OpenWriter(root, token);
        var updated = new HashSet<string>(LibraryImagePaths.Comparer);
        var live = startupTemp is null ? null : new HashSet<string>(LibraryImagePaths.Comparer);
        var pending = new List<(FileInfo File, Entry Entry, Sent? Sent)>(30);
        var missingAndroid = new List<(string Name, string Path)>();
        var sendCache = Path.GetFullPath(Path.Combine(root, "cache", "gif_output"));
        var unusedSends = LibraryCacheMaintenance.SendFiles(sendCache, token);
        using var sha = unusedSends.Count == 0 ? null : SHA256.Create();
        // No transaction is held while reading or decoding image bytes. The
        // background lane publishes short, independent derived-index updates.
        foreach (var file in RuntimePrimitives.DirectoryEntries(images, token))
        {
            token.ThrowIfCancellationRequested();
            if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                !LibrarySnapshotReader.IsImageName(file.Name)) continue;
            var path = Path.Combine(images, file.Name);
            Entry entry;
            bool changed = !cached.Files.TryGetValue(file.Name, out var previous) || !Current(path, file.Revision, previous);
            if (changed)
            {
                // A foreground deletion can move the file after the directory was read.
                FileStream input;
                try { input = File.OpenRead(path); }
                catch (FileNotFoundException) { continue; }
                using (input) entry = Inspect(input, token);
            }
            else entry = previous!;
            if (Path.GetExtension(file.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" &&
                (!cached.Androids.TryGetValue(file.Name, out var android) || android.Revision != entry.Revision))
                missingAndroid.Add((entry.IndexedName ?? file.Name, path));

            live?.Add(path);
            Sent? sent = null;
            if (sha is not null && unusedSends.Count > 0)
            {
                string gif = StaticGifCache.CachePath(path, entry.Revision, sendCache, sha);
                bool found = unusedSends.Remove(gif);
                cached.Sends.TryGetValue(file.Name, out var saved);
                if (saved?.SourceRevision == entry.Revision) unusedSends.Remove(Path.GetFullPath(saved.GifPath));
                if (found && File.Exists(gif) && (saved is null || saved.SourceRevision != entry.Revision || !Current(saved)))
                    sent = InspectSend(entry.Revision, gif, token);
            }
            if (!changed && sent is null) continue;
            pending.Add((new FileInfo(path), entry, sent));
            if (pending.Count == 30) Flush();
        }
        Flush();
        if (live is not null) LibraryCacheMaintenance.Run(root, startupTemp!, live, unusedSends, token);
        var batch = new List<(string Name, Android Identity)>(30);
        foreach (var (name, path) in missingAndroid)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(path)) continue;
            batch.Add((name, InspectAndroid(path, token)));
            if (batch.Count == 30) FlushAndroid();
        }
        FlushAndroid();
        return updated.Count;

        void FlushAndroid()
        {
            if (batch.Count == 0) return;
            db.Execute("BEGIN IMMEDIATE", token);
            foreach (var (name, identity) in batch)
            {
                // A foreground edit may have replaced or deleted the source during encoding.
                db.Execute($"INSERT OR REPLACE INTO {AndroidTable} SELECT image_path, revision, ?, ?, ? FROM {FilesTable} " +
                    "WHERE image_path = ? AND revision = ?", token, identity.Width, identity.Height, identity.Md5, name, identity.Revision);
                if (db.Read("SELECT changes()", 1, token)[0][0] == "1") updated.Add(name);
            }
            db.Execute("COMMIT", token);
            batch.Clear();
        }

        void Flush()
        {
            if (pending.Count == 0) return;
            db.Execute("BEGIN IMMEDIATE", token);
            foreach (var item in pending)
            {
                // Library deletions move originals under this same write lock.
                item.File.Refresh();
                if (!Current(item.File, item.Entry)) continue;
                Record(db, item.File.Name, item.Entry, token);
                if (item.Sent is not null) Record(db, item.File.Name, item.Sent, token);
                updated.Add(item.File.Name);
            }
            db.Execute("COMMIT", token);
            pending.Clear();
        }
    }

    private static WindowsSqlite OpenWriter(string root, CancellationToken token)
    {
        string path = Path.Combine(root, "features.db");
        RuntimePrimitives.EnsureNotReparse(path);
        var db = WindowsSqlite.OpenForWrite(path);
        try
        {
            db.Execute("BEGIN IMMEDIATE", token);
            LibraryIndexWarmup.EnsureSchema(db, token);
            db.Execute("COMMIT", token);
            return db;
        }
        catch { db.Dispose(); throw; }
    }
}
