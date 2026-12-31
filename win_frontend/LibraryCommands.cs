using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows;

internal record LibraryCommand(string Action, string[]? Paths = null, string? Category = null,
    string? Value = null, string? Destination = null, string[]? Categories = null,
    bool DeleteImages = false,
    int Limit = 30, string Kind = "all", int Threshold = 6, bool ReportProgress = false,
    string? Account = null, ExternalSticker[]? Items = null, string? BotToken = null, string? ApiProxy = null,
    string? OutputFormat = null, bool ZipOutput = false, string[]? Links = null, string? CancelFile = null,
    InboxFile[]? InboxFiles = null, string? PackageId = null, string? SourceUrl = null, bool OverwritePackage = false,
    string? NetworkProxy = null, WeChatDropFile[]? WeChatFiles = null, string? WeChatResourceId = null)
{
    public sealed override string ToString() => Action;
}

internal sealed record MembershipEdit : LibraryCommand
{
    internal string? From { get; }
    internal string? To { get; }

    private MembershipEdit(string[] paths, string? from, string? to) : base("membership", paths)
        => (From, To) = (from, to);

    internal static MembershipEdit Add(string[] paths, string to) => new(paths, null, to);
    internal static MembershipEdit Move(string[] paths, string from, string to) => new(paths, from, to);
    internal static MembershipEdit Remove(string[] paths, string from) => new(paths, from, null);
}

internal abstract record ImageOrderEdit : LibraryCommand
{
    private ImageOrderEdit(string[] paths) : base("order", paths) { }

    internal sealed record Subset(string[] Paths) : ImageOrderEdit(Paths);
    internal sealed record Anchor : ImageOrderEdit
    {
        internal Anchor(string source, string target, bool after) : base([source, target]) => After = after;
        internal string Source => Paths![0];
        internal string Target => Paths![1];
        internal bool After { get; }
    }
    internal sealed record Edge(string[] Paths, bool Front) : ImageOrderEdit(Paths);
}

internal sealed record CategoryOrderEdit(string[] Names) : LibraryCommand("category_order");
internal enum KeywordChange { Replace, Add, Remove }
internal sealed record KeywordEdit(string[] Paths, KeywordChange Change, string Text) : LibraryCommand("tags", Paths);

internal sealed record InboxFile(string Name, long Length, long Modified, bool Staged = false);
internal sealed record WeChatDropFile(string Name, byte[]? Bytes = null, string? Source = null,
    string? ResourceId = null, string? Account = null, string? Error = null, string? OriginalUrl = null);

internal sealed record SimilarityImage(string Path, int Width, int Height, long Size, int Duration, bool Animated);
internal sealed record LibraryProgress(string Phase, int Current, int Total, string? Detail, int? Row = null, string? Name = null);
internal sealed record FolderImportStats(string FolderName, int TotalFiles, int ImageCount, int NonImages,
    int Subdirs, string[] Issues, int IssueCount);

internal sealed record LibraryResult(int Count, int Skipped, int Failed, string? Destination,
    string[]? Warnings, SimilarityImage[][]? SimilarityGroups, FolderImportStats? FolderStats,
    string? Error = null, ExternalSticker[]? Items = null, ExternalPreview[]? Previews = null,
    ExternalAccount[]? Sources = null, string? SourceName = null, string? SourceTitle = null, string[]? RemovedIds = null,
    int Cancelled = 0, BatchPackageResult[]? BatchRows = null, string? SourceUrl = null, bool LibraryChanged = false,
    PreviewAnimation? Animation = null, string[]? Recent = null);
internal sealed record BatchPackageResult(int Index, string Status, string Message, string? Path = null);

internal sealed record ExternalSticker(string Id, int Index, string Label, string? PreviewId = null,
    bool Animated = false, int Width = 0, int Height = 0, string? FileIdentity = null);
internal sealed record ExternalPreview(string Id, string Data, string? Animation = null,
    [property: System.Text.Json.Serialization.JsonIgnore] Controls.PreviewFrames? Native = null,
    [property: System.Text.Json.Serialization.JsonIgnore] System.Windows.Media.Imaging.BitmapSource? Still = null);
internal sealed record ExternalOption(string Key, string Label);
internal sealed record ExternalAccount(string Key, ExternalOption[] Options);
internal sealed record PreviewAnimation(PreviewFrame[]? Frames, int Plays,
    [property: System.Text.Json.Serialization.JsonIgnore] Controls.PreviewFrames? Native = null);
internal sealed record PreviewFrame(string Png, int Ms);

internal sealed class LibraryCommands(string repository, string data, WeChat.WeChatStickerOperations? wechatOperations = null)
{
    private readonly LibraryCommandScheduler scheduler = new();
    private readonly WeChat.WeChatStickerOperations wechat = wechatOperations ?? new();
    internal Action<string>? WeChatDiagnostics { set => wechat.Diagnostics = value; }
    internal Task ReleaseWeChat() => scheduler.Drain(wechat.Dispose);
    private readonly object imageCutover = new();
    private string? preRefurbishImages;
    private Dictionary<string, string>? refurbishedNames;
    internal WindowsReleaseService Updates { get; } = new(data);

    internal Task<LibrarySnapshot> ReadForLanSync() => LibrarySnapshot.ReadAsync(data);

