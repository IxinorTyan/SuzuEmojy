using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SuzuEmojy.Windows;

internal static class LibraryCacheMaintenance
{
    // Only called after the startup indexer has visited the entire gallery.
    internal static void Run(string root, string temp, HashSet<string> live, CancellationToken token)
    {
        var now = DateTime.UtcNow;
        var cache = Path.Combine(root, "cache");
        TryClean(() =>
        {
            var output = new DirectoryInfo(Path.Combine(cache, "gif_output"));
            if (!output.Exists) return;
            RuntimePrimitives.EnsureNotReparse(cache);
            RuntimePrimitives.EnsureNotReparse(output.FullName);
            foreach (var file in output.EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if (live.Contains(file.FullName) || file.LastWriteTimeUtc >= now.AddDays(-1) ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (Regex.IsMatch(file.Name, @"^([0-9a-f]{64}\.gif|\.gif-[0-9a-f]{32}\.tmp)$"))
                    RuntimePrimitives.DiscardTemporaryFile(file.FullName);
            }
        });
        TryClean(() =>
        {
            var path = Path.Combine(cache, "similarity-v1.db");
            if (!File.Exists(path)) return;
            RuntimePrimitives.EnsureNotReparse(cache);
            RuntimePrimitives.EnsureNotReparse(path);
            using var db = WindowsSqlite.OpenForWrite(path);
            var rows = db.Read("SELECT path FROM similarity_v1", 1, token);
            var stale = rows.Where(row => row[0] is string key && !live.Contains(key)).ToList();
            if (stale.Count == 0) return;
            db.Execute("BEGIN IMMEDIATE", token);
            foreach (var row in stale) db.Execute("DELETE FROM similarity_v1 WHERE path=?", token, row[0]);
            db.Execute("COMMIT", token);
            if (stale.Count >= 100 && stale.Count >= rows.Count / 2) db.Execute("VACUUM", token);
        });
        TryClean(() =>
        {
            foreach (var dir in new DirectoryInfo(temp).EnumerateDirectories("suzu-*"))
            {
                token.ThrowIfCancellationRequested();
                if (dir.LastWriteTimeUtc >= now.AddDays(-7) || (dir.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !Regex.IsMatch(dir.Name, @"^suzu-(wechat|native-import)-[0-9a-f]{32}$")) continue;
                if (!dir.EnumerateFileSystemInfos().Any()) TryClean(() => dir.Delete());
            }
        });
    }

    private static void TryClean(Action clean)
    {
        try { clean(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { Trace.TraceWarning("Could not prune cache: {0}", error.Message); }
    }
}
