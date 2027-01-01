using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

// Additional local lookup only. Keep v1 identities and every original untouched.
// The cache name binds the exact source path AND source revision used by the sender.
internal sealed class SentImageMatch(string root) : System.IDisposable
{
    private sealed record Version(string Original, string Revision, string Gif, string GifRevision);
    private readonly Dictionary<string, List<Version>> versions = new(System.StringComparer.Ordinal);
    private LibraryImportIndex? persisted;
    private RuntimePrimitives.DirectoryChanges? changes;
    internal int FallbackDecodes { get; private set; }

    public void Dispose() => changes?.Dispose();

    private void Load(IEnumerable<(string Path, string Revision)> originals, CancellationToken token)
    {
        changes?.Dispose();
        changes = null;
        versions.Clear();
        var cache = Path.Combine(root, "cache", "gif_output");
        var index = persisted ??= LibraryImportIndex.Read(root, token);
        if (index.Sends.Count == 0 && !Directory.Exists(cache)) return;

        // Watch the cache, not the whole library: this import also writes new originals.
        changes = RuntimePrimitives.DirectoryChanges.Watch(Path.Combine(root, "cache"));
        var revisions = LibraryImportIndex.SendRevisions(root, token, out bool complete);
        // A sender can publish a GIF while its database update waits for this import.
        var pending = new HashSet<string>(revisions.Keys, LibraryImagePaths.Comparer);
        foreach (var send in index.Sends.Values) pending.Remove(send.GifPath);
        if (!complete)
        {
            // Linked caches can change outside the watched tree.
            changes.Dispose();
            changes = null;
        }
        using var sha = System.Security.Cryptography.SHA256.Create();
        foreach (var original in originals)
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(original.Path);
            if (index.Sends.TryGetValue(name, out var sent) && sent.SourceRevision == original.Revision &&
                (revisions.TryGetValue(sent.GifPath, out var revision) ? revision == sent.GifRevision : LibraryImportIndex.Current(sent)))
            {
                Add(sent.PixelKey, new(original.Path, original.Revision, sent.GifPath, sent.GifRevision));
                continue;
            }
            if (sent is null && complete && pending.Count == 0) continue;
            string gif = StaticGifCache.CachePath(original.Path, original.Revision, cache, sha);
            if (sent is null && complete && !pending.Remove(gif)) continue;
            if (!File.Exists(gif)) continue;
            using var input = File.OpenRead(gif);
            FallbackDecodes++;
            if (Decode(input, token) is not { } image) continue;
            Add(ResourceIdentityV1.HashPixels(image, token),
                new(original.Path, original.Revision, gif, RuntimePrimitives.Revision(input.SafeFileHandle)));
        }

        void Add(string key, Version version)
        {
            // An older index can still point to another directory.
            if (changes is not null && !revisions.ContainsKey(version.Gif))
            {
                changes.Dispose();
                changes = null;
            }
            if (!versions.TryGetValue(key, out var candidates)) versions.Add(key, candidates = []);
            candidates.Add(version);
        }
    }

    internal string? Find(string key, Stream contents, IEnumerable<(string Path, string Revision)> originals, CancellationToken token)
    {
        if (!key.StartsWith("p:", System.StringComparison.Ordinal)) return null;
        token.ThrowIfCancellationRequested();
        if (changes?.Unchanged != true) Load(originals, token);
        if (!versions.TryGetValue(key, out var candidates)) return null;
        var incoming = ResourceIdentityV1.DecodePng(contents, token);
        if (incoming is null) return null;
        string? matched = null;
        foreach (var candidate in candidates)
        {
            using var original = File.OpenRead(candidate.Original);
            if (RuntimePrimitives.Revision(original.SafeFileHandle) != candidate.Revision) continue;
            using var gif = File.OpenRead(candidate.Gif);
            if (RuntimePrimitives.Revision(gif.SafeFileHandle) != candidate.GifRevision) continue;
            if (Decode(gif, token) is { } sent && LibraryContentMatch.Pixels(incoming, sent, token))
            {
                // A lossy conversion can collapse different originals to the same
                // result. Do not choose an original when the relationship is ambiguous.
                if (matched is not null && !LibraryImagePaths.Comparer.Equals(matched, candidate.Original)) return null;
                matched = candidate.Original;
            }
        }
        return matched;
    }

    internal static BitmapSource? Decode(FileStream gif, CancellationToken token)
    {
        if (!GifSyncValidation.Check(gif, token, maximumFrames: 1)) return null;
        gif.Position = 0;
        var decoder = new GifBitmapDecoder(gif, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        return decoder.Frames.Count == 1 && SingleFrameGif.Decode(gif, decoder.Frames[0], token) is { } image
            ? ImportImageSize.Fit(gif, image, token) : null;
    }
}
