using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows;

// Direct local PNGs and animated GIFs use the same transaction
// as v1 ZIP imports; only the byte preparation and UI semantics differ.
internal static class LocalImageImport
{
    internal static LibraryResult? TryRun(string data, string[] paths, string? target,
        CancellationToken token, IProgress<LibraryProgress>? progress, string? ffmpeg = null, Action<string>? rejected = null)
    {
        token.ThrowIfCancellationRequested();
        foreach (var path in paths)
            if (!RuntimePrimitives.IsAbsolutePath(path)) throw new ArgumentException("请选择有效的图片路径。");
        var scan = LocalFolderImport.Run(paths, target, token, progress);
        return TryRunItems(data, scan, token, progress, ffmpeg, rejected);
    }

    internal static LibraryResult? TryRunItems(string data, LocalFolderImport.Scan scan,
        CancellationToken token, IProgress<LibraryProgress>? progress, string? ffmpeg = null, Action<string>? rejected = null,
        bool preserveOriginal = false, ISet<string>? preserveOriginalPaths = null)
    {
        if (token.IsCancellationRequested || scan.Items.Length == 0)
        {
            var empty = new LibraryResult(Warnings: [], Cancelled: token.IsCancellationRequested ? 1 : 0);
            return scan.Stats is { } stats ? new FolderImportResult(empty, stats) : empty;
        }
        var limit = ImportImageSize.Configured(LibrarySnapshotReader.ReadObject(data, "config.json")) ?? ImportImageSize.MaxSide;
        var categoryIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var groups = new List<IngestCategory>();
        var working = Path.Combine(Path.GetTempPath(), $"suzu-native-import-{Guid.NewGuid():N}");
        var files = new List<string>();
        var items = new List<IngestResource>();
        var warnings = new List<string>();
        int failed = 0;
        bool cancelled = false;
        try
        {
            Directory.CreateDirectory(working);
            progress?.Report(new("import", 0, scan.Items.Length, null));
            foreach (var entry in scan.Items)
            {
                if (token.IsCancellationRequested) { cancelled = true; break; }
                var temp = Path.Combine(working, $"{files.Count}.part");
                files.Add(temp);
                try
                {
                    if ((preserveOriginal || preserveOriginalPaths?.Contains(entry.Path) == true
                        ? PrepareOriginal(entry.Path, temp, token) : Prepare(entry.Path, temp, [], token, ffmpeg, limit: limit)) is not { } item)
                    {
                        failed++;
                        rejected?.Invoke(entry.Path);
                        if (warnings.Count < 5) warnings.Add($"{Path.GetFileName(entry.Path)}：无法清洗此图片");
                        continue;
                    }
                    if (entry.Category is { } name)
                    {
                        if (!categoryIds.TryGetValue(name, out int id))
                        {
                            id = categoryIds.Count + 1;
                            categoryIds.Add(name, id);
                            groups.Add(new(id, name));
                        }
                        item = item with { Categories = [id] };
                    }
                    items.Add(item);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                { cancelled = true; break; }
            }
            if (items.Count == 0)
            {
                progress?.Report(new("import", failed, scan.Items.Length, null));
                return WithStats(new(Failed: failed, Warnings: warnings.ToArray(), Cancelled: cancelled ? 1 : 0));
            }
            var imported = LibraryResourceIngest.TryRun(data, new(items.ToArray(), groups.ToArray(), Promote: true),
                cancelled ? CancellationToken.None : token, new IntakeProgress(progress, failed, scan.Items.Length));
            return imported is null ? null : WithStats(imported with { Cancelled = cancelled ? 1 : imported.Cancelled,
                Failed = imported.Failed + failed, Warnings = [.. imported.Warnings ?? [], .. warnings] });

            LibraryResult WithStats(LibraryResult result) => scan.Stats is { } stats ? new FolderImportResult(result, stats with
            {
                Issues = [.. System.Linq.Enumerable.Take(System.Linq.Enumerable.Concat(stats.Issues, warnings), 10)],
                IssueCount = stats.IssueCount + failed
            }) : result;
        }
        finally
        {
            foreach (var file in files) RuntimePrimitives.DiscardTemporaryFile(file);
            try { if (Directory.Exists(working)) Directory.Delete(working); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private sealed class IntakeProgress(IProgress<LibraryProgress>? target, int rejected, int total) : IProgress<LibraryProgress>
    {
        public void Report(LibraryProgress value) => target?.Report(value with { Current = value.Current + rejected, Total = total });
    }

    // Only for an exact, byte-verified existing library original. Legacy
    // one-frame GIFs must not become a new PNG during duplicate routing.
    private static IngestResource? PrepareOriginal(string original, string staged, CancellationToken token)
    {
        using var input = File.Open(original, FileMode.Open, FileAccess.Read, FileShare.Read);
        string? key = ResourceIdentityV1.TryRead(input, token);
        if (key is null) return null;
        input.Position = 0;
        using var output = File.Open(staged, FileMode.CreateNew, FileAccess.ReadWrite);
        using var md5 = MD5.Create();
        var buffer = new byte[65536];
        uint crc = Crc32.Start;
        int count;
        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            output.Write(buffer, 0, count); crc = Crc32.Update(crc, buffer.AsSpan(0, count));
            md5.TransformBlock(buffer, 0, count, null, 0);
        }
        md5.TransformFinalBlock([], 0, 0);
        string hash = BitConverter.ToString(md5.Hash!).Replace("-", "").ToLowerInvariant();
        return new(new(output.Length, Crc32.Finish(crc), () => File.OpenRead(staged)), Path.GetFileName(original), key, hash, 0, [], []);
    }

    internal enum RefurbishImage { Unreadable, Animation, WithinLimit, Oversized }

    internal static bool OversizedGif(Stream input)
    {
        var header = new byte[10];
        return input.Read(header, 0, header.Length) == header.Length &&
            (header.AsSpan().StartsWith("GIF87a"u8) || header.AsSpan().StartsWith("GIF89a"u8)) &&
            Math.Max(BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6)),
                BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(8))) > ImportImageSize.MaxSide;
    }

