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

    internal string? Find(string key, Stream contents, IEnumerable<(string Path, string Revision)> originals, CancellationToken token)
    {
        if (!key.StartsWith("p:", System.StringComparison.Ordinal)) return null;
        if (versions is null)
        {
            versions = new(System.StringComparer.Ordinal);
            string cache = Path.Combine(root, "cache", "gif_output");
            foreach (var original in originals)
            {
                token.ThrowIfCancellationRequested();
                string gif = StaticGifCache.CachePath(original.Path, original.Revision, cache);
                if (!File.Exists(gif)) continue;
                using var input = File.OpenRead(gif);
                if (Decode(input, token) is not { } image) continue;
                string identity = ResourceIdentityV1.HashPixels(image, token);
                if (!versions.TryGetValue(identity, out var matches)) versions.Add(identity, matches = []);
                matches.Add(new(original.Path, original.Revision, gif, RuntimePrimitives.Revision(input.SafeFileHandle)));
            }
        }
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

    private static BitmapSource? Decode(Stream gif, CancellationToken token)
    {
        if (!GifSyncValidation.Check(gif, token, maximumFrames: 1)) return null;
        gif.Position = 0;
        var decoder = new GifBitmapDecoder(gif, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        return decoder.Frames.Count == 1 && SingleFrameGif.Decode(gif, decoder.Frames[0], token) is { } image
            ? ImportImageSize.Fit(image) : null;
    }
}
