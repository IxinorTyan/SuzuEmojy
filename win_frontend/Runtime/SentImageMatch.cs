using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

// Additional local lookup only. Keep v1 identities and every original untouched.
// The cache name binds the exact source path AND source revision used by the sender.
internal sealed class SentImageMatch(string root)
{
    private sealed record Version(string Original, string Revision, string Gif, string GifRevision);
    private Dictionary<string, List<Version>>? versions;
    private LibraryImportIndex? persisted;
    internal int FallbackDecodes { get; private set; }

    internal string? Find(string key, Stream contents, IEnumerable<(string Path, string Revision)> originals, CancellationToken token)
    {
        if (!key.StartsWith("p:", System.StringComparison.Ordinal)) return null;
        versions ??= new(System.StringComparer.Ordinal);
        if (!versions.TryGetValue(key, out var candidates))
        {
            candidates = [];
            versions.Add(key, candidates);
            var index = persisted ??= LibraryImportIndex.Read(root, token);
            var indexedMatches = LibraryImportIndex.FindSentPixels(root, key, token);
            string cache = Path.Combine(root, "cache", "gif_output");
            foreach (var original in originals)
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(original.Path);
                if (index.Sends.TryGetValue(name, out var sent) && sent.SourceRevision == original.Revision &&
                    LibraryImportIndex.Current(sent))
                {
                    if (indexedMatches.Contains(name))
                        candidates.Add(new(original.Path, original.Revision, sent.GifPath, sent.GifRevision));
                    continue;
                }
                if (!index.Sends.ContainsKey(name) && index.Files.TryGetValue(name, out var indexedFile) &&
                    indexedFile.Revision == original.Revision) continue;
                string gif = StaticGifCache.CachePath(original.Path, original.Revision, cache);
                if (!File.Exists(gif)) continue;
                using var input = File.OpenRead(gif);
                FallbackDecodes++;
                if (Decode(input, token) is not { } image) continue;
                string identity = ResourceIdentityV1.HashPixels(image, token);
                if (identity == key)
                    candidates.Add(new(original.Path, original.Revision, gif, RuntimePrimitives.Revision(input.SafeFileHandle)));
            }
        }
        if (candidates.Count == 0) return null;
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
