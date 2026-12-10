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
    private static readonly LibraryResult Empty = new(0, 0, 0, null, null, null, null);
    private readonly Dictionary<string, EmoticonCache> keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Asset> assets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Stamp, string[] Ids, string[] Warnings)> indexes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, Action<string>, CancellationToken, EmoticonCache> open;
    private readonly Func<string?, Account[]> discover;
    private string processStamp = "";
    private string? working;
    internal WeChatStickerOperations(Func<string, Action<string>, CancellationToken, EmoticonCache>? open = null,
        Func<string?, Account[]>? discover = null)
    {
        this.open = open ?? EmoticonCache.Open;
        this.discover = discover ?? AccountDiscovery.Find;
    }
    internal int KeyReads { get; private set; }
    internal int ScannedFiles { get; private set; }
    internal int DropFileReads { get; private set; }
    private string Working => working ??= Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),
        "suzu-wechat-" + Guid.NewGuid().ToString("N"))).FullName;

    internal LibraryResult Run(string data, LibraryCommand command, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        try
        {
            if (command.Action == "wx_discover")
            {
                var accounts = discover(command.Value);
                return Empty with { Destination = command.Value ?? (accounts.FirstOrDefault() is { } first
                        ? System.IO.Path.GetDirectoryName(first.Path) : null),
                    Sources = accounts.Select(account => new ExternalAccount(account.Name,
                        [new("all", "全部表情"), new("chat", "聊天表情"), new("personal", "个人表情"), new("store", "商店表情")])).ToArray() };
            }
            if (command.Action is "wx_previews" or "wx_detail")
            {
                var previews = new List<ExternalPreview>();
                foreach (var item in (command.Items ?? []).Take(command.Action == "wx_detail" ? 1 : 18))
                {
                    token.ThrowIfCancellationRequested();
                    if (!assets.TryGetValue(item.Id, out var asset)) continue;
                    string path = command.Action == "wx_detail" ? Materialize(asset, "auto", ffmpeg, token) : asset.Preview;
                    using var stream = File.OpenRead(path);
                    previews.Add(StickerPreviewMedia.Read(item.Id, stream, Path.GetExtension(path).TrimStart('.'),
                        command.Action == "wx_detail", token));
                }
                return Empty with { Previews = previews.ToArray() };
            }
            if (command.Action == "wx_scan")
            {
                var account = discover(command.Value).Single(a => a.Name == command.Account);
                var (ids, warnings) = Scan(account, command.Kind, ffmpeg, token, progress);
                return Empty with { Count = ids.Length, Failed = warnings.Length, Warnings = warnings,
                    Items = ids.Select((id, i) => Describe(assets[id], i)).ToArray() };
            }
            if (command.Action == "wx_drag")
                return ImportDrop(data, command.WeChatFiles ?? [], command.Category, ffmpeg, token, progress);
            if (command.Action == "wx_import")
                return Import(data, command.Paths ?? [], command.Category, ffmpeg, token, progress);
            if (command.Action == "wx_export") return Export(data, command, ffmpeg, token, progress);
            throw new ArgumentException("未知的微信操作");
        }
        catch (Exception error) when (MediaFailure(error)) { return Empty with { Error = error.Message }; }
    }

    private LibraryResult Export(string data, LibraryCommand command, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        string destination = Path.GetFullPath(command.Destination!);
        if (RuntimePrimitives.IsWithin(data, destination) || discover(command.Value)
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

    private LibraryResult ImportDrop(string data, WeChatDropFile[] files, string? category, string? ffmpeg,
        CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        if (files.Length == 0) return Empty with { Error = "未取得本次微信表情原图。" };
        RefreshProcesses();
        var paths = new List<string>();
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
                    byte[] bytes;
                    if (file.Bytes is not null) bytes = file.Bytes;
                    else
                    {
                        using var input = new FileStream(file.Source!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var content = new MemoryStream(); input.CopyTo(content); bytes = content.ToArray(); DropFileReads++;
                    }
                    if (EmoticonCache.Format(bytes) is null && ImageBytes.LegacyXor(bytes) is { } legacy) bytes = legacy;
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
                    }
                    string extension = EmoticonCache.Format(bytes)!;
                    if (extension == ".gif")
                    {
                        var parts = GifContainer.Split(bytes);
                        if (parts.Count != 1) throw new InvalidDataException("拖出的文件包含多个表情，缺少当前表情标识，不能确定要导入哪张。");
                    }
                    string path = Path.Combine(folder, paths.Count + extension);
                    File.WriteAllBytes(path, bytes);
                    if (extension == ".wxgf") path = ConvertWxgf(path, ffmpeg, token);
                    paths.Add(path);
                }
                catch (Exception error) when (MediaFailure(error)) { warnings.Add(file.Name + "：" + error.Message); }
            }
            var result = LocalImageImport.TryRun(data, paths.ToArray(), category, token, progress, ffmpeg) ?? Empty;
            return result with { Failed = result.Failed + files.Length - paths.Count,
                Warnings = (result.Warnings ?? []).Concat(warnings).ToArray() };
        }
        finally { Directory.Delete(folder, true); }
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
                            animated = extension == ".wxgf" || decoder.Frames.Count > 1 || extension == ".png" && ApngDecoder.HasAnimationControl(input);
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
        if (asset.Extension == ".wxgf") return ConvertWxgf(asset.Path, ffmpeg, token, extension == ".png");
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

    private static string ConvertWxgf(string raw, string? ffmpeg, CancellationToken token, bool still = false)
    {
        string target = Path.ChangeExtension(raw, still ? ".png" : ".gif");
        if (File.Exists(target)) return target;
        if (ffmpeg is null) throw new IOException("缺少内置 FFmpeg，无法解码微信 WXGF 动图");
        string pending = target + ".part" + Path.GetExtension(target);
        string[] conversion = still ? ["-frames:v", "1"] :
            ["-vf", "split[a][b];[a]palettegen=reserve_transparent=1[p];[b][p]paletteuse=alpha_threshold=128", "-loop", "0"];
        string[] arguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-y", "-protocol_whitelist", "file,pipe",
            "-f", "hevc", "-i", raw, .. conversion, pending];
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
            File.Move(pending, target);
            return target;
        }
        finally { RuntimePrimitives.DiscardTemporaryFile(pending); }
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