    internal Task<LibrarySnapshot?> RefurbishOnStartup(CancellationToken token)
    {
        return scheduler.Run(CommandLane.Library, () =>
        {
            IndexEditRecovery.Recover(data);
            return StartupLibraryRefurbish.RunOnce(data, token, publish: Publish)
                ? LibrarySnapshotReader.Read(data, CancellationToken.None) : null;
        }, token);

        void Publish(string originalImages, LibraryRefurbish.Report report, Action install)
        {
            lock (imageCutover)
            {
                install();
                preRefurbishImages = originalImages;
                refurbishedNames = report.Renames;
            }
        }
    }

    // Paste and drag carry a path which the receiving app may open after the
    // migration switches the live directory. Give them stable original bytes.
    internal string CaptureRefurbishingImage(string path, CancellationToken token)
    {
        lock (imageCutover)
        {
            token.ThrowIfCancellationRequested();
            var source = preRefurbishImages is null ? path : Path.Combine(preRefurbishImages, Path.GetFileName(path));
            using var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            var revision = Path.GetFullPath(path) + ":" + RuntimePrimitives.Revision(input.SafeFileHandle);
            using var sha = SHA256.Create();
            var key = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(revision))).Replace("-", "");
            var folder = Directory.CreateDirectory(Path.Combine(data, "cache", "refurbish-send", key)).FullName;
            var target = Path.Combine(folder, Path.GetFileName(path));
            if (File.Exists(target)) return target;
            var staging = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".part");
            try
            {
                using (var output = File.Open(staging, FileMode.CreateNew, FileAccess.Write)) input.CopyTo(output);
                RuntimePrimitives.CommitFile(staging, target, overwrite: false, token);
                return target;
            }
            finally { RuntimePrimitives.DiscardTemporaryFile(staging); }
        }
    }

    internal Task Synchronize(System.IO.Stream stream, Action<string> status, CancellationToken token, bool streaming = false) =>
        scheduler.Run(CommandLane.Library, () =>
        {
            IndexEditRecovery.Recover(data);
            LanReconciliation.Run(new(data), stream, status, token, streaming);
            return true;
        }, token);

    internal Task<Dictionary<string, JsonElement>> SaveSettings(IReadOnlyDictionary<string, object> changes,
        CancellationToken cancellation = default) =>
        scheduler.Run(CommandLane.Library, () =>
        {
            IndexEditRecovery.Recover(data);
            return LibraryPreferences.Save(data, changes, cancellation);
        }, cancellation);

    internal Task<(LibraryResult Result, LibrarySnapshot? Snapshot)> Run(LibraryCommand command, bool reload,
        CancellationToken cancellation = default, IProgress<LibraryProgress>? progress = null)
    {
        var lane = LibraryCommandScheduler.Lane(command.Action);
        return scheduler.Run(lane, Execute, cancellation);

        async Task<(LibraryResult Result, LibrarySnapshot? Snapshot)> Execute()
        {
            // Raw file export validates image paths and writes only outside the library.
            // Keep it available for salvage even if index recovery is blocked.
            if (lane == CommandLane.Library && command.Action != "export_files")
                IndexEditRecovery.Recover(data);
            if (command.Action == "recent" && command.Paths is { Length: 1 } paths && refurbishedNames is { } names &&
                !File.Exists(paths[0]) && names.TryGetValue(Path.GetFileName(paths[0]), out var renamed))
                command = command with { Paths = [Path.Combine(Path.GetDirectoryName(paths[0])!, renamed)] };
            if (command.Action == "export_files")
            {
                var count = await LibraryFileExport.Copy(data, command.Value!, command.Paths ?? [], cancellation).ConfigureAwait(false);
                return (new(count, 0, 0, null, null, null, null), null);
            }
            var ffmpeg = StickerVideoConverter.Find(repository);
            if (command.Action == "import" && command.Paths is { Length: 1 } && command.WeChatResourceId is { } identity &&
                wechat.TryImportOriginal(data, identity, command.Category, cancellation, progress, command.Paths[0]) is { } original)
                return (original, reload && original.Error is null ? await LibrarySnapshot.ReadAsync(data) : null);
            if (command.Action.StartsWith("wx_", StringComparison.Ordinal))
            {
                var wx = wechat.Run(data, command, ffmpeg, cancellation, progress);
                return (wx, reload && (command.Action is "wx_import" or "wx_drag" ) && wx.Error is null
                    ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            if (command.Action == "import_link")
            {
                var linked = await LinkedImageImport.TryRun(data, command, cancellation, progress, ffmpeg: ffmpeg) ?? Unavailable;
                return (linked, reload && linked.Error is null ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            if (command.Action == "import_inbox")
            {
                var inbox = InboxLibraryImport.Run(data, command.InboxFiles ?? [], cancellation, progress, ffmpeg);
                var claimed = inbox ?? Unavailable;
                return (claimed, reload && (claimed.Count > 0 || claimed.Skipped > 0) ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            if (command.Action.StartsWith("tg_", StringComparison.Ordinal))
            {
                var telegram = await TelegramStickerOperations.Run(repository, data, command, cancellation, progress) ?? Unavailable;
                return (telegram, reload && telegram.LibraryChanged ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            var outcome = WindowsLibraryRuntime.TryRun(data, command, cancellation, progress, ffmpeg);
            var result = outcome.Result ?? Unavailable;
            return (result, reload && outcome.CanReload && result.Error is null ? await LibrarySnapshot.ReadAsync(data) : null);
        }
    }

    private static LibraryResult Unavailable => new(0, 0, 0, null, null, null, null,
        Error: "无法完成操作，请检查文件格式、图库状态和访问权限。");
}
