using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SuzuEmojy.Windows;

// A secondary local-import lookup, not a replacement for the v1 file identity.
// Compare every encoded GIF byte through its structural trailer. Palettes,
// LZW data, frame rectangles, timing, loop and other extensions remain exact;
// only data outside the completed GIF is excluded. No frame quantization or
// visual-similarity thresholds are involved.
internal sealed class GifContentMatch
{
    private readonly List<(string Path, string Revision)> files = [];
    private readonly LibraryImportIndex.OrderedCandidates positions = new();

    internal GifContentMatch(WindowsSqlite? db, IEnumerable<(string Path, string Revision)> originals, CancellationToken token)
    {
        var identities = LibraryImportIndex.ReadGifIdentities(db, token);
        foreach (var original in originals)
        {
            token.ThrowIfCancellationRequested();
            if (identities.TryGetValue(Path.GetFileName(original.Path), out var receipt) && receipt.Revision == original.Revision)
                Add(original.Path, original.Revision, receipt.Md5);
            else
            {
                positions.IncludeUnindexed(files.Count);
                files.Add(original);
            }
        }
    }

    internal void Add(string path, string revision, string? gifMd5)
    {
        if (gifMd5 is null) return;
        positions.Add(gifMd5, files.Count);
        files.Add((path, revision));
    }

    private readonly Dictionary<string, (string Revision, long? Length)> index =
        new(StringComparer.OrdinalIgnoreCase);
    internal int ParsedCandidates { get; private set; }

    internal string? Find(Stream incoming, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (files.Count == 0 || Length(incoming, token) is not { } delivered) return null;
        string contentHash = LibraryImportIndex.Hash(incoming, delivered, token);
        // Exact GIF matches must also share their prefix. Reject unrelated
        // animations before walking every sub-block in every library file.
        // This is only a filter; structural and full-byte checks still follow.
        int prefixLength = (int)Math.Min(delivered, 4096);
        var prefix = new byte[prefixLength];
        var candidatePrefix = new byte[prefixLength];
        incoming.Position = 0;
        Read(incoming, prefix, prefixLength);
        foreach (var candidate in positions.Find(files, contentHash))
        {
            token.ThrowIfCancellationRequested();
            using var original = File.Open(candidate.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (RuntimePrimitives.Revision(original.SafeFileHandle) != candidate.Revision)
                throw new IOException("导入时图库图片已变化");
            if (original.Length < delivered) continue;
            Read(original, candidatePrefix, prefixLength);
            if (!prefix.AsSpan().SequenceEqual(candidatePrefix)) continue;
            if (!index.TryGetValue(candidate.Path, out var cached) || cached.Revision != candidate.Revision)
            {
                ParsedCandidates++;
                index[candidate.Path] = cached = (candidate.Revision, Length(original, token));
            }
            if (cached.Length == delivered && SameContent(original, incoming, delivered, token))
                return candidate.Path;
        }
        return null;
    }

    private static long? Length(Stream input, CancellationToken token)
    {
        input.Position = 0;
        var signature = new byte[6];
        if (input.Read(signature, 0, signature.Length) != signature.Length ||
            !(signature.AsSpan().SequenceEqual("GIF87a"u8) || signature.AsSpan().SequenceEqual("GIF89a"u8))) return null;
        if (GifSyncValidation.ContentLength(input, token) is not { } length) return null;
        input.Position = length;
        int tail = input.Read(signature, 0, signature.Length);
        // Another (even truncated) GIF is a separate resource, not an opaque suffix.
        if (tail >= 3 && signature.AsSpan(0, 3).SequenceEqual("GIF"u8)) return null;
        return length;
    }

    private static bool SameContent(Stream first, Stream second, long length, CancellationToken token)
    {
        first.Position = second.Position = 0;
        var a = new byte[65536]; var b = new byte[a.Length];
        for (long remaining = length; remaining > 0;)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(remaining, a.Length);
            Read(first, a, count); Read(second, b, count);
            if (!a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count))) return false;
            remaining -= count;
        }
        return true;

    }

    private static void Read(Stream input, byte[] buffer, int count)
    {
        for (int offset = 0; offset < count;)
        {
            int read = input.Read(buffer, offset, count - offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }
}
