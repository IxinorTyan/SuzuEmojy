using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows;

internal abstract record LibraryCommand(string Action, string[]? Paths = null)
{
    public sealed override string ToString() => Action;
}

internal sealed record AnimationPreview(string ImagePath, int Pixels) : LibraryCommand("preview_animation");
internal sealed record WallpaperChange(string? Source) : LibraryCommand(Source is null ? "clear_wallpaper" : "set_wallpaper");

internal enum CacheSource { Qq, WeChat }
internal enum CacheOperation { Discover, Scan, Previews, Detail, Import, Export, Recycle }
internal sealed record CacheCommand(CacheSource Source, CacheOperation Operation, string? Folder = null,
    string? Account = null, string Kind = "all", ExternalSticker[]? Items = null, string[]? SelectedIds = null,
    string? Category = null, string? Destination = null, string? OutputFormat = null) : LibraryCommand("cache");

internal enum TelegramOperation { TestConnection, Parse, Previews, Detail, Download, SinglePackage, BatchPackage }
internal sealed record TelegramCommand(TelegramOperation Operation, string? Pack = null,
    string? BotToken = null, string? ApiProxy = null, string? NetworkProxy = null,
    ExternalSticker[]? Items = null, string? Destination = null, string Kind = "all", string? OutputFormat = null,
    bool ZipOutput = false, string[]? Links = null, string? PackageId = null, string? SourceUrl = null,
    bool OverwritePackage = false) : LibraryCommand("telegram");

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

internal sealed record CategoryCreation(string Name) : LibraryCommand("create_category");
internal sealed record CategoryRename(string OldName, string NewName) : LibraryCommand("rename_category");
internal sealed record CategoryIconEdit(string Name, string Emoji = "") : LibraryCommand("category_icon")
{
    internal static CategoryIconEdit FromImage(string name, string path) => new(name) { Paths = [path] };
}
internal sealed record CategoryRemoval(string Name) : LibraryCommand("remove_category");
internal sealed record BatchCategoryRemoval(string[] Names) : LibraryCommand("remove_categories");
internal sealed record CategoryOrderEdit(string[] Names) : LibraryCommand("category_order");
internal enum KeywordChange { Replace, Add, Remove }
internal sealed record KeywordEdit(string[] Paths, KeywordChange Change, string Text) : LibraryCommand("tags", Paths);

internal abstract record ImageDeletion : LibraryCommand
{
    private ImageDeletion(string action) : base(action) { }

    internal sealed record Selected(string[] Sources) : ImageDeletion("delete");
    internal sealed record WithCategory(string Name) : ImageDeletion("remove_category");
}

internal sealed record ImageResize(string[] Sources, int MaxSide) : LibraryCommand("resize");

internal sealed record RecentUse : LibraryCommand
{
    internal RecentUse(string path, int historyLimit = 30) : base("recent", [path]) => HistoryLimit = historyLimit;
    internal string ImagePath => Paths![0];
    internal int HistoryLimit { get; }
}

internal enum SimilarityKind { All, Static, Animated }
internal sealed record SimilarityScan(string? Scope = null, SimilarityKind Filter = SimilarityKind.All, int Threshold = 6)
    : LibraryCommand("similarity")
{
    internal IReadOnlyDictionary<string, LibrarySimilarity.Feature>? Previous { get; init; }
}

internal sealed record StartupMaintenance() : LibraryCommand("startup_maintenance");
internal sealed record ManualMaintenance() : LibraryCommand("maintain_library");
internal sealed record IdentityWarmup() : LibraryCommand("warm_indexes");
internal sealed record ImportIndexWarmup(bool Startup) : LibraryCommand("warm_import_indexes");

internal sealed record InboxImport(InboxFile[] Files) : LibraryCommand("import_inbox");
internal sealed record FileExport(string[] Sources, string Folder) : LibraryCommand("export_files");
internal sealed record PackageImport(string Archive) : LibraryCommand("import_zip");
internal sealed record PackageExport(string Archive, string[]? Selection = null) : LibraryCommand("export_zip");
internal sealed record CategoryPackageExport(string Folder, string[] Selection) : LibraryCommand("export_category_zips");
internal sealed record PackageSplit(string Archive, string Folder) : LibraryCommand("split_zip");

internal sealed record InboxFile(string Name, long Length, long Modified, bool Staged = false);
internal sealed record WeChatDropFile(string Name, byte[]? Bytes = null, string? Source = null,
    string? ResourceId = null, string? Account = null, string? Error = null, string? OriginalUrl = null);

internal sealed record SimilarityImage(string Path, int Width, int Height, long Size, int Duration, bool Animated);
internal sealed record LibraryProgress(string Phase, int Current, int Total, string? Detail, int? Row = null, string? Name = null);
internal sealed record FolderImportStats(string FolderName, int TotalFiles, int ImageCount, int NonImages,
    int Subdirs, string[] Issues, int IssueCount);

