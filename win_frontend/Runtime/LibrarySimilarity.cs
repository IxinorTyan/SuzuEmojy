using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

internal static class LibrarySimilarity
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly IComparer<string> Scalar = Comparer<string>.Create(LibrarySnapshotReader.CompareNames);
    internal sealed record Feature(string Path, long Size, long MtimeNs, int Width, int Height, long[] Hashes, int Duration)
    {
        [JsonIgnore] internal bool Animated => Hashes.Length == 8;
        internal bool IsCurrent(FileInfo file) => (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
            Size == file.Length && MtimeNs % 100 == 0 && MtimeNs / 100 == file.LastWriteTimeUtc.Ticks - RuntimePrimitives.UnixEpoch.Ticks;
        internal SimilarityImage Image() => new(Path, Width, Height, Size, Duration, Animated);
    }

    internal static SimilarityResult Run(string data, SimilarityScan request, CancellationToken token,
        IProgress<LibraryProgress>? progress)
    {
        if (request.Threshold is < 0 or > 16) throw new ArgumentException("匹配阈值必须为 0–16");
        return Scan(data, request, token, progress);
    }

    internal static SimilarityResult WarmIndex(string data, CancellationToken token) => Scan(data, null, token, null);

    private static SimilarityResult Scan(string data, SimilarityScan? match, CancellationToken token,
        IProgress<LibraryProgress>? progress)
    {
        var files = ScanFiles(data, match?.Scope, token);
        if (match?.Previous is { } previous && Current(files, previous))
            return Match(previous, match, token, progress);
        var paths = files.Select(file => file.FullName).OrderBy(path => path, Scalar).ToArray();
        if (paths.Length == 0) return new([]) { Warnings = [] };
        var cache = Path.Combine(Path.GetFullPath(data), "cache");
        RuntimePrimitives.EnsureNotReparse(cache);
        Directory.CreateDirectory(cache);
        var dbPath = Path.Combine(cache, "similarity-v1.db");
        RuntimePrimitives.EnsureNotReparse(dbPath);
        bool hasCache = File.Exists(dbPath);
        using var db = WindowsSqlite.OpenForWrite(dbPath);
        db.Execute("CREATE TABLE IF NOT EXISTS similarity_v1 (path TEXT PRIMARY KEY, payload TEXT)", token);
        const int readBatch = 256;
        var saved = new Dictionary<string, string?>(StringComparer.Ordinal);
        var features = new Dictionary<string, Feature>(match is null ? 0 : paths.Length, StringComparer.Ordinal);
        var pending = new List<Feature>(32);
        var warnings = new List<string>();
        int failed = 0;
        for (int i = 0; i < paths.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (hasCache && i % readBatch == 0)
            {
                var batch = new string[Math.Min(readBatch, paths.Length - i)];
                Array.Copy(paths, i, batch, 0, batch.Length);
                var slots = string.Join(",", Enumerable.Repeat("?", batch.Length));
                saved.Clear();
                foreach (var row in db.Read($"SELECT path, payload FROM similarity_v1 WHERE path IN ({slots})", 2, token, batch))
                    saved.Add(row[0]!, row[1]);
            }
            string path = paths[i];
            try
            {
                // Check metadata at the time of use, since earlier files can take seconds to decode.
                var feature = ReadCache(saved.GetValueOrDefault(path), path);
                if (feature is null)
                {
                    using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    long modified = checked((RuntimePrimitives.LastWriteTimeUtc(input.SafeFileHandle).Ticks - RuntimePrimitives.UnixEpoch.Ticks) * 100);
                    feature = Extract(path, input, input.Length, modified, token);
                    pending.Add(feature);
                }
                if (match is not null) features.Add(feature.Path, feature);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or
                NotSupportedException or COMException or OverflowException or ArgumentException or InvalidOperationException)
            {
                failed++;
                if (warnings.Count < 5) warnings.Add($"{Path.GetFileName(path)}：无法计算图片特征");
            }
            if (pending.Count == 32) Flush();
            progress?.Report(new("scan", i + 1, paths.Length, null));
        }
        Flush();
        var result = match is null ? new SimilarityResult([]) : Match(features, match, token, progress);
        return result with { Failed = failed, Warnings = warnings.ToArray() };

        void Flush()
        {
            if (pending.Count == 0) return;
            db.Execute("BEGIN IMMEDIATE", token);
            foreach (var item in pending)
                db.Execute("INSERT OR REPLACE INTO similarity_v1 VALUES (?, ?)", token, item.Path, JsonSerializer.Serialize(item, Json));
            db.Execute("COMMIT", token);
            pending.Clear();
        }
    }

    private static SimilarityResult Match(IReadOnlyDictionary<string, Feature> features, SimilarityScan request,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        var selected = features.Values.Where(feature => request.Filter == SimilarityKind.All ||
            feature.Animated == (request.Filter == SimilarityKind.Animated)).ToArray();
        return new(Group(selected, request.Threshold, token, progress)) { Features = features };
    }

    private static bool Current(IEnumerable<FileInfo> files, IReadOnlyDictionary<string, Feature> previous)
    {
        // Directory enumeration already supplies the size and write time used by the v1 cache.
        int count = 0;
        foreach (var file in files)
        {
            if (!previous.TryGetValue(file.FullName, out var feature) || !feature.IsCurrent(file))
                return false;
            count++;
        }
        return count == previous.Count;
    }

    private static IEnumerable<FileInfo> ScanFiles(string data, string? scope, CancellationToken token)
    {
        var root = Path.GetFullPath(data);
        if (Directory.Exists(root)) root = RuntimePrimitives.ExistingPath(root);
        var files = LibrarySnapshotReader.EnumerateImages(root, token);
        if (string.IsNullOrEmpty(scope)) return files;
        if (LibrarySnapshotReader.Reserved(scope!)) return [];
        var groups = new List<(string Name, string? Icon, List<string> Members)>();
        LibrarySnapshotReader.ReadCategories(root, new(), groups, token);
        var members = groups.Where(group => group.Name == scope).SelectMany(group => group.Members)
            .ToHashSet(LibraryImagePaths.Comparer);
        return files.Where(file => members.Contains(file.Name));
    }

    private static Feature Extract(string path, FileStream input, long size, long modified, CancellationToken token)
    {
        int width = 0, height = 0;
        var frames = new List<(long Hash, int Delay)>();
        string? kind = QqCacheScanner.SignatureAtStart(input);
        if (kind == "png" && ApngDecoder.HasAnimationControl(input))
            ApngDecoder.ReadFullFrames(input, token, _ => { }, (pixels, w, h, _, delay) =>
                Add(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4), (int)delay));
        else if (kind == "webp" && NativeWebp.Available)
            NativeWebp.ReadFullFrames(NativeWebp.Read(input, token), token, Add);
        else if (kind == "gif")
        {
            input.Position = 6;
            int w = input.ReadByte() | input.ReadByte() << 8, h = input.ReadByte() | input.ReadByte() << 8;
            Guard(w, h);
            input.Position = 0;
            using var gif = GifPreview.Open(input, Math.Max(w, h), leaveOpen: true);
            if (gif is null)
            {
                input.Position = 0;
                var decoder = new GifBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
                Add(SingleFrameGif.Decode(input, decoder.Frames[0], token) ?? decoder.Frames[0], 0);
            }
            else
            {
                if (gif.FrameCount > 4096) throw new FormatException();
                width = w;
                height = h;
                var delays = Enumerable.Range(0, gif.FrameCount).Select(gif.SimilarityDelay).ToArray();
                var hashes = SampleIndices(delays).Select(index => (Index: index, Hash: 0L)).ToArray();
                int frame = 0;
                for (int sample = 0; sample < hashes.Length; sample++)
                {
                    token.ThrowIfCancellationRequested();
                    var index = hashes[sample].Index;
                    if (sample > 0 && index == hashes[sample - 1].Index)
                    { hashes[sample].Hash = hashes[sample - 1].Hash; continue; }
                    while (frame < index)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!gif.Advance()) throw new FormatException();
                        frame++;
                    }
                    hashes[sample].Hash = Hash(gif.Bitmap);
                }
                return new(path, size, modified, w, h, hashes.Select(item => item.Hash).ToArray(), delays.Sum());
            }
        }
        else
        {
            var bitmap = ResourceIdentityV1.DecodePng(input, token) ?? ResourceIdentityV1.DecodeOtherStill(input, token);
            if (bitmap is not null) Add(bitmap, 0);
        }
        if (frames.Count == 0) throw new FormatException("无法计算图片特征");
        if (frames.Count == 1) return new(path, size, modified, width, height, [frames[0].Hash], 0);
        var timeline = frames.Select(record => record.Delay).ToArray();
        return new(path, size, modified, width, height, SampleIndices(timeline).Select(i => frames[i].Hash).ToArray(), timeline.Sum());

        long Hash(BitmapSource image) => SimilarityV1Hash.Compute(image.Format == PixelFormats.Bgra32 ? image :
            new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0), token);
        void Add(BitmapSource image, int delay)
        {
            Guard(image.PixelWidth, image.PixelHeight);
            width = image.PixelWidth;
            height = image.PixelHeight;
            frames.Add((Hash(image), delay < 20 ? 100 : delay));
        }
        static void Guard(int w, int h)
        {
            if (w is < 1 or > 8192 || h is < 1 or > 8192 || (long)w * h > 16_000_000) throw new FormatException();
        }
    }

    private static int[] SampleIndices(int[] delays)
    {
        long duration = delays.Sum(), end = delays[0];
        var result = new int[8];
        int index = 0;
        for (int sample = 0; sample < result.Length; sample++)
        {
            long time = duration * sample / result.Length;
            while (time >= end && index < delays.Length - 1) end += delays[++index];
            result[sample] = index;
        }
        return result;
    }

    private static Feature? ReadCache(string? payload, string path)
    {
        if (string.IsNullOrEmpty(payload)) return null;
        try
        {
            var feature = JsonSerializer.Deserialize<Feature>(payload!, Json);
            return feature is { Hashes.Length: 1 or 8, Width: > 0, Height: > 0 } &&
                feature.Path == path && feature.IsCurrent(new FileInfo(path)) && feature.Hashes.All(hash => hash >= 0) ? feature : null;
        }
        catch (JsonException) { return null; }
    }

    internal static SimilarityImage[][] Group(IReadOnlyList<Feature> features, int threshold, CancellationToken token,
        IProgress<LibraryProgress>? progress = null)
    {
        var result = new List<SimilarityImage[]>();
        int done = 0;
        foreach (bool animated in new[] { false, true })
        {
            var items = features.Where(item => item.Animated == animated).OrderBy(item => item.Path, Scalar).ToArray();
            var assigned = new bool[items.Length];
            Node? tree = null;
            if (!animated)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (tree is null) tree = new(items[i].Hashes[0], i);
                    else tree.Add(items[i].Hashes[0], i, token);
                }
            }
            for (int anchor = 0; anchor < items.Length; anchor++)
            {
                token.ThrowIfCancellationRequested();
                if (!assigned[anchor])
                {
                    var members = new List<int>();
                    if (animated)
                    {
                        members.Add(anchor);
                        for (int candidate = anchor + 1; candidate < items.Length; candidate++)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!assigned[candidate] && Matches(items[anchor].Hashes, items[candidate].Hashes, threshold)) members.Add(candidate);
                        }
                    }
                    else
                    {
                        tree!.Find(items[anchor].Hashes[0], threshold, assigned, members, token);
                        members.Sort();
                    }
                    if (members.Count > 1)
                    {
                        foreach (int index in members) assigned[index] = true;
                        result.Add(members.Select(index => items[index].Image()).ToArray());
                    }
                }
                done++;
                progress?.Report(new("match", done, features.Count, null));
            }
        }
        return result.ToArray();
    }

    private static bool Matches(long[] a, long[] b, int threshold)
    {
        int misses = 0;
        for (int i = 0; i < 8; i++)
            if (a[i] != b[i] && Distance(a[i], b[i]) > threshold && ++misses > 1) return false;
        return true;
    }

    private static int Distance(long a, long b)
    {
        ulong bits = (ulong)(a ^ b);
#if NETFRAMEWORK
        // Parallel bit count: sum pairs, nibbles, then bytes on runtimes without PopCount.
        bits -= (bits >> 1) & 0x5555555555555555UL;
        bits = (bits & 0x3333333333333333UL) + ((bits >> 2) & 0x3333333333333333UL);
        bits = (bits + (bits >> 4)) & 0x0F0F0F0F0F0F0F0FUL;
        return (int)(unchecked(bits * 0x0101010101010101UL) >> 56);
#else
        return System.Numerics.BitOperations.PopCount(bits);
#endif
    }

    private sealed class Node(long value, int index)
    {
        private readonly long value = value;
        private readonly List<int> indices = [index];
        private readonly Dictionary<int, Node> edges = new();

        internal void Add(long hash, int index, CancellationToken token)
        {
            var node = this;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int edge = Distance(node.value, hash);
                if (edge == 0) { node.indices.Add(index); break; }
                if (node.edges.TryGetValue(edge, out var child)) node = child;
                else { node.edges.Add(edge, new(hash, index)); break; }
            }
        }

        internal void Find(long hash, int threshold, bool[] assigned, List<int> output, CancellationToken token)
        {
            var pending = new Stack<Node>();
            pending.Push(this);
            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                var node = pending.Pop();
                int distance = Distance(node.value, hash);
                if (distance <= threshold)
                    foreach (int i in node.indices)
                        if (!assigned[i]) output.Add(i);
                foreach (var edge in node.edges)
                    if (Math.Abs(edge.Key - distance) <= threshold) pending.Push(edge.Value);
            }
        }
    }
}
