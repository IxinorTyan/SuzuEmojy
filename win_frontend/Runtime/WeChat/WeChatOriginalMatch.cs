using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Original = (string Path, string Name, string? Revision);

namespace SuzuEmojy.Windows.WeChat;

// The native emoji resource ID is the MD5 of the sent file, not necessarily
// the MD5 of WeChat's transcoded cache. Recover an exact local original before
// conversion changes its identity. No perceptual matching or index rewriting.
internal sealed class WeChatOriginalMatch
{
    private readonly Dictionary<string, (string Revision, string Hash)> hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Revision, (int Width, int Height)? Size)> sizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Revision, string Hash)> androidHashes = new(StringComparer.OrdinalIgnoreCase);
    internal int AndroidEncodes { get; private set; }
    internal long HashedBytes { get; private set; }

    // A drop can contain ordinary files without a resource ID. Only load the
    // library on the first valid lookup and never keep the snapshot across drops.
    internal sealed class Batch(string data, CancellationToken token) : IDisposable
    {
        private RuntimePrimitives.DirectoryChanges? changes;
        private LibraryImportIndex? index;
        private List<Original>? files;
        private Candidates? originals, conversions;
        private Dictionary<string, LibraryResourceIngest.KeyReceipt>? receipts;
        internal string Data => data;
        internal CancellationToken Token => token;
        internal Dictionary<string, LibraryResourceIngest.KeyReceipt> Receipts =>
            receipts ??= LibraryResourceIngest.ReadVerifiedKeys(data, token);

        internal (LibraryImportIndex Index, IEnumerable<Original> Files) Read(string id, bool android)
        {
            token.ThrowIfCancellationRequested();
            if (changes?.Unchanged != true)
            {
                changes?.Dispose();
                changes = RuntimePrimitives.DirectoryChanges.Watch(data);
                index = null;
                files = null;
                originals = conversions = null;
                receipts = null;
            }
            index ??= LibraryImportIndex.Read(data, token);
            files ??= Originals(data, token);
            var candidates = android
                ? conversions ??= new(data, index, files, true, token)
                : originals ??= new(data, index, files, false, token);
            return (index, candidates.Find(files, id));
        }

        public void Dispose() => changes?.Dispose();
    }

    // Keep unknown versions in the scan. Merge their positions with all hits in
    // original order: two distinct originals can share a lossy send identity.
    private sealed class Candidates
    {
        private readonly Dictionary<string, List<int>> hits = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<int> pending = [];

        private void Add(string id, int position)
        {
            if (!hits.TryGetValue(id, out var positions)) hits.Add(id, positions = []);
            positions.Add(position);
        }

        internal Candidates(string data, LibraryImportIndex index, List<Original> files, bool android, CancellationToken token)
        {
            Dictionary<string, string>? sends = null;
            for (int i = 0; i < files.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var original = files[i];
                if (original.Revision is null || !index.Files.TryGetValue(original.Name, out var file) ||
                    original.Revision != file.Revision)
                {
                    pending.Add(i);
                    continue;
                }
                if (android)
                {
                    if (file.GifLength is not null) continue;
                    if (!index.Androids.TryGetValue(original.Name, out var identity) || identity.Revision != file.Revision)
                        pending.Add(i);
                    else if (identity.Md5 is not null) Add(identity.Md5, i);
                    continue;
                }
                if (index.Sends.TryGetValue(original.Name, out var sent))
                {
                    sends ??= SendRevisions(data, token);
                    if (sent.SourceRevision != file.Revision || !sends.TryGetValue(sent.GifPath, out var revision) ||
                        revision != sent.GifRevision)
                    {
                        pending.Add(i);
                        continue;
                    }
                    if (!hits.Comparer.Equals(sent.Md5, file.Md5)) Add(sent.Md5, i);
                }
                Add(file.Md5, i);
            }
        }

        internal IEnumerable<Original> Find(List<Original> files, string id)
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

        private static Dictionary<string, string> SendRevisions(string data, CancellationToken token)
        {
            var result = new Dictionary<string, string>(LibraryImagePaths.Comparer);
            var cache = Path.GetFullPath(Path.Combine(data, "cache"));
            var folder = Path.Combine(cache, "gif_output");
            try
            {
                if (!Directory.Exists(folder) || (File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return result;
                foreach (var entry in RuntimePrimitives.DirectoryEntries(folder, token))
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Revision is not null && (entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0)
                        result[Path.Combine(folder, entry.Name)] = entry.Revision;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* A cache that cannot be listed still permits individual lookups. */ }
            return result;
        }
    }

    private static List<Original> Originals(string data, CancellationToken token)
    {
        var images = Path.GetFullPath(Path.Combine(data, "images"));
        var originals = new List<Original>();
        if (!Directory.Exists(images)) return originals;
        foreach (var file in RuntimePrimitives.DirectoryEntries(images, token))
        {
            token.ThrowIfCancellationRequested();
            if ((file.Attributes & FileAttributes.Directory) != 0 || !LibrarySnapshotReader.IsImageName(file.Name)) continue;
            var path = Path.Combine(images, file.Name);
            // For a link the directory describes the link, not the target we open.
            bool link = (file.Attributes & FileAttributes.ReparsePoint) != 0;
            if (!link || File.Exists(path)) originals.Add((path, file.Name, link ? null : file.Revision));
        }
        originals.Sort((a, b) => LibrarySnapshotReader.CompareNames(b.Name, a.Name));
        return originals;
    }

    internal bool TryStageAndroid(string data, string? resourceId, string target, (int Width, int Height) size, CancellationToken token)
    {
        using var batch = new Batch(data, token);
        return TryStageAndroid(batch, resourceId, target, size);
    }

    internal bool TryStageAndroid(Batch batch, string? resourceId, string target, (int Width, int Height) size)
    {
        if (!ValidIdentity(resourceId)) return false;
        var token = batch.Token;
        string? matched = null, revision = null;
        var (index, files) = batch.Read(resourceId!, android: true);
        foreach (var original in files)
        {
            token.ThrowIfCancellationRequested();
            bool currentFile = index.Files.TryGetValue(original.Name, out var file) &&
                LibraryImportIndex.Current(original.Path, original.Revision, file);
            // A verified GIF is never an Android static-to-GIF source, regardless of its extension.
            if (currentFile && file!.GifLength is not null) continue;
            bool indexed = index.Androids.TryGetValue(original.Name, out var identity) &&
                currentFile && identity.Revision == file!.Revision;
            if (indexed && (identity!.Width != size.Width || identity.Height != size.Height ||
                !string.Equals(identity.Md5, resourceId, StringComparison.OrdinalIgnoreCase))) continue;
            using var input = File.Open(original.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            string current = RuntimePrimitives.Revision(input.SafeFileHandle);
            if (indexed && identity!.Revision == current)
            {
                if (Hash(original.Path, input, token) != index.Files[original.Name].Md5) continue;
                if (matched is not null)
                {
                    using var previous = File.OpenRead(matched);
                    if (Hash(matched, previous, token) != Hash(original.Path, input, token)) return false;
                }
                matched = original.Path; revision = current;
                continue;
            }
            if (!sizes.TryGetValue(original.Path, out var metadata) || metadata.Revision != current)
            {
                (int Width, int Height)? dimensions;
                try { dimensions = AndroidStaticGifIdentity.Size(input, token); }
                catch (Exception error) when (DecodeFailure(error)) { dimensions = null; }
                sizes[original.Path] = metadata = (current, dimensions);
            }
            if (metadata.Size != size || size.Width > ushort.MaxValue || size.Height > ushort.MaxValue ||
                (long)size.Width * size.Height > 16_000_000) continue;
            if (!androidHashes.TryGetValue(original.Path, out var sent) || sent.Revision != current)
            {
                try
                {
                    string hash = AndroidStaticGifIdentity.Hash(AndroidStaticGifIdentity.Read(input, token), token);
                    AndroidEncodes++;
                    androidHashes[original.Path] = sent = (current, hash);
                    LibraryImportIndex.RecordAndroid(batch.Data, original.Name, new(current, size.Width, size.Height, hash), token);
                }
                catch (Exception error) when (DecodeFailure(error)) { continue; }
            }
            if (!string.Equals(sent.Hash, resourceId, StringComparison.OrdinalIgnoreCase)) continue;
            if (matched is not null)
            {
                using var previous = File.OpenRead(matched);
                if (Hash(matched, previous, token) != Hash(original.Path, input, token)) return false;
            }
            matched = original.Path; revision = current;
        }
        return Stage(matched, revision, target, token);
    }

    internal bool TryStage(string data, string? resourceId, string target, CancellationToken token)
    {
        using var batch = new Batch(data, token);
        return TryStage(batch, resourceId, target);
    }

    internal bool TryStage(Batch batch, string? resourceId, string target)
    {
        if (!ValidIdentity(resourceId)) return false;
        var token = batch.Token;
        string? matched = null;
        string? revision = null;
        var (index, files) = batch.Read(resourceId!, android: false);
        foreach (var original in files)
        {
            token.ThrowIfCancellationRequested();
            bool durable = index.Files.TryGetValue(original.Name, out var indexedFile) &&
                LibraryImportIndex.Current(original.Path, original.Revision, indexedFile);
            bool changedSend = index.Sends.TryGetValue(original.Name, out var indexedSend) && durable &&
                indexedSend.SourceRevision == indexedFile!.Revision && !LibraryImportIndex.Current(indexedSend);
            bool rawMatch = durable && string.Equals(indexedFile!.Md5, resourceId, StringComparison.OrdinalIgnoreCase);
            if (durable && !rawMatch && !changedSend &&
                !string.Equals(indexedSend?.Md5, resourceId, StringComparison.OrdinalIgnoreCase)) continue;
            using var input = File.Open(original.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            string currentRevision = RuntimePrimitives.Revision(input.SafeFileHandle);
            bool possible;
            if (durable && indexedFile!.Revision == currentRevision)
                possible = rawMatch;
            else
            {
                // Only a version-bound GIF key can rule out a raw file match before hashing.
                possible = !batch.Receipts.TryGetValue(original.Name, out var receipt) || receipt.Revision != currentRevision ||
                    !receipt.Key.StartsWith("f:", StringComparison.Ordinal) ||
                    string.Equals(receipt.Key.Substring(2), resourceId, StringComparison.OrdinalIgnoreCase);
            }
            bool exact = possible && string.Equals(Hash(original.Path, input, token), resourceId, StringComparison.OrdinalIgnoreCase);
            if (!exact)
            {
                string sent = StaticGifCache.CachePath(original.Path, currentRevision, Path.Combine(batch.Data, "cache", "gif_output"));
                if (File.Exists(sent))
                {
                    using var gif = File.Open(sent, FileMode.Open, FileAccess.Read, FileShare.Read);
                    exact = string.Equals(Hash(sent, gif, token), resourceId, StringComparison.OrdinalIgnoreCase);
                }
            }
            if (!exact) continue;
            if (matched is not null)
            {
                using var previous = File.OpenRead(matched);
                // Identical copies are safe; a send-cache collision between
                // different originals must not select an arbitrary original.
                if (Hash(matched, previous, token) != Hash(original.Path, input, token)) return false;
            }
            matched = original.Path; revision = currentRevision;
        }
        return Stage(matched, revision, target, token);
    }

    private static bool ValidIdentity(string? id) => id is { Length: 32 } &&
        System.Text.RegularExpressions.Regex.IsMatch(id, "\\A[0-9a-fA-F]{32}\\z");

    private static bool DecodeFailure(Exception error) => error is FormatException or NotSupportedException or
        ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException;

    private static bool Stage(string? matched, string? revision, string target, CancellationToken token)
    {
        if (matched is null) return false;
        using var source = File.Open(matched, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (RuntimePrimitives.Revision(source.SafeFileHandle) != revision)
            throw new IOException("匹配微信原图时图库文件已变化");
        using var output = File.Create(target);
        var buffer = new byte[65536];
        int count;
        while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
        { token.ThrowIfCancellationRequested(); output.Write(buffer, 0, count); }
        return true;
    }

    private string Hash(string path, FileStream input, CancellationToken token)
    {
        string revision = RuntimePrimitives.Revision(input.SafeFileHandle);
        if (hashes.TryGetValue(path, out var cached) && cached.Revision == revision) return cached.Hash;
        input.Position = 0;
        using var md5 = MD5.Create();
        var buffer = new byte[65536];
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        { token.ThrowIfCancellationRequested(); md5.TransformBlock(buffer, 0, count, null, 0); }
        md5.TransformFinalBlock([], 0, 0);
        HashedBytes += input.Length;
        string hash = BitConverter.ToString(md5.Hash!).Replace("-", "").ToLowerInvariant();
        hashes[path] = (revision, hash);
        return hash;
    }
}