    internal static RefurbishImage InspectForRefurbish(string original, CancellationToken token)
    {
        var extension = Path.GetExtension(original).ToLowerInvariant();
        if (extension is ".webm" or ".tgs") return RefurbishImage.Animation;
        using (var input = File.OpenRead(original))
        {
            if (extension == ".gif")
            {
                if (OversizedGif(input))
                    return GifSyncValidation.Check(input, token) ? RefurbishImage.Oversized : RefurbishImage.Unreadable;
                if (GifSyncValidation.Check(input, token, maximumFrames: 1)) return RefurbishImage.WithinLimit;
                return GifSyncValidation.Check(input, token) ? RefurbishImage.Animation : RefurbishImage.Unreadable;
            }
            try
            {
                if ((extension is ".png" or ".apng") && ApngDecoder.HasAnimationControl(input)) return RefurbishImage.Animation;
                if (extension == ".webp")
                {
                    if (!NativeWebp.Available || NativeWebp.Dimensions(input, token) is not { } webp)
                        return RefurbishImage.Unreadable;
                    return webp.Animated ? RefurbishImage.Animation : Bounds(webp.Width, webp.Height);
                }
                input.Position = 0;
                var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.OnDemand);
                return decoder.Frames.Count == 1 ? Bounds(decoder.Frames[0].PixelWidth, decoder.Frames[0].PixelHeight) : RefurbishImage.Unreadable;
            }
            catch (Exception error) when (error is FormatException or NotSupportedException or ArgumentException or COMException)
            { return RefurbishImage.Unreadable; }
        }

