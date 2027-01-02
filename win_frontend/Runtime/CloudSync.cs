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

internal sealed record CloudManifest(int Version, string Revision, string? Parent, SyncLibrary Library,
    Dictionary<string, string> Files, Dictionary<string, string> Receipts)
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
        if (doc?.Version != 1 || !SyncLibrary.IsId(doc.Revision) || doc.Files == null || doc.Receipts == null)
            throw new InvalidDataException("云图库清单格式不正确。");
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

    internal static string Run(string data, ICloudStore store, IProgress<string>? progress, CancellationToken token)
    {
        var scratch = Path.Combine(Path.GetTempPath(), "SuzuEmojy-cloud-" + Peer(Path.GetFullPath(data).ToUpperInvariant()));
        try
        {
            using (store)
            {
                Clear(scratch);
                Directory.CreateDirectory(scratch);
                return Sync(data, scratch, store, progress, token);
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

    private static string Sync(string data, string scratch, ICloudStore store, IProgress<string>? progress, CancellationToken token)
    {
        var gallery = new LanSyncWindowsLibrary(data);
        var device = gallery.Device(token);
        var peer = store.Peer;
        var history = gallery.History(peer, token)?.Latest;
        var pendingKey = "cloud.pending:" + peer;
        progress?.Report("正在检查图库…");
        var before = gallery.Read(device, peer, token);
        if (before.Skipped.Length != 0) throw new IOException("有图片无法校验，已暂停同步：" + before.Skipped[0]);
        var old = store.Read(scratch, token);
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
        if (recovered != null)
        {
            // The remote accepted our last push, but local apply did not finish.
            var restored = Merge(recovered.Before, recovered.Target, local);
            local = restored.Library;
            aliases = restored.OtherBindings;
            baseline = recovered.Target;
        }
        var merge = Merge(baseline, remote, local);
        var target = merge.Library;
        var changed = old == null || !Same(remote, target);
        if (!changed && history?.Revision == old!.Revision && Same(before.Library, target))
        {
            if (pending != null) Record(data, pendingKey, null, token);
            return "图库已是最新。";
        }
        var bindings = merge.OtherBindings.Where(p => aliases == null || aliases.ContainsKey(p.Value))
            .ToDictionary(p => p.Key, p => aliases == null ? p.Value : aliases[p.Value]);
        var additions = new Dictionary<string, string>();
        var files = new Dictionary<string, string>();
        foreach (var row in target.Resources)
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
        }
        foreach (var icon in SyncAssets.Needed(remote, target).Icons)
            additions[CloudManifest.Icon(icon)] = before.Icons[icon];
        var next = old!;
        if (changed)
        {
            var revision = Guid.NewGuid().ToString("N");
            var receipts = old?.Receipts ?? new();
            receipts[device] = revision;
            next = new(1, revision, old?.Revision, target, files, receipts);
        }
        var needed = SyncAssets.Needed(before.Library, target);
        if (needed.Any) progress?.Report($"正在下载 {needed.Keys.Length + needed.Icons.Length} 个文件…");
        var path = Path.Combine(scratch, "incoming.zip");
        if (needed.Any) Receive(store, needed, files, path, token);
        using var incoming = needed.Any ? File.OpenRead(path) : null;
        using var zip = incoming == null ? null : new ZipArchive(incoming, ZipArchiveMode.Read);
        var verified = zip == null ? null : ExchangeV1Archive.Read(zip, token, null, streamingSync: true)
            ?? throw new IOException("下载的图片校验失败。");
        if (changed)
        {
            progress?.Report($"正在更新云图库（{additions.Count} 个文件）…");
            Record(data, pendingKey, new(history?.Revision, before.Library, next.Revision, target,
                recovered == null ? null : recovered with { Confirmed = null }), token);
            store.Publish(next, additions, token);
        }
        progress?.Report("正在更新本机图库…");
        var checkpoint = new SyncHistory(new(next.Revision, target), history);
        gallery.Apply(device, new(before, target, bindings, peer, checkpoint), null, token, verified);
        if (changed || pending != null) Record(data, pendingKey, null, CancellationToken.None);
        var retired = before.Paths.Where(item => !files.ContainsKey(item.Key)).SelectMany(item => item.Value).ToArray();
        if (retired.Length != 0)
        {
            // Only the just-committed revision belongs to this transfer. A failed shell handoff leaves it recoverable.
            var trash = Path.Combine(data, "lan-sync-trash", next.Revision);
            try
            {
                if (Directory.GetFileSystemEntries(trash).Select(Path.GetFileName).ToHashSet().SetEquals(retired))
                    WindowsRecycleBin.Recycle(trash);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            { return $"同步完成，{retired.Length} 张已删除图片保留在图库回收目录。"; }
        }
        return $"同步完成，共 {target.Resources.Length} 张图片。";
    }

    private static SyncMerge Merge(SyncLibrary? baseline, SyncLibrary remote, SyncLibrary local)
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
                var a = left.GetValueOrDefault(prior.Key);
                var b = right.GetValueOrDefault(prior.Key);
                if ((a == null) == (b == null)) continue;
                var kept = (a ?? b)!;
                var ids = a == null ? rightIds : leftIds;
                if (!kept.Keywords.ToHashSet().SetEquals(prior.Keywords) ||
                    !kept.Categories.ToHashSet().SetEquals(prior.Categories.Where(ids.Contains)))
                    throw new IOException("同一张图片在一端被删除、另一端被修改，已暂停同步。");
            }
        }
        return SyncMerge.Reconcile(baseline, remote, local);
    }

    private static void Receive(ICloudStore store, SyncAssets needed, Dictionary<string, string> files,
        string path, CancellationToken token)
    {
        var images = needed.Keys.ToDictionary(k => CloudManifest.Image(files[k]));
        var icons = needed.Icons.ToDictionary(CloudManifest.Icon);
        var resources = new List<object>();
        var categories = new List<object>();
        using var output = File.Create(path);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create);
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
