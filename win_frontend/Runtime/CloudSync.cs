using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace SuzuEmojy.Windows;

internal sealed record CloudProgress(string Message, int Done = 0, int Total = 0);
internal sealed record CloudResult(string Message, CloudRecent? Recent = null);
internal sealed record CloudRecent(long Time, int Uploaded, int Downloaded, int RemovedCloud, int RemovedLocal,
    string[] UploadFiles, string[] DownloadFiles)
{
    internal static CloudRecent? Changes(SyncLibrary remote, SyncLibrary published, SyncLibrary local,
        SyncLibrary applied, Dictionary<string, string> names)
    {
        static HashSet<string> Keys(SyncLibrary library) => library.Resources.Select(r => r.Key).ToHashSet();
        var cloud = Keys(remote);
        var device = Keys(local);
        var up = Keys(published);
        var down = Keys(applied);
        int removedCloud = cloud.Count(key => !up.Contains(key));
        int removedLocal = device.Count(key => !down.Contains(key));
        up.ExceptWith(cloud);
        down.ExceptWith(device);
        if (up.Count + down.Count + removedCloud + removedLocal == 0) return null;
        // Several local files may represent the same sticker. Show only one per key.
        string[] Samples(HashSet<string> keys) => names.Where(pair => keys.Contains(pair.Value))
            .GroupBy(pair => pair.Value).Take(4).Select(group => group.First().Key).ToArray();
        return new(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), up.Count, down.Count, removedCloud, removedLocal,
            Samples(up), Samples(down));
    }
}
internal sealed record CloudAction(string? Generation = null, bool Clearing = false, bool Automatic = false)
{
    public static readonly CloudAction Sync = new();
    public static readonly CloudAction Clear = new(Clearing: true);
}

internal sealed class CloudConflictException(string message) : IOException(message);

internal sealed class CloudResetException(string generation) : IOException("云图库已被清空，需要重新确认同步。")
{
    public string Generation => generation;
}

internal sealed record CloudManifest(int Version, string Revision, string? Parent, SyncLibrary Library,
    Dictionary<string, string> Files, Dictionary<string, string> Receipts, string? Generation = null, bool Clearing = false)
{
    internal const string Path = "data/manifest.json";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string Image(string name) => $"data/images/{name.Substring(0, 2)}/{name}";
    internal static string Icon(string asset) => $"data/category_icons/{asset.Substring(6, 2)}/{asset.Substring(6)}";
    internal HashSet<string> Paths() => Files.Values.Select(Image)
        .Concat(SyncAssets.Needed(SyncLibrary.Empty, Library).Icons.Select(Icon)).ToHashSet();

    internal static CloudManifest Parse(byte[] data)
    {
        var doc = JsonSerializer.Deserialize<CloudManifest>(data, Json);
        if (doc == null || (doc.Version == 1 ? doc.Generation != null : doc.Version != 2 || !SyncLibrary.IsId(doc.Generation!))
            || !SyncLibrary.IsId(doc.Revision) || doc.Files == null || doc.Receipts == null)
            throw new InvalidDataException("云图库清单格式不正确。");
        if (doc.Clearing) throw new IOException("云端清空尚未完成，请稍后重试或重新清空。");
        SyncLibrary.Validate(doc.Library);
        if (doc.Library.Resources.Length != doc.Files.Count || doc.Library.Resources.Any(r =>
            !doc.Files.TryGetValue(r.Key, out var name) || !Regex.IsMatch(name, @"\A[a-f0-9]{64}\.(png|gif)\z") ||
            (r.Key[0] == 'p') != name.EndsWith(".png", StringComparison.Ordinal)))
            throw new InvalidDataException("云端图片与清单不符。");
        return doc;
    }
}

internal interface ICloudStore : IDisposable
{
    string Peer { get; }
    void ClearCloud(string scratch, CloudManifest marker, IProgress<CloudProgress>? progress, CancellationToken token);
    CloudManifest? Read(string scratch, CancellationToken token);
    void Download(IEnumerable<string> paths, Action<string, Stream> receive, CancellationToken token);
    void Publish(CloudManifest doc, Dictionary<string, string> additions, CancellationToken token);
}

