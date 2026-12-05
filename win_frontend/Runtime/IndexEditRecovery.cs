using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace SuzuEmojy.Windows;

// Journal the single-database interactive edits. The transaction marker is
// committed in the same SQLite transaction as the edit, not in a separate file.
internal static class IndexEditRecovery
{
    private const string Journal = ".index-edit-journal.json";
    private const string Marker = "suzu_index_edit_marker";
    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        ["categories.db"] = ["category_icons.json", "categories.json"],
        ["metadata.db"] = ["metadata.json"],
        ["order.db"] = ["order.json"],
        ["recent.db"] = ["recent.json"]
    };
    private sealed record Entry(string Name, bool Existed);
    private sealed record Pending(Guid Id, string Database, Entry[] Entries);
    private static string Temp(string root, Guid id, string name, string suffix) =>
        Path.Combine(root, $".index-{id:N}-{name}.{suffix}");

    internal static void Recover(string root)
    {
        var journal = Path.Combine(root, Journal);
        RuntimePrimitives.EnsureNotReparse(journal);
        // A missing journal means no mirror publication is pending. Only
        // remove files matching our exact transaction naming scheme.
        try { File.GetAttributes(journal); }
        catch (FileNotFoundException) { CleanupOrphans(root); return; }
        catch (DirectoryNotFoundException) { return; }
        var pending = JsonSerializer.Deserialize<Pending>(File.ReadAllText(journal));
        if (pending is null || pending.Id == Guid.Empty || pending.Database is null ||
            !Allowed.TryGetValue(pending.Database, out var allowed) || pending.Entries is null ||
            !pending.Entries.Select(e => e?.Name).SequenceEqual(allowed))
            throw new InvalidDataException("Invalid library index recovery journal.");
        var dbPath = Path.Combine(root, pending.Database);
        RuntimePrimitives.EnsureNotReparse(dbPath);
        if (!File.Exists(dbPath)) throw new InvalidDataException("Missing database for index recovery.");
        // A writable connection allows SQLite itself to recover a hot rollback journal.
        using (var db = WindowsSqlite.OpenForWrite(dbPath))
        {
            bool hasMarker = db.Read("SELECT name FROM sqlite_master WHERE type='table' AND name=?", 1,
                CancellationToken.None, Marker).Count != 0;
            bool committed = hasMarker && db.Read($"SELECT id FROM {Marker} WHERE id=?", 1,
                CancellationToken.None, pending.Id.ToString("N")).Count != 0;
            if (!committed)
            {
                foreach (var entry in pending.Entries.Reverse())
                {
                    var staged = Temp(root, pending.Id, entry.Name, "tmp");
                    var backup = Temp(root, pending.Id, entry.Name, "bak");
                    var target = Path.Combine(root, entry.Name);
                    RuntimePrimitives.EnsureNotReparse(staged);
                    RuntimePrimitives.EnsureNotReparse(backup);
                    RuntimePrimitives.EnsureNotReparse(target);
                    // A still-present staged file means it was never published.
                    if (File.Exists(staged)) continue;
                    if (entry.Existed)
                    {
                        if (!File.Exists(backup)) throw new InvalidDataException("Missing original index backup.");
                        var restore = Temp(root, pending.Id, entry.Name, "restore");
                        RuntimePrimitives.EnsureNotReparse(restore);
                        CopyDurably(backup, restore, overwrite: true);
                        RuntimePrimitives.CommitFile(restore, target, overwrite: true, CancellationToken.None);
                    }
                    else File.Delete(target);
                }
            }
        }
        // Keep backups until recovery is complete. Repeating recovery after a
        // second process crash is safe, including partially restored mirrors.
        File.Delete(journal);
        Cleanup(root, pending);
    }

    internal static void Commit(WindowsSqlite db, string root, string database, CancellationToken token,
        params (string Name, object Data)[] mirrors) => CommitCore(db, root, database, token, null, mirrors);

    internal static void CommitCore(WindowsSqlite db, string root, string database, CancellationToken token,
        Action<string>? checkpoint, params (string Name, object Data)[] mirrors)
    {
        if (!Allowed.TryGetValue(database, out var allowed) || !mirrors.Select(m => m.Name).SequenceEqual(allowed))
            throw new ArgumentException("Unsupported index transaction.");
        var journal = Path.Combine(root, Journal);
        RuntimePrimitives.EnsureNotReparse(journal);
        if (File.Exists(journal)) throw new IOException("An earlier library index edit must be recovered first.");
        var id = Guid.NewGuid();
        var entries = mirrors.Select(m => new Entry(m.Name, File.Exists(Path.Combine(root, m.Name)))).ToArray();
        var pending = new Pending(id, database, entries);
        var journalTemp = Temp(root, id, "journal", "tmp");
        bool journaled = false;
        bool committed = false;
        try
        {
            foreach (var mirror in mirrors)
            {
                token.ThrowIfCancellationRequested();
                var target = Path.Combine(root, mirror.Name);
                RuntimePrimitives.EnsureNotReparse(target);
                if (File.Exists(target)) CopyDurably(target, Temp(root, id, mirror.Name, "bak"), false);
                using var stream = new FileStream(Temp(root, id, mirror.Name, "tmp"), FileMode.CreateNew, FileAccess.Write);
                JsonSerializer.Serialize(stream, mirror.Data, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(true);
            }
            db.Execute($"CREATE TABLE IF NOT EXISTS {Marker}(id TEXT PRIMARY KEY)", token);
            db.Execute($"DELETE FROM {Marker}", token);
            db.Execute($"INSERT INTO {Marker}(id) VALUES (?)", token, id.ToString("N"));
            using (var stream = new FileStream(journalTemp, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, pending);
                stream.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            checkpoint?.Invoke("staged");
            if (!RuntimePrimitives.CommitFile(journalTemp, journal, false, token))
                throw new IOException("Another index transaction is pending.");
            journaled = true;
            foreach (var entry in entries)
            {
                if (!RuntimePrimitives.CommitFile(Temp(root, id, entry.Name, "tmp"), Path.Combine(root, entry.Name),
                    entry.Existed, CancellationToken.None)) throw new IOException("Index changed during publication.");
                checkpoint?.Invoke(entry.Name);
            }
            db.Execute("COMMIT", CancellationToken.None);
            committed = true;
            checkpoint?.Invoke("committed");
            File.Delete(journal);
            journaled = false;
            checkpoint?.Invoke("retired");
        }
        catch (Exception error) when (committed && error is IOException or UnauthorizedAccessException)
        {
            // A successful edit must return its result even if cleanup fails.
            // Keep the journal and backups; every later writer must recover
            // before changing the mirrors or replacing the transaction marker.
            System.Diagnostics.Trace.TraceWarning("Committed index edit; journal cleanup deferred: {0}", error.Message);
        }
        catch
        {
            if (journaled)
            {
                // End the live transaction before asking a separate connection
                // whether SQLite actually committed the marker.
                try { db.Execute("ROLLBACK", CancellationToken.None); }
                catch (LibrarySqliteException) { }
                Recover(root);
                journaled = false;
            }
            throw;
        }
        finally
        {
            RuntimePrimitives.DiscardTemporaryFile(journalTemp);
            if (!journaled) Cleanup(root, pending);
        }
    }

    private static void CleanupOrphans(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root, ".index-*"))
        {
            var name = Path.GetFileName(file);
            if (name.Length < 41 || name[39] != '-' ||
                !Guid.TryParseExact(name.Substring(7, 32), "N", out _)) continue;
            var tail = name.Substring(40);
            bool owned = tail == "journal.tmp" || Allowed.Values.SelectMany(names => names)
                .Any(mirror => tail == mirror + ".tmp" || tail == mirror + ".bak" || tail == mirror + ".restore");
            if (!owned) continue;
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    RuntimePrimitives.DiscardTemporaryFile(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("Could not inspect orphaned index file: {0}", error.Message); }
        }
    }

    private static void CopyDurably(string source, string destination, bool overwrite)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(destination, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(output);
        output.Flush(true);
    }

    private static void Cleanup(string root, Pending pending)
    {
        foreach (var entry in pending.Entries)
            foreach (var suffix in new[] { "tmp", "bak", "restore" })
                RuntimePrimitives.DiscardTemporaryFile(Temp(root, pending.Id, entry.Name, suffix));
    }
}
