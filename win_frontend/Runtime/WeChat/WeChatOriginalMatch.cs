using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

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

    internal bool TryStageAndroid(string data, string? resourceId, string target, (int Width, int Height) size, CancellationToken token)
    {
        if (!ValidIdentity(resourceId)) return false;
        string? matched = null, revision = null;
        var index = LibraryImportIndex.Read(data, token);
        var indexedMatches = LibraryImportIndex.FindAndroid(data, resourceId!, size.Width, size.Height, token);
        foreach (var original in LibrarySnapshotReader.ImageFiles(data, token))
        {
            token.ThrowIfCancellationRequested();
            bool indexed = index.Androids.TryGetValue(original.Name, out var identity) &&
                index.Files.TryGetValue(original.Name, out var file) && identity.Revision == file.Revision &&
                LibraryImportIndex.Current(new FileInfo(original.Path), file);
            if (indexed && !indexedMatches.Contains(original.Name)) continue;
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
                    LibraryImportIndex.RecordAndroid(data, original.Name, new(current, size.Width, size.Height, hash), token);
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
        if (!ValidIdentity(resourceId)) return false;
        string? matched = null;
        string? revision = null;
        var index = LibraryImportIndex.Read(data, token);
        var indexedMatches = LibraryImportIndex.FindRaw(data, resourceId!, token);
        var receipts = LibraryResourceIngest.ReadVerifiedKeys(data, token);
        var candidates = LibrarySnapshotReader.ImageFiles(data, token);
        foreach (var original in candidates)
        {
            token.ThrowIfCancellationRequested();
            bool durable = index.Files.TryGetValue(original.Name, out var indexedFile) &&
                LibraryImportIndex.Current(new FileInfo(original.Path), indexedFile);
            bool changedSend = index.Sends.TryGetValue(original.Name, out var indexedSend) && durable &&
                indexedSend.SourceRevision == indexedFile!.Revision && !LibraryImportIndex.Current(indexedSend);
            if (durable && !changedSend && !indexedMatches.Contains(original.Name)) continue;
            using var input = File.Open(original.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            string currentRevision = RuntimePrimitives.Revision(input.SafeFileHandle);
            // f: is the MD5 of the complete file, unlike p: pixel identities.
            // Reuse the same size/time-verified receipts as normal ingestion;
            // only a possible hit needs its actual bytes hashed again.
            bool indexed = receipts.TryGetValue(original.Name, out var receipt) &&
                receipt.Key.StartsWith("f:", StringComparison.Ordinal) && receipt.Size == input.Length &&
                receipt.Modified == checked((RuntimePrimitives.LastWriteTimeUtc(input.SafeFileHandle).Ticks - RuntimePrimitives.UnixEpoch.Ticks) * 100);
            bool possible = durable
                ? string.Equals(indexedFile!.Md5, resourceId, StringComparison.OrdinalIgnoreCase)
                : !indexed || string.Equals(receipt.Key.Substring(2), resourceId, StringComparison.OrdinalIgnoreCase);
            bool exact = possible && string.Equals(Hash(original.Path, input, token), resourceId, StringComparison.OrdinalIgnoreCase);
            if (!exact)
            {
                string sent = StaticGifCache.CachePath(original.Path, currentRevision, Path.Combine(data, "cache", "gif_output"));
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