internal record LibraryResult(int Count = 0, int Skipped = 0, int Failed = 0, string? Destination = null,
    string[]? Warnings = null, string? Error = null, int Cancelled = 0, bool LibraryChanged = false);

internal sealed record RecentResult(string[] Names) : LibraryResult;
internal sealed record SimilarityResult(SimilarityImage[][] Groups) : LibraryResult
{
    internal IReadOnlyDictionary<string, LibrarySimilarity.Feature>? Features { get; init; }
}
internal sealed record AnimationResult(PreviewAnimation? Animation) : LibraryResult;
internal sealed record FolderImportResult : LibraryResult
{
    internal FolderImportResult(LibraryResult result, FolderImportStats stats) : base(result) => Stats = stats;
    internal FolderImportStats Stats { get; }
}

internal sealed record DiscoveryResult(ExternalAccount[] Sources) : LibraryResult;
internal record StickerListResult(ExternalSticker[] Items) : LibraryResult;
internal sealed record TelegramPackResult(string Name, string Title, string SourceUrl, ExternalSticker[] Items)
    : StickerListResult(Items);
internal sealed record StickerPreviewResult(ExternalPreview[] Previews) : LibraryResult;
internal sealed record RecycleResult(string[] RemovedIds) : LibraryResult;
internal sealed record BatchResult(BatchPackageResult[] Rows) : LibraryResult;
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

    internal CloudCredentials CloudCredentials => new(data);

    internal Task<string> SynchronizeCloud(Func<ICloudStore> connect, CloudAction action, IProgress<CloudProgress> progress, CancellationToken token) =>
        scheduler.Run(CommandLane.Library, () =>
        {
            if (!action.Clearing) IndexEditRecovery.Recover(data);
            return CloudSync.Run(data, connect(), progress, token, action);
        }, token);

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
        var lane = LibraryCommandScheduler.Lane(command);
        return scheduler.Run(lane, Execute, cancellation);

        async Task<(LibraryResult Result, LibrarySnapshot? Snapshot)> Execute()
        {
            // Raw file export validates image paths and writes only outside the library.
            // Keep it available for salvage even if index recovery is blocked.
            if (command is FileExport export)
            {
                var count = await LibraryFileExport.Copy(data, export.Folder, export.Sources, cancellation).ConfigureAwait(false);
                return (new(count), null);
            }
            if (lane == CommandLane.Library)
                IndexEditRecovery.Recover(data);
            if (command is RecentUse recent && refurbishedNames is { } names && !File.Exists(recent.ImagePath) &&
                names.TryGetValue(Path.GetFileName(recent.ImagePath), out var renamed))
                command = new RecentUse(Path.Combine(Path.GetDirectoryName(recent.ImagePath)!, renamed), recent.HistoryLimit);
            string? Converter() => StickerVideoConverter.Find(repository);
            if (command is ImageImport images)
            {
                var original = images.Sources.Length == 1 && images.WeChatResourceId is { } identity
                    ? wechat.TryImportOriginal(data, identity, images.Category, cancellation, progress, images.Sources[0]) : null;
                var imported = original ?? LocalImageImport.TryRun(data, images.Sources, images.Category,
                    cancellation, progress, Converter()) ?? Unavailable;
                return (imported, reload && imported.Error is null ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            if (command is WeChatDropImport or CacheCommand { Source: CacheSource.WeChat })
            {
                var wx = wechat.Run(data, command, Converter(), cancellation, progress);
                return (wx, reload && (command is WeChatDropImport or CacheCommand { Operation: CacheOperation.Import }) && wx.Error is null
                    ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            if (command is LinkImport link)
            {
                var linked = await LinkedImageImport.TryRun(data, link, cancellation, progress, ffmpeg: Converter()) ?? Unavailable;
                return (linked, reload && linked.Error is null ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            if (command is InboxImport inbox)
            {
                var claimed = InboxLibraryImport.Run(data, inbox.Files, cancellation, progress, Converter()) ?? Unavailable;
                return (claimed, reload && (claimed.Count > 0 || claimed.Skipped > 0) ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            if (command is TelegramCommand tg)
            {
                var telegram = await TelegramStickerOperations.Run(repository, data, tg, cancellation, progress) ?? Unavailable;
                return (telegram, reload && telegram.LibraryChanged ? await LibrarySnapshot.ReadAsync(data) : null);
            }
            var outcome = WindowsLibraryRuntime.TryRun(data, command, cancellation, progress);
            var result = outcome.Result ?? Unavailable;
            return (result, reload && outcome.CanReload && result.Error is null ? await LibrarySnapshot.ReadAsync(data) : null);
        }
    }

    private static LibraryResult Unavailable => new(Error: "无法完成操作，请检查文件格式、图库状态和访问权限。");
}