        static RefurbishImage Bounds(int width, int height) => width <= 0 || height <= 0 ? RefurbishImage.Unreadable :
            Math.Max(width, height) > ImportImageSize.MaxSide ? RefurbishImage.Oversized : RefurbishImage.WithinLimit;
    }

    internal static IngestResource? PrepareForRefurbish(string original, string staged, CancellationToken token) =>
        Prepare(original, staged, [], token, failOnIo: true, oversizedOnly: true);

    internal static IngestResource? Prepare(string original, string staged, int[] categories, CancellationToken token,
        string? ffmpeg = null, bool keepGif = false, bool failOnIo = false, bool oversizedOnly = false, int limit = ImportImageSize.MaxSide)
    {
        try
        {
            using var input = File.Open(original, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (ffmpeg is not null && StickerVideoConverter.IsWebm(input))
                return StickerVideoConverter.Clean(ffmpeg, original, (output, animated) =>
                    Prepare(output, staged, categories, token, keepGif: animated, limit: limit), token);
            if (LegacyAnimatedGif.Available && NativeLottie.Available && NativeLottie.LooksCompressed(input))
                return PrepareGif(NativeLottie.Gif(NativeWebp.Read(input, token), token), keep: false);
            if (ApngDecoder.HasAnimationControl(input))
                return LegacyAnimatedGif.Available ? PrepareGif(LegacyAnimatedGif.FromApng(input, token), keep: true) : null;
            input.Position = 0;
            var kind = QqCacheScanner.SignatureAtStart(input);
            bool gif = kind == "gif";
            bool animated = false;
            bool needsOriginal = false;
            string? key = null;
            int longest;
            BitmapSource? image = null;
            if (gif)
            {
                var decoder = new GifBitmapDecoder(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
                if (decoder.Frames.Count == 0) return null;
                var size = ImageDetails.Read(input, decoder);
                longest = Math.Max(size.Width, size.Height);
                animated = keepGif || decoder.Frames.Count > 1 || !GifSyncValidation.Check(input, token, maximumFrames: 1);
                if (!animated)
                {
                    if (longest <= limit) image = SingleFrameGif.Decode(input, decoder.Frames[0], token);
                    needsOriginal = true;
                }
            }
            else if (kind == "webp" && NativeWebp.Available && NativeWebp.Dimensions(input, token) is { } webp)
            {
                if (webp.Animated) return PrepareGif(NativeWebp.Gif(NativeWebp.Read(input, token), token), keep: true);
                longest = Math.Max(webp.Width, webp.Height);
            }
            else
            {
                var details = ImageDetails.Read(input, token);
                longest = Math.Max(details.Width, details.Height);
            }
            if (oversizedOnly && longest <= limit) return null;
            using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            if (longest > limit)
            {
                var resized = ImportImageSize.Resize(original, limit, animated, token);
                output.Write(resized, 0, resized.Length);
                needsOriginal = true;
                if (!animated)
                {
                    key = ResourceIdentityV1.TryRead(output, token);
                    if (key is null) return null;
                }
            }
            else if (animated)
            {
                input.Position = 0;
                var bytes = new byte[128 * 1024];
                int count;
                while ((count = input.Read(bytes, 0, bytes.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    output.Write(bytes, 0, count);
                }
            }
            else
            {
                input.Position = 0;
                if (kind == "webp" && NativeWebp.Available) image = NativeWebp.Still(NativeWebp.Read(input, token), token);
                else if (!gif) image = ResourceIdentityV1.DecodePng(input, token) ?? ResourceIdentityV1.DecodeOtherStill(input, token);
                if (image is null) return null;
                int stride = image.PixelWidth * 4;
                var pixels = new byte[stride * image.PixelHeight];
                image.CopyPixels(pixels, stride, 0);
                token.ThrowIfCancellationRequested();
                // Create a new frame, not an encoder copy of the source.
                // EXIF, text chunks, and profiles stay outside the clean image.
                var clean = BitmapSource.Create(image.PixelWidth, image.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
                key = ResourceIdentityV1.HashPixels(clean, token);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(clean));
                encoder.Save(output);
                output.Flush();
                // The final encoding must not change the actual v1 identity.
                if (ResourceIdentityV1.TryRead(output, token) != key) return null;
            }
            output.Flush();
            output.Position = 0;
            using var md5 = MD5.Create();
            var buffer = new byte[128 * 1024];
            int read;
            uint crc = Crc32.Start;
            while ((read = output.Read(buffer, 0, buffer.Length)) != 0)
            {
                token.ThrowIfCancellationRequested();
                crc = Crc32.Update(crc, buffer.AsSpan(0, read));
                md5.TransformBlock(buffer, 0, read, null, 0);
            }
            md5.TransformFinalBlock([], 0, 0);
            string fileHash = BitConverter.ToString(md5.Hash!).Replace("-", "").ToLowerInvariant();
            key ??= "f:" + fileHash;
            string name = DateTime.Now.ToString("yyyyMMddHHmmssffffff", CultureInfo.InvariantCulture) + (animated ? ".gif" : ".png");
            return new(new(output.Length, Crc32.Finish(crc), () => File.OpenRead(staged)), name, key, fileHash, 0, [], categories,
                needsOriginal && !failOnIo ? (original, RuntimePrimitives.Revision(input.SafeFileHandle)) : null);

            IngestResource? PrepareGif(byte[] bytes, bool keep)
            {
                var temporary = staged + ".gif";
                try
                {
                    using (var converted = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                        converted.Write(bytes, 0, bytes.Length);
                    return Prepare(temporary, staged, categories, token, keepGif: keep, limit: limit);
                }
                finally { RuntimePrimitives.DiscardTemporaryFile(temporary); }
            }
        }
        catch (System.Runtime.InteropServices.COMException error) when (failOnIo &&
            error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80030070))
        { throw new IOException("空间不足，图库翻新未完成。", error); }
        catch (Exception error) when ((!failOnIo && (error is IOException or UnauthorizedAccessException)) ||
            error is FormatException or NotSupportedException or ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        { return null; }
    }
}
