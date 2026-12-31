using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows.WeChat;

// Writes use the library lane; previews read published immutable assets in their
// own lanes. Neither keys nor account identities are persisted.
internal sealed class WeChatStickerOperations : IDisposable
{
    private sealed record Asset(string Id, string Path, string Preview, string Extension, int Width, int Height, bool Animated);
    private static readonly LibraryResult Empty = new();
    private readonly Dictionary<string, EmoticonCache> keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Asset> assets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Stamp, string[] Ids, string[] Warnings)> indexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly WeChatOriginalMatch originals = new();
    private readonly Func<string, Action<string>, CancellationToken, EmoticonCache> open;
    private readonly Func<string?, Account[]> discover;
    private readonly Func<string, string, CancellationToken, byte[]> downloadOriginal;
    private string processStamp = "";
    private string? working;
    internal WeChatStickerOperations(Func<string, Action<string>, CancellationToken, EmoticonCache>? open = null,
        Func<string?, Account[]>? discover = null,
        Func<string, string, CancellationToken, byte[]>? downloadOriginal = null)
    {
        this.open = open ?? EmoticonCache.Open;
        this.discover = discover ?? AccountDiscovery.Find;
        this.downloadOriginal = downloadOriginal ?? WeChatOriginalDownload.Read;
    }
    internal int KeyReads { get; private set; }
    internal int ScannedFiles { get; private set; }
    internal int DropFileReads { get; private set; }
    internal Action<string>? Diagnostics { get; set; }
    private string Working => working ??= Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
        "suzu-wechat-" + Guid.NewGuid().ToString("N"))).FullName;

    internal LibraryResult Run(string data, LibraryCommand request, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        try
        {
            if (request is WeChatDropImport drop)
                return ImportDrop(data, drop.Files, drop.Category, ffmpeg, token, progress);
            var command = (CacheCommand)request;
            if (command.Operation == CacheOperation.Discover)
            {
                var accounts = discover(command.Folder);
                var sources = accounts.Select(account => new ExternalAccount(account.Name,
                    [new("all", "全部表情"), new("chat", "聊天表情"), new("personal", "个人表情"), new("store", "商店表情")])).ToArray();
                return new DiscoveryResult(sources) { Destination = command.Folder ?? (accounts.FirstOrDefault() is { } first
                    ? System.IO.Path.GetDirectoryName(first.Path) : null) };
            }
            if (command.Operation is CacheOperation.Previews or CacheOperation.Detail)
            {
                var previews = new List<ExternalPreview>();
                foreach (var item in (command.Items ?? []).Take(command.Operation == CacheOperation.Detail ? 1 : 18))
                {
                    token.ThrowIfCancellationRequested();
                    if (!assets.TryGetValue(item.Id, out var asset)) continue;
                    string path = command.Operation == CacheOperation.Detail ? Materialize(asset, "auto", ffmpeg, token) : asset.Preview;
                    using var stream = File.OpenRead(path);
                    previews.Add(StickerPreviewMedia.Read(item.Id, stream, Path.GetExtension(path).TrimStart('.'),
                        command.Operation == CacheOperation.Detail, token));
                }
                return new StickerPreviewResult(previews.ToArray());
            }
            if (command.Operation == CacheOperation.Scan)
            {
                var account = discover(command.Folder).Single(a => a.Name == command.Account);
                var (ids, warnings) = Scan(account, command.Kind, ffmpeg, token, progress);
                return new StickerListResult(ids.Select((id, i) => Describe(assets[id], i)).ToArray())
                    { Count = ids.Length, Failed = warnings.Length, Warnings = warnings };
            }
            if (command.Operation == CacheOperation.Import)
                return Import(data, command.SelectedIds ?? [], command.Category, ffmpeg, token, progress);
            if (command.Operation == CacheOperation.Export) return Export(data, command, ffmpeg, token, progress);
            throw new ArgumentException("未知的微信操作");
        }
        catch (Exception error) when (MediaFailure(error)) { return Empty with { Error = error.Message }; }
    }

    private LibraryResult Export(string data, CacheCommand command, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        string destination = Path.GetFullPath(command.Destination!);
        if (RuntimePrimitives.IsWithin(data, destination) || discover(command.Folder)
            .Any(account => RuntimePrimitives.IsWithin(Path.GetDirectoryName(account.Path)!, destination)))
            throw new ArgumentException("请选择图库和微信数据目录以外的导出目录");
        Directory.CreateDirectory(destination);
        int saved = 0, skipped = 0, failed = 0, processed = 0;
        var warnings = new List<string>();
        var items = command.Items ?? [];
        try
        {
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    string source = Materialize(assets[item.Id], command.OutputFormat ?? "auto", ffmpeg, token);
                    string target = Path.Combine(destination, item.Id + Path.GetExtension(source));
                    if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(source)))
                        skipped++;
                    else
                    {
                        int suffix = 2;
                        while (File.Exists(target)) target = Path.Combine(destination, item.Id + "-" + suffix++ + Path.GetExtension(source));
                        File.Copy(source, target, false);
                        saved++;
                    }
                }
                catch (Exception error) when (MediaFailure(error)) { failed++; warnings.Add(item.Label + "：" + error.Message); }
                progress?.Report(new("qq_export", ++processed, items.Length, null));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return Empty with { Count = saved, Skipped = skipped, Failed = failed, Destination = destination, Warnings = warnings.ToArray(), Cancelled = items.Length - processed }; }
        return Empty with { Count = saved, Skipped = skipped, Failed = failed, Destination = destination, Warnings = warnings.ToArray() };
    }

    private LibraryResult Import(string data, string[] ids, string? category, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
        => LocalImageImport.TryRun(data, ids.Select(id => Materialize(assets[id], "auto", ffmpeg, token)).ToArray(), category,
            token, progress, ffmpeg) ?? Empty with { Error = "微信表情导入失败" };

    internal LibraryResult? TryImportOriginal(string data, string identity, string? category,
        CancellationToken token, IProgress<LibraryProgress>? progress, string? deliveredPath = null)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Working, "original-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string staged = Path.Combine(folder, "original");
            using var batch = new WeChatOriginalMatch.Batch(data, token);
            bool matched = originals.TryStage(batch, identity, staged);
            Diagnostics?.Invoke($"微信原始身份：{identity}，图库 {data}，精确原图匹配 {matched}。");
            if (!matched && deliveredPath is not null)
            {
                using var input = File.OpenRead(deliveredPath);
                if (AndroidStaticGifIdentity.DeliveredSize(input, token) is { } size)
                    matched = MatchAndroid(batch, identity, staged, size);
            }
            return matched ? LocalImageImport.TryRunItems(data,
                new([new(staged, LocalFolderImport.Category(category))], null), token, progress, preserveOriginal: true) : null;
        }
        finally { Directory.Delete(folder, true); }
    }

    private bool MatchAndroid(WeChatOriginalMatch.Batch batch, string? identity, string staged, (int Width, int Height) size)
    {
        int before = originals.AndroidEncodes;
        bool matched = originals.TryStageAndroid(batch, identity, staged, size);
        Diagnostics?.Invoke($"Android 单帧 GIF 身份：{identity ?? "无资源标识"}，尺寸 {size.Width}×{size.Height}，精确匹配 {matched}，本次编码 {originals.AndroidEncodes - before} 张。");
        return matched;
    }

    private LibraryResult ImportDrop(string data, WeChatDropFile[] files, string? category, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        if (files.Length == 0) return Empty with { Error = "未取得本次微信表情原图。" };
        RefreshProcesses();
        var paths = new List<string>();
        using var batch = new WeChatOriginalMatch.Batch(data, token);
        var matchedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        string folder = Directory.CreateDirectory(Path.Combine(Working, "drop-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (file.Error is not null) throw new InvalidDataException(file.Error);
                    string original = Path.Combine(folder, paths.Count + ".original");
                    if (originals.TryStage(batch, file.ResourceId, original))
                    {
                        Diagnostics?.Invoke($"微信私有拖拽：{file.ResourceId}，精确原图匹配成功，未解密或转码。");
                        paths.Add(original);
                        matchedPaths.Add(original);
                        continue;
                    }
                    Diagnostics?.Invoke($"微信私有拖拽：{file.ResourceId ?? "无资源标识"}，图库 {data}，无精确原图匹配。");
                    byte[] bytes;
                    if (file.Bytes is not null) bytes = file.Bytes;
                    else
                    {
                        using var input = new FileStream(file.Source!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var content = new MemoryStream(); input.CopyTo(content); bytes = content.ToArray(); DropFileReads++;
                    }
                    if (Diagnostics is not null) TracePayload("读取缓存", bytes);
                    if (EmoticonCache.Format(bytes) is null && ImageBytes.LegacyXor(bytes) is { } legacy)
                    { bytes = legacy; TracePayload("XOR 解码", bytes); }
                    if (EmoticonCache.Format(bytes) is null)
                    {
                        if (bytes.AsSpan().StartsWith(new byte[] { 7, 8, 0x56, 0x32 }))
                            throw new InvalidDataException("当前拖入的是微信 V2 聊天图片缓存，无法按表情格式解密。");
                        // Native capture can identify an isolated process root
                        // that is absent from the global WeChat configuration.
                        var accounts = file.Account is not null ? new[] { new Account(file.Account) } :
                            discover(null).OrderByDescending(account => file.Source is not null &&
                                RuntimePrimitives.IsWithin(account.Path, file.Source)).ToArray();
                        byte[]? decoded = null;
                        foreach (var account in accounts)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                if (!keys.TryGetValue(account.Path, out var cache))
                                {
                                    progress?.Report(new("wx_key", 0, 0, "正在读取当前会话的微信表情解密信息…"));
                                    KeyReads++;
                                    cache = open(account.Path, _ => { }, token); keys.Add(account.Path, cache);
                                }
                                var candidate = cache.ReadBytes(bytes);
                                if (EmoticonCache.Format(candidate) is not null) { decoded = candidate; break; }
                            }
                            catch (Exception error) when (MediaFailure(error)) { warnings.Add(account.Name + "：" + error.Message); }
                        }
                        bytes = decoded ?? throw new InvalidDataException("拖出的数据不是可解码的微信表情缓存；未进行全库查找或预览匹配。");
                        TracePayload("AES 解密", bytes);
                    }
                    string extension = EmoticonCache.Format(bytes)!;
                    if (extension == ".wxgf" && file.OriginalUrl is { } originalUrl && file.ResourceId is { } originalId)
                    {
                        bytes = WeChatOriginalDownload.Verify(downloadOriginal(originalUrl, originalId, token), originalId);
                        extension = EmoticonCache.Format(bytes)!;
                        Diagnostics?.Invoke($"微信原图：已取得与本次消息 MD5 一致的 {extension}，长度 {bytes.Length}；未使用有损 WXGF 缓存。");
                    }
                    Diagnostics?.Invoke($"微信原始数据：{file.ResourceId ?? "无资源标识"}，格式 {extension}，长度 {bytes.Length}。");
                    if (extension == ".gif")
                    {
                        var parts = GifContainer.Split(bytes);
                        if (parts.Count != 1) throw new InvalidDataException("拖出的文件包含多个表情，缺少当前表情标识，不能确定要导入哪张。");
                    }
                    string path = Path.Combine(folder, paths.Count + extension);
                    File.WriteAllBytes(path, bytes);
                    if (extension == ".wxgf")
                    {
                        var container = new WxgfContainer(bytes);
                        if (container.Frames.Length == 1 && MatchAndroid(batch, file.ResourceId, original,
                            (container.Width, container.Height)))
                        {
                            paths.Add(original); matchedPaths.Add(original); continue;
                        }
                        path = ConvertWxgf(path, ffmpeg, token);
                        if (Diagnostics is not null) TracePayload("WXGF 还原", File.ReadAllBytes(path));
                    }
                    else if (extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif")
                    {
                        using var input = File.OpenRead(path);
                        if (AndroidStaticGifIdentity.DeliveredSize(input, token) is { } size && MatchAndroid(batch, file.ResourceId, original, size))
                        { paths.Add(original); matchedPaths.Add(original); continue; }
                    }
                    paths.Add(path);
                }
                catch (Exception error) when (MediaFailure(error)) { warnings.Add(file.Name + "：" + error.Message); }
            }
            var result = LocalImageImport.TryRunItems(data,
                new(paths.Select(path => new LocalFolderImport.Item(path, LocalFolderImport.Category(category))).ToArray(), null),
                token, progress, ffmpeg, preserveOriginalPaths: matchedPaths) ?? Empty;
            return result with { Failed = result.Failed + files.Length - paths.Count,
                Warnings = (result.Warnings ?? []).Concat(warnings).ToArray() };
        }
        finally { Directory.Delete(folder, true); }

        void TracePayload(string stage, byte[] bytes)
        {
            if (Diagnostics is null) return;
            using var md5 = MD5.Create();
            string hash = BitConverter.ToString(md5.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            Diagnostics($"微信处理阶段 {stage}：格式 {EmoticonCache.Format(bytes) ?? "加密或未知"}，长度 {bytes.Length}，MD5 {hash}。");
        }
    }

    private (string[] Ids, string[] Warnings) Scan(Account account, string kind, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        RefreshProcesses();
        if (!keys.TryGetValue(account.Path, out var cache))
        {
            KeyReads++;
            cache = open(account.Path, detail => progress?.Report(new("wx_key", 0, 0, detail)), token);
            keys.Add(account.Path, cache);
        }
        string[] files = cache.Files().Where(path => path.IndexOf("Thumb", StringComparison.OrdinalIgnoreCase) < 0)
            .Where(path => kind == "all" || KindOf(account.Path, path) == kind).OrderByDescending(File.GetLastWriteTimeUtc).ToArray();
        string stamp = string.Join(";", files.Select(path => path + ":" + new FileInfo(path).Length + ":" + File.GetLastWriteTimeUtc(path).Ticks));
        string indexKey = account.Path + "|" + kind;
        if (indexes.TryGetValue(indexKey, out var previous) && previous.Stamp == stamp && previous.Warnings.Length == 0)
            return (previous.Ids, previous.Warnings);
        var found = new HashSet<string>(StringComparer.Ordinal);
        var warnings = new List<string>();
        for (int i = 0; i < files.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ScannedFiles++;
                byte[] container = cache.Read(files[i]);
                List<byte[]> parts = EmoticonCache.Format(container) == ".gif" ? GifContainer.Split(container) : [container];
                foreach (var bytes in parts)
                {
                    token.ThrowIfCancellationRequested();
                    using var sha = SHA256.Create();
                    string id = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                    if (!assets.ContainsKey(id))
                    {
                        string extension = EmoticonCache.Format(bytes) ?? throw new InvalidDataException("未识别的微信表情格式");
                        string raw = Path.Combine(Working, id + extension);
                        File.WriteAllBytes(raw, bytes);
                        string preview = extension == ".wxgf" ? ConvertWxgf(raw, ffmpeg, token, still: true) : raw;
                        bool animated;
                        int width, height;
                        if (extension == ".webp")
                        {
                            using var input = File.OpenRead(raw);
                            var size = NativeWebp.Dimensions(input, token) ?? throw new InvalidDataException("缺少内置 WebP 解码器");
                            width = size.Width; height = size.Height; animated = size.Animated;
                        }
                        else
                        {
                            using var input = File.OpenRead(preview);
                            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                            width = decoder.Frames[0].PixelWidth; height = decoder.Frames[0].PixelHeight;
                            animated = extension == ".wxgf" ? new WxgfContainer(bytes).Frames.Length > 1 :
                                decoder.Frames.Count > 1 || extension == ".png" && ApngDecoder.HasAnimationControl(input);
                        }
                        assets.TryAdd(id, new(id, raw, preview, extension, width, height, animated));
                    }
                    found.Add(id);
                }
            }
            catch (Exception error) when (MediaFailure(error)) { warnings.Add(Path.GetFileName(files[i]) + "：" + error.Message); }
            progress?.Report(new("wx_scan", i + 1, files.Length, $"正在扫描微信表情：{i + 1} / {files.Length}"));
        }
        string[] ids = found.ToArray();
        indexes[indexKey] = (stamp, ids, warnings.ToArray());
        return (ids, warnings.ToArray());
    }

    private void RefreshProcesses()
    {
        string stamp = string.Join(";", Process.GetProcessesByName("Weixin").Select(process =>
        {
            using (process) return process.Id + ":" + process.StartTime.Ticks;
        }).OrderBy(value => value, StringComparer.Ordinal));
        if (stamp == processStamp) return;
        keys.Clear(); indexes.Clear(); processStamp = stamp;
    }

    private static ExternalSticker Describe(Asset item, int index) => new(item.Id, index,
        item.Id.Substring(0, 12), Animated: item.Animated, Width: item.Width, Height: item.Height);

    private static string KindOf(string account, string path) => path.StartsWith(Path.Combine(account, "cache") + Path.DirectorySeparatorChar,
        StringComparison.OrdinalIgnoreCase) ? "chat" : path.IndexOf("PersistStore", StringComparison.OrdinalIgnoreCase) >= 0 ? "store" : "personal";

    private static string Materialize(Asset asset, string format, string? ffmpeg, CancellationToken token)
    {
        lock (asset)
        {
            token.ThrowIfCancellationRequested();
            return MaterializeCore(asset, format, ffmpeg, token);
        }
    }

    private static string MaterializeCore(Asset asset, string format, string? ffmpeg, CancellationToken token)
    {
        string extension = format switch
        {
            "original" => asset.Extension,
            "gif" => ".gif",
            "png" => ".png",
            _ => asset.Extension == ".wxgf" ? ".gif" : asset.Extension
        };
        if (extension == asset.Extension) return asset.Path;
        if (asset.Extension == ".wxgf") return ConvertWxgf(asset.Path, ffmpeg, token, extension == ".png", forceGif: format == "gif");
        string target = Path.Combine(Path.GetDirectoryName(asset.Path)!, asset.Id + "-converted" + extension);
        if (File.Exists(target)) return target;
        byte[] output;
        if (extension == ".gif" && asset.Extension == ".webp" && asset.Animated)
            output = NativeWebp.Gif(File.ReadAllBytes(asset.Path), token);
        else if (extension == ".gif" && asset.Extension == ".png" && asset.Animated)
        {
            using var source = File.OpenRead(asset.Path);
            output = LegacyAnimatedGif.FromApng(source, token);
        }
        else
        {
            BitmapSource frame;
            if (asset.Extension == ".webp") frame = NativeWebp.Still(File.ReadAllBytes(asset.Path), token);
            else
            {
                using var source = File.OpenRead(asset.Path);
                frame = BitmapDecoder.Create(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                frame.Freeze();
            }
            BitmapEncoder encoder = extension == ".png" ? new PngBitmapEncoder() : new GifBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var destination = new MemoryStream();
            encoder.Save(destination); output = destination.ToArray();
        }
        token.ThrowIfCancellationRequested();
        File.WriteAllBytes(target, output);
        return target;
    }

    internal static string ConvertWxgf(string raw, string? ffmpeg, CancellationToken token, bool still = false, bool forceGif = false)
    {
        var container = new WxgfContainer(File.ReadAllBytes(raw));
        string target = Path.ChangeExtension(raw, still || container.Frames.Length == 1 && !forceGif ? ".png" : ".gif");
        if (File.Exists(target)) return target;
        if (ffmpeg is null) throw new IOException("缺少内置 FFmpeg，无法解码微信 WXGF 动图");
        string pending = target + ".part" + Path.GetExtension(target);
        string framesDirectory = Directory.CreateDirectory(raw + ".frames-" + Guid.NewGuid().ToString("N")).FullName;
        string video = Path.Combine(framesDirectory, "color.hevc");
        File.WriteAllBytes(video, container.Video);
        string[] conversion = still ? ["-frames:v", "1"] : [];
        string[] arguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-protocol_whitelist", "file,pipe",
            "-f", "hevc", "-i", video, "-vsync", "0", .. conversion, Path.Combine(framesDirectory, "%05d.png")];
        var setup = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
#if NETFRAMEWORK
        setup.Arguments = string.Join(" ", arguments.Select(WindowsCommandLine.QuoteArgument));
#else
        foreach (var argument in arguments) setup.ArgumentList.Add(argument);
#endif
        using var process = Process.Start(setup) ?? throw new IOException("无法启动微信动图转换");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var stderr = process.StandardError.ReadToEndAsync();
            try { process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit();
                token.ThrowIfCancellationRequested();
                throw new IOException("微信动图转换超时");
            }
            string error = stderr.GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new InvalidDataException("微信动图转换失败：" + error.Trim());
            string[] colors = Directory.GetFiles(framesDirectory, "*.png").OrderBy(path => path, StringComparer.Ordinal).ToArray();
            int count = still ? 1 : container.Frames.Length;
            if (colors.Length != count) throw new InvalidDataException("微信 WXGF 颜色帧与透明帧数量不一致");
            if (Path.GetExtension(target) == ".png")
            {
                var encoder = new PngBitmapEncoder();
                var (pixels, width, height) = ReadFrame(0);
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null, pixels, width * 4)));
                using var output = File.Create(pending); encoder.Save(output);
            }
            else File.WriteAllBytes(pending, LegacyAnimatedGif.Build((add, loop) =>
            {
                loop(0);
                int elapsed = 0, previousTick = 0;
                for (int i = 0; i < count; i++)
                {
                    var (pixels, width, height) = ReadFrame(i);
                    elapsed += container.Frames[i].Delay;
                    int tick = (int)Math.Round(elapsed / 10.0, MidpointRounding.AwayFromZero);
                    add(pixels, width, height, (tick - previousTick) * 10);
                    previousTick = tick;
                }
            }, removeHiddenRgb: true, token, fullFrames: true));
            File.Move(pending, target);
            return target;

            (byte[] Pixels, int Width, int Height) ReadFrame(int index)
            {
                token.ThrowIfCancellationRequested();
                using var source = File.OpenRead(colors[index]);
                var decoded = BitmapDecoder.Create(source, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                var bgra = new FormatConvertedBitmap(decoded, System.Windows.Media.PixelFormats.Bgra32, null, 0);
                if (bgra.PixelWidth < container.Width || bgra.PixelHeight < container.Height)
                    throw new InvalidDataException("微信 WXGF 视频尺寸小于画布");
                int width = container.Width, height = container.Height;
                byte[] pixels = new byte[checked(width * height * 4)];
                bgra.CopyPixels(new System.Windows.Int32Rect(0, 0, width, height), pixels, width * 4, 0);
                byte[] alpha = WxgfOpacity.Decode(container.Frames[index].Alpha, width, height);
                for (int i = 0; i < alpha.Length; i++) pixels[i * 4 + 3] = alpha[i];
                return (pixels, width, height);
            }
        }
        finally { RuntimePrimitives.DiscardTemporaryFile(pending); Directory.Delete(framesDirectory, true); }
    }

    private static bool MediaFailure(Exception error) => error is IOException or InvalidDataException or
        CryptographicException or ArgumentException or InvalidOperationException or ExternalException or
        UnauthorizedAccessException or System.ComponentModel.Win32Exception or FormatException;

    public void Dispose()
    {
        assets.Clear(); indexes.Clear(); keys.Clear();
        if (working is not null) Directory.Delete(working, true);
        working = null;
    }
}