internal static class CloudSync
{
    private sealed record Pending(string? Base, SyncLibrary Before, string Revision, SyncLibrary Target, Pending? Confirmed);
    internal static string Peer(string id) => LanSyncHost.Hex(LanSyncHost.Hash(Encoding.UTF8.GetBytes(id))).Substring(0, 32);
    private static bool Same(SyncLibrary a, SyncLibrary b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    // Only a single in-flight write per gallery. Store no image bytes or Git objects here.
    private static void Record(string data, string key, Pending? pending, CancellationToken token)
    {
        using var db = WindowsSqlite.OpenForWrite(Path.Combine(data, "features.db"));
        if (pending is null) db.Execute("DELETE FROM lan_sync_state WHERE key=?", token, key);
        else
        {
            db.Execute("CREATE TABLE IF NOT EXISTS lan_sync_state (key TEXT PRIMARY KEY, value TEXT NOT NULL)", token);
            db.Execute("INSERT OR REPLACE INTO lan_sync_state (key,value) VALUES (?,?)",
                token, key, JsonSerializer.Serialize(pending));
        }
    }

    internal static CloudResult Run(string data, ICloudStore store, IProgress<CloudProgress>? progress, CancellationToken token,
        CloudAction? action = null, LibraryCommandScheduler? scheduler = null, Action? applied = null)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "SuzuEmojy-cloud-" + Peer(Path.GetFullPath(data).ToUpperInvariant()));
        try
        {
            using (store)
            {
                Clear(scratch);
                Directory.CreateDirectory(scratch);
                if (action?.Clearing == true)
                {
                    progress?.Report(new("正在清空云端图库…"));
                    var id = Guid.NewGuid().ToString("N");
                    store.ClearCloud(scratch, new(2, id, null, SyncLibrary.Empty, new(), new(), id), progress, token);
                    return new("云端图库已清空，本机图片已保留。");
                }
                return Sync(data, scratch, store, progress, token, action ?? CloudAction.Sync, scheduler, applied);
            }
        }
        finally { Clear(scratch); }
    }

    internal static void Clear(string path)
    {
        if (!Directory.Exists(path)) return;
        RuntimePrimitives.EnsureNotReparse(path);
        foreach (var dir in Directory.GetDirectories(path)) Clear(dir);
        foreach (var file in Directory.GetFiles(path))
        {
            RuntimePrimitives.EnsureNotReparse(file);
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        Directory.Delete(path);
    }

    private static CloudResult Sync(string data, string scratch, ICloudStore store, IProgress<CloudProgress>? progress,
        CancellationToken token, CloudAction action, LibraryCommandScheduler? scheduler, Action? applied)
    {
        T Local<T>(Func<T> read) => scheduler == null ? read() : scheduler.WithLibrary(read, token);
        progress?.Report(new("正在读取云端图库…"));
        var old = store.Read(scratch, token);
        var gallery = new LanSyncWindowsLibrary(data);
        var confirmed = action.Generation;
        var peer = old?.Generation is string generation ? Peer(store.Peer + ":" + generation) : store.Peer;
        var (device, saved) = Local(() =>
        {
            IndexEditRecovery.Recover(data);
            return (gallery.Device(token), gallery.History(peer, token));
        });
        if (saved == null && old?.Generation is string reset && reset != confirmed)
            throw new CloudResetException(reset);
        if (confirmed != null && confirmed != old?.Generation) throw new IOException("云图库已变更，请重新同步。");
        if (action.Automatic && (saved == null || old == null)) throw new CloudConflictException("请先手动同步一次。");
        var history = saved?.Latest;
        var pendingKey = "cloud.pending:" + peer;
        progress?.Report(new("正在检查图库…"));
        var before = Local(() => gallery.Read(device, peer, token, progress));
        var skipped = before.Skipped.Length;
        string Complete(string message) => skipped == 0 ? message : $"{message}已跳过 {skipped} 张无法校验的图片。";
        if (history != null && old == null) throw new IOException("未找到原云图库，请检查账号和存储位置。");
        var remote = old?.Library ?? SyncLibrary.Empty;
        var local = before.Library;
        var baseline = history?.Library;
        Pending? pending;
        using (var db = WindowsSqlite.OpenIfPresent(Path.Combine(data, "features.db")))
            pending = LanSyncWindowsLibrary.ReadState(db, pendingKey, token) is string value
                ? JsonSerializer.Deserialize<Pending>(value) : null;
        Dictionary<string, string>? aliases = null;
        var recovered = pending != null && pending.Base == history?.Revision
            ? old?.Receipts.GetValueOrDefault(device) == pending.Revision ? pending : pending.Confirmed
            : null;
        var names = new Dictionary<string, string>(LibraryImagePaths.Comparer);
        var held = new HashSet<string>();
        if (skipped != 0)
        {
            var prior = new Dictionary<string, string>(saved?.CloudNames ?? new(), LibraryImagePaths.Comparer);
            foreach (var name in before.Skipped)
                if (prior.TryGetValue(name, out var key) && !before.Paths.ContainsKey(key))
                {
                    names[name] = key;
                    held.Add(key);
                }
            // Older checkpoints and interrupted first uploads have no committed filename mapping.
            var uncertain = recovered?.Before ?? (saved?.CloudNames == null ? baseline : null);
            if (uncertain != null)
                held.UnionWith(uncertain.Resources.Select(r => r.Key).Except(before.Paths.Keys));
            if (history?.Held != null) held.UnionWith(history.Held.Except(before.Paths.Keys));
        }
        if (recovered != null)
        {
            // The remote accepted our last push, but local apply did not finish.
            var restored = Merge(recovered.Before, recovered.Target, local, held, skipped != 0);
            local = restored.Library;
            aliases = restored.OtherBindings;
            baseline = recovered.Target;
        }
        var merge = Merge(baseline, remote, local, held, skipped != 0);
        var target = merge.Library;
        // A skipped file has no local vote. Preserve the cloud copy, including any edits made elsewhere.
        var published = SyncHistory.RetainBaseline(target, remote, held);
        var changed = old == null || !Same(remote, published);
        if (!changed && history?.Revision == old!.Revision && Same(before.Library, target))
        {
            if (pending != null) Local(() => { Record(data, pendingKey, null, token); return true; });
            return new(Complete("图库已是最新。"));
        }
        var bindings = merge.OtherBindings.Where(p => aliases == null || aliases.ContainsKey(p.Value))
            .ToDictionary(p => p.Key, p => aliases == null ? p.Value : aliases[p.Value]);
        var additions = new Dictionary<string, string>();
        var files = new Dictionary<string, string>();
        foreach (var row in published.Resources)
        {
            token.ThrowIfCancellationRequested();
            if (old != null && old.Files.TryGetValue(row.Key, out var name)) files[row.Key] = name;
            else
            {
                var source = Path.Combine(data, "images", before.Paths[row.Key][0]);
                using var input = File.OpenRead(source);
                var file = LanSyncHost.Hex(LanSyncHost.HashFile(input, token)) + (row.Key[0] == 'p' ? ".png" : ".gif");
                files[row.Key] = file;
                additions[CloudManifest.Image(file)] = source;
            }
            if (files.Count % 16 == 0 || files.Count == published.Resources.Length)
                progress?.Report(new("正在准备图片", files.Count, published.Resources.Length));
        }
        foreach (var icon in SyncAssets.Needed(remote, target).Icons)
            additions[CloudManifest.Icon(icon)] = before.Icons[icon];
        var next = old!;
        if (changed)
        {
            var revision = Guid.NewGuid().ToString("N");
            var receipts = old?.Receipts ?? new();
            receipts[device] = revision;
            next = new(old?.Version ?? 1, revision, old?.Revision, published, files, receipts, old?.Generation);
        }
        var needed = SyncAssets.Needed(before.Library, target);
        var path = Path.Combine(scratch, "incoming.zip");
        if (needed.Any) Receive(store, needed, files, path, token, progress);
        using var incoming = needed.Any ? File.OpenRead(path) : null;
        using var zip = incoming == null ? null : new ZipArchive(incoming, ZipArchiveMode.Read);
        var rejected = new HashSet<string>();
        if (zip != null) progress?.Report(new("正在校验下载的图片…"));
        var verified = zip == null ? null : ExchangeV1Archive.Read(zip, token, null, streamingSync: true, skipped: rejected)
            ?? throw new IOException("下载的图片校验失败。");
        held.UnionWith(rejected);
        skipped += rejected.Count;
        target = target.Without(rejected);
        var retained = SyncHistory.RetainBaseline(target, baseline, held);
        if (changed)
        {
            progress?.Report(new("正在更新云图库…"));
            Local(() =>
            {
                Record(data, pendingKey, new(history?.Revision, before.Library, next.Revision, retained,
                    recovered == null ? null : recovered with { Confirmed = null }), token);
                return true;
            });
            store.Publish(next, additions, token);
        }
        progress?.Report(new("正在更新本机图库…"));
        // Repairing a skipped image can apply the same cloud revision twice. Recovery needs a unique local commit ID.
        var applyId = Guid.NewGuid().ToString("N");
        var checkpoint = new SyncHistory(new(next.Revision, retained, held.ToArray()), history, names, applyId);
        Local(() =>
        {
            gallery.Apply(device, new(before, target, bindings, peer, checkpoint, held), null, token, verified);
            applied?.Invoke();
            if (changed || pending != null) Record(data, pendingKey, null, CancellationToken.None);
            return true;
        });
        var recent = CloudRecent.Changes(remote, published, before.Library, target, names);
        var retired = before.Paths.Where(item => !files.ContainsKey(item.Key)).SelectMany(item => item.Value).ToArray();
        if (retired.Length != 0)
        {
            // Only the just-committed revision belongs to this transfer. A failed shell handoff leaves it recoverable.
            var trash = Path.Combine(data, "lan-sync-trash", applyId);
            try
            {
                if (Directory.GetFileSystemEntries(trash).Select(Path.GetFileName).ToHashSet().SetEquals(retired))
                    WindowsRecycleBin.Recycle(trash);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            { return new(Complete($"同步完成，{retired.Length} 张已删除图片保留在图库回收目录。"), recent); }
        }
        return new(Complete($"同步完成，共 {target.Resources.Length} 张图片。"), recent);
    }

    private static SyncMerge Merge(SyncLibrary? baseline, SyncLibrary remote, SyncLibrary local,
        HashSet<string> held, bool incomplete)
    {
        // The LAN caller can choose a side. Cloud sync must not silently prefer a deletion.
        if (baseline != null)
        {
            var left = remote.Resources.ToDictionary(r => r.Key);
            var right = local.Resources.ToDictionary(r => r.Key);
            var leftIds = remote.Categories.Select(c => c.Id).ToHashSet();
            var rightIds = local.Categories.Select(c => c.Id).ToHashSet();
            foreach (var prior in baseline.Resources)
            {
                if (held.Contains(prior.Key)) continue;
                var a = left.GetValueOrDefault(prior.Key);
                var b = right.GetValueOrDefault(prior.Key);
                if ((a == null) == (b == null)) continue;
                var kept = (a ?? b)!;
                var ids = a == null ? rightIds : leftIds;
                if (!kept.Keywords.ToHashSet().SetEquals(prior.Keywords) ||
                    !kept.Categories.ToHashSet().SetEquals(prior.Categories.Where(ids.Contains)))
                    throw new CloudConflictException("同一张图片在一端被删除、另一端被修改，已暂停同步。");
            }
        }
        return SyncMerge.Reconcile(baseline, remote, local, held: held, incomplete: incomplete);
    }

    private static void Receive(ICloudStore store, SyncAssets needed, Dictionary<string, string> files,
        string path, CancellationToken token, IProgress<CloudProgress>? progress)
    {
        var images = needed.Keys.ToDictionary(k => CloudManifest.Image(files[k]));
        var icons = needed.Icons.ToDictionary(CloudManifest.Icon);
        var resources = new List<object>();
        var categories = new List<object>();
        using var output = File.Create(path);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create);
        int count = 0, total = images.Count + icons.Count;
        progress?.Report(new("正在下载", count, total));
        store.Download(images.Keys.Concat(icons.Keys), (name, input) =>
        {
            var icon = icons.TryGetValue(name, out var asset);
            var hash = Path.GetFileNameWithoutExtension(name);
            string archivePath = icon ? asset! : "assets/" + Path.GetFileName(name);
            using var destination = zip.CreateEntry(archivePath, CompressionLevel.NoCompression).Open();
            using var md5 = MD5.Create();
            using var sha = SHA256.Create();
            var buffer = new byte[65536];
            long size = 0;
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                token.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, n);
                size += n;
                sha.TransformBlock(buffer, 0, n, null, 0);
                md5.TransformBlock(buffer, 0, n, null, 0);
            }
            sha.TransformFinalBlock([], 0, 0);
            md5.TransformFinalBlock([], 0, 0);
            if (LanSyncHost.Hex(sha.Hash!) != hash) throw new InvalidDataException("云端图片校验失败。");
            progress?.Report(new("正在下载", ++count, total));
            if (icon)
                categories.Add(new { @ref = categories.Count + 1, name = hash,
                    icon = new { type = "image", asset_path = archivePath, asset_size = size, asset_sha256 = hash } });
            else
            {
                var key = images[name];
                resources.Add(new { sync_key = key, asset_path = archivePath, asset_size = size, asset_sha256 = hash,
                    file_md5 = LanSyncHost.Hex(md5.Hash!), pixel_md5 = key[0] == 'p' ? key.Substring(2) : null,
                    display_name = Path.GetFileName(name) });
            }
        }, token);
        using (var stream = zip.CreateEntry("manifest.json").Open()) JsonSerializer.Serialize(stream, new { format_version = 1 });
        using (var stream = zip.CreateEntry("catalog.json").Open()) JsonSerializer.Serialize(stream, new { categories, resources });
    }
}
