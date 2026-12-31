using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows;

internal sealed record TelegramPackagePrompts(
    Func<string, string?> AskId, Func<string, bool> ConfirmOverwrite, Action<bool, string> ShowResult);

internal sealed record StickerPageFolders(string Source, string Output, Action<string> SaveSource, Action<string> SaveOutput);
internal sealed record StickerPageDetails(Action<string> ShowHelp, Action<string, Action> ShowLog);

public partial class ExternalStickerPage : UserControl
{
    private readonly bool telegram;
    private readonly bool wechat;
    private CacheSource Source => wechat ? CacheSource.WeChat : CacheSource.Qq;
    private readonly FluentMenuPalette palette;
    private readonly Func<LibraryCommand, bool, CancellationToken, IProgress<LibraryProgress>?,
        Task<(LibraryResult Result, LibrarySnapshot? Snapshot)>> run;
    private readonly Action<LibrarySnapshot, string?> accept;
    private readonly Func<string, string?> chooseFolder;
    private readonly TelegramPackagePrompts? packagePrompts;
    private readonly HashSet<int> selected = [];
    private readonly List<Button> selectedActions = [];
    private readonly WrapPanel qqChoices = new();
    private readonly Button? scan;
    private readonly FluentChoice? format;
    private FluentChoice? account, kind, category;
    private readonly TextBox? sourceLink, apiProxy, networkProxy;
    internal WrapPanel ConnectionOptions { get; } = new() { Visibility = Visibility.Collapsed };
    private readonly PasswordBox? token;
    private readonly CheckBox? zip;
    private readonly StickerPageFolders? folders;
    private readonly TextBox outputFolder;
    private readonly Queue<string> log = new();
    private ExternalAccount[] sources = [];
    private ExternalSticker[] stickers = [];
    private string? directory, packName, packTitle, packUrl;
    private readonly OperationScope work = new();
    internal OperationScope PageWork => work;
    private bool left;
    private bool busy => work.IsBusy;
    internal bool IsWriting => work.BlocksLeave;

    internal ExternalStickerPage(bool telegram, FluentMenuPalette palette, LibraryCommands commands,
        Action<LibrarySnapshot, string?> accept, Func<string, string?> chooseFolder,
        IEnumerable<Category> categories, string? current, Func<string?>? askCategory = null,
        Action<TelegramCommand>? openBatch = null, TelegramPackagePrompts? packagePrompts = null,
        StickerPageFolders? folders = null, StickerPageDetails? details = null, bool wechat = false)
        : this(telegram, palette, commands.Run, accept, chooseFolder, categories, current, askCategory, openBatch,
            packagePrompts, folders, details, wechat) { }

    internal ExternalStickerPage(bool telegram, FluentMenuPalette palette,
        Func<LibraryCommand, bool, CancellationToken, IProgress<LibraryProgress>?,
            Task<(LibraryResult Result, LibrarySnapshot? Snapshot)>> run,
        Action<LibrarySnapshot, string?> accept, Func<string, string?> chooseFolder,
        IEnumerable<Category> categories, string? current, Func<string?>? askCategory = null,
        Action<TelegramCommand>? openBatch = null, TelegramPackagePrompts? packagePrompts = null,
        StickerPageFolders? folders = null, StickerPageDetails? details = null, bool wechat = false)
    {
        this.telegram = telegram;
        this.wechat = wechat;
        this.palette = palette;
        this.run = run;
        this.accept = accept;
        this.chooseFolder = chooseFolder;
        this.packagePrompts = packagePrompts;
        this.folders = folders;
        InitializeComponent();
        SetupMediaMotion();
        masonry = new(Scroller, Tiles, item => item.Width > 0 && item.Height > 0 ? (double)item.Height / item.Width : 1, MakeTile);
        masonry.Attach();
        masonry.ViewportChanged += RequestVisible;
        PreviewTitle.Text = telegram ? UiLanguage.T("贴纸详细预览") : UiLanguage.T("表情详细预览");
        SizeChanged += (_, e) => UpdateInspectorLayout(e.NewSize.Width);

        if (telegram)
        {
            sourceLink = TextField(UiLanguage.T("贴纸包链接或包名"));
            sourceLink.MaxLength = 1024;
            token = new PasswordBox { Style = (Style)FindResource("FluentPasswordField"), Width = 172, MaxLength = 256 };
            Field(ConnectionOptions, "Bot Token", token);
            apiProxy = TextField(UiLanguage.T("API 反代（可选，将接收 Bot Token）"), ConnectionOptions);
            apiProxy.MaxLength = 512;
            networkProxy = TextField(UiLanguage.T("本地代理"), ConnectionOptions);
            networkProxy.MaxLength = 512;
            networkProxy.ToolTip = "http://127.0.0.1:7890 / socks5://127.0.0.1:1080";
            ButtonIn(Options, UiLanguage.T("解析贴纸包"), () => _ = Parse(), primary: true);
            if (openBatch is not null)
                ButtonIn(Options, UiLanguage.T("批量打包"), () =>
                {
                    if (!busy && !left) openBatch(TelegramRequest(TelegramOperation.BatchPackage) with { Pack = null });
                });
            sourceLink.TextChanged += (_, _) => ClearResults();
            apiProxy.TextChanged += (_, _) => ClearResults();
            networkProxy.TextChanged += (_, _) => ClearResults();
            token.PasswordChanged += (_, _) => ClearResults();
            ButtonIn(Options, UiLanguage.T("测试连通性"), () => _ = TestConnection());
            ButtonIn(Options, UiLanguage.T("高级配置"), () => ConnectionOptions.Visibility = ConnectionOptions.Visibility == Visibility.Visible
                ? Visibility.Collapsed : Visibility.Visible);
            ButtonIn(ConnectionOptions, UiLanguage.T("恢复默认"), ResetConnection);
            format = Choice("auto", [("auto", UiLanguage.T("自动")), ("original", UiLanguage.T("原始格式")), ("png", "PNG"), ("gif", "GIF")]);
            Field(Options, UiLanguage.T("下载格式"), format);
            zip = new CheckBox { Content = UiLanguage.T("打包为 ZIP 压缩文件"), IsChecked = true, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 17, 8, 8), Style = (Style)FindResource("FluentCheckBox") };
            Options.Children.Add(zip);
            selectedActions.Add(ButtonIn(Actions, UiLanguage.T("下载所选"), () => _ = Save(false, false), primary: true));
            ButtonIn(Actions, UiLanguage.T("下载全部"), () => _ = Save(true, false));
            selectedActions.Add(ButtonIn(Actions, UiLanguage.T("入库所选"), () => _ = Save(false, true)));
            ButtonIn(Actions, UiLanguage.T("入库全部"), () => _ = Save(true, true));
            ButtonIn(Actions, UiLanguage.T("导出为资源包"), () => _ = ExportTelegramPackage());
        }
        else
        {
            ButtonIn(Options, UiLanguage.T(wechat ? "选择微信缓存目录…" : "选择 QQ 缓存目录…"), () =>
            {
                if (chooseFolder(UiLanguage.T(wechat ? "选择微信缓存目录" : "选择 QQ 缓存目录")) is { } folder) _ = Discover(folder);
            });
            ButtonIn(Options, UiLanguage.T("自动检测"), () => _ = Discover(null));
            Options.Children.Add(qqChoices);
            scan = ButtonIn(Options, UiLanguage.T("扫描"), () => _ = Scan(), primary: true);
            scan.IsEnabled = false;
            if (wechat)
            {
                format = Choice("auto", [("auto", UiLanguage.T("自动")), ("original", UiLanguage.T("原始格式")), ("gif", "GIF"), ("png", UiLanguage.T("PNG（静态）"))]);
                Field(Options, UiLanguage.T("导出格式"), format);
            }
            category = new(palette, (Style)FindResource("FluentChoiceButton"), current ?? "", CategoryOptions(categories));
            Field(Actions, UiLanguage.T("导入到"), category);
            if (askCategory is not null)
                ButtonIn(Actions, UiLanguage.T("新建分组"), () =>
                {
                    if (!busy && !left && cleanup is null && askCategory() is { } name)
                        _ = CreateImportCategory(name);
                });
            selectedActions.Add(ButtonIn(Actions, UiLanguage.T("导入所选"), () => _ = Save(false, true), primary: true));
            ButtonIn(Actions, UiLanguage.T("导入全部"), () => _ = Save(true, true));
            selectedActions.Add(ButtonIn(Actions, UiLanguage.T("导出所选"), () => _ = Save(false, false)));
            ButtonIn(Actions, UiLanguage.T("导出全部"), () => _ = Save(true, false));
        }
        outputFolder = TextField(UiLanguage.T("保存路径"));
        outputFolder.IsReadOnly = true;
        outputFolder.Text = folders?.Output ?? "";
        ButtonIn(Options, UiLanguage.T("浏览…"), () => SelectOutputFolder(forcePicker: true));
        if (details is not null)
        {
            ButtonIn(Options, UiLanguage.T("操作日志"), () => details.ShowLog(string.Join("\n\n", log), log.Clear));
            ButtonIn(Options, UiLanguage.T("使用帮助"), () => details.ShowHelp(telegram
                ? UiLanguage.T("输入 Telegram 贴纸包链接或包名。没有配置默认 Bot Token 时，请在高级配置中填写。\n\n直连失败时可填写本地代理，或使用自己信任的 HTTPS API 反代。Bot Token 会发送给所填的 API 反代。")
                : wechat ? UiLanguage.T("请保持对应微信账号登录，选择账号和缓存分组后扫描。扫描和拖拽导入均经过 Suzu 图片清洗；聊天缓存不区分收发方向。\n\n密钥只在当前会话内使用，不写入配置。")
                : UiLanguage.T("请先登录过 QQ 并加载表情。自动检测没有找到账号时，可手动选择 QQ 聊天数据所在的目录。\n\n选择账号和缓存分组后点击扫描，再导入或导出表情。扫描到的缓存可能比 QQ 中显示的表情多。")));
        }
        if (telegram) Options.Children.Add(ConnectionOptions);
        ButtonIn(Actions, UiLanguage.T("全选"), () => Select(stickers.Select(item => item.Index)));
        if (telegram) ButtonIn(Actions, UiLanguage.T("反选"), InvertSelection);
        ButtonIn(Actions, UiLanguage.T("清空选择"), () => Select([]));
        if (!telegram && !wechat)
        {
            cleanupButton = ButtonIn(Actions, UiLanguage.T("删除所选缓存…"), BeginCleanup);
            selectedActions.Add(cleanupButton);
            CancelCleanup.Click += (_, _) => CloseCleanup();
            ConfirmCleanup.Click += async (_, _) => await RecycleConfirmed();
        }
        UpdateSelection();
    }

    private string? SelectOutputFolder(bool forcePicker = false)
    {
        if (busy || left || cleanup is not null) return null;
        if (!forcePicker && Directory.Exists(outputFolder.Text)) return outputFolder.Text;
        var folder = chooseFolder(telegram ? UiLanguage.T("选择下载目录") : UiLanguage.T("选择导出目录"));
        if (folder is null) return null;
        outputFolder.Text = folder;
        folders?.SaveOutput(folder);
        return folder;
    }

    private TextBox TextField(string label, Panel? parent = null)
    {
        var field = new TextBox { Style = (Style)FindResource("FluentField"), Width = 225 };
        Field(parent ?? Options, label, field);
        return field;
    }

    private static void Field(Panel panel, string caption, Control input)
    {
        var block = new TextBlock { Text = caption, Margin = new Thickness(0, 0, 0, 4) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        AutomationProperties.SetName(input, caption);
        var field = new StackPanel { Margin = new Thickness(0, 0, 8, 8) };
        field.Children.Add(block);
        field.Children.Add(input);
        panel.Children.Add(field);
    }

    private Button ButtonIn(Panel panel, string label, Action invoke, bool primary = false)
    {
        var button = new Button { Style = (Style)FindResource(primary ? "FluentPrimaryButton" : "FluentPushButton"),
            Content = label, Margin = new Thickness(0, 0, 8, 8), VerticalAlignment = VerticalAlignment.Bottom };
        button.Click += (_, _) => invoke();
        panel.Children.Add(button);
        return button;
    }

    private FluentChoice Choice(string key, IEnumerable<(string Key, string Label)> options) =>
        new(palette, (Style)FindResource("FluentChoiceButton"), key, options);

    private static IEnumerable<FluentChoiceOption> CategoryOptions(IEnumerable<Category> categories) =>
        new[] { new FluentChoiceOption("", CategoryIcon.Unclassified.Name, CategoryIcon.Unclassified) }
            .Concat(categories.Select(FluentChoiceOption.ForCategory));

    internal async Task CreateImportCategory(string name)
    {
        if (telegram || busy || left || cleanup is not null) return;
        name = name.Trim();
        await Execute(new CategoryCreation(name), UiLanguage.T("正在新建分组…"), LeavePolicy.FinishBeforeLeaving,
            _ => Status.Text = UiLanguage.F("已新建分组：{0}", name), reload: true, target: name);
    }

    internal async Task DiscoverInitial()
    {
        if (folders is { Source: { Length: > 0 } saved } && Directory.Exists(saved))
        {
            await Discover(saved, remember: false);
            if (sources.Length != 0) return;
        }
        await Discover(null, remember: false);
    }

    internal async Task Discover(string? folder, bool remember = true)
    {
        if (telegram || busy || left || cleanup is not null) return;
        ClearResults();
        directory = null;
        sources = [];
        SetQQOptions();
        await Execute(new CacheCommand(Source, CacheOperation.Discover, folder), UiLanguage.T(wechat ? "正在查找微信缓存…" : "正在查找 QQ 缓存…"), LeavePolicy.CancelOnLeave, result =>
        {
            directory = result.Destination;
            sources = result is DiscoveryResult discovery ? discovery.Sources : [];
            SetQQOptions();
            if (remember && sources.Length != 0 && directory is not null) folders?.SaveSource(directory);
            Status.Text = sources.Length > 0 ? directory : UiLanguage.T(wechat ? "未找到微信缓存" : "未找到 QQ 缓存");
        });
    }

    private void SetQQOptions()
    {
        qqChoices.Children.Clear();
        account = kind = null;
        scan!.IsEnabled = sources.Length > 0;
        if (sources.Length == 0) return;
        account = Choice(sources[0].Key, sources.Select(item => (item.Key, item.Key)));
        Field(qqChoices, UiLanguage.T(wechat ? "微信账号" : "QQ 账号"), account);
        account.ValueChanged += SetQQKinds;
        SetQQKinds();
    }

    private void SetQQKinds()
    {
        if (qqChoices.Children.Count == 2) qqChoices.Children.RemoveAt(1);
        var choices = sources.First(source => source.Key == account!.Value).Options;
        kind = Choice(choices[0].Key, choices.Select(item => (item.Key, item.Label)));
        Field(qqChoices, UiLanguage.T("缓存分组"), kind);
        kind.ValueChanged += ResetQQResults;
        ResetQQResults();
    }

    private void ResetQQResults()
    {
        ClearResults();
        Status.Text = directory;
    }

    private TelegramCommand TelegramRequest(TelegramOperation operation, ExternalSticker[]? items = null) =>
        new(operation, Pack: packName, Items: items, BotToken: token!.Password,
            ApiProxy: apiProxy!.Text, NetworkProxy: networkProxy!.Text);

    private CacheCommand CacheRequest(CacheOperation operation, ExternalSticker[]? items = null) =>
        new(Source, operation, Folder: directory, Items: items, Account: account?.Value, Kind: kind?.Value ?? "");

    internal async Task Scan()
    {
        if (busy || left || telegram || kind is null || cleanup is not null) return;
        ClearResults();
        await Execute(CacheRequest(CacheOperation.Scan), UiLanguage.T(wechat ? "正在扫描微信缓存…" : "正在扫描 QQ 缓存…"), LeavePolicy.CancelOnLeave, SetResults);
    }

    internal async Task Parse()
    {
        if (busy || left || !telegram) return;
        ClearResults();
        await Execute(TelegramRequest(TelegramOperation.Parse) with { Pack = sourceLink!.Text }, UiLanguage.T("正在解析贴纸包…"), LeavePolicy.CancelOnLeave, SetResults);
    }

    internal async Task TestConnection()
    {
        if (busy || left || !telegram) return;
        await Execute(TelegramRequest(TelegramOperation.TestConnection), UiLanguage.T("正在测试连通性…"), LeavePolicy.CancelOnLeave,
            _ => Status.Text = UiLanguage.T("Telegram 连接成功。"));
    }

    private void ResetConnection()
    {
        if (busy || left || !telegram) return;
        token!.Clear();
        apiProxy!.Clear();
        networkProxy!.Clear();
        Status.Text = UiLanguage.T("已恢复默认网络设置。");
    }

    private void ClearResults()
    {
        stickers = [];
        packName = packTitle = packUrl = null;
        selected.Clear();
        ResetMedia();
        masonry.SetItems(stickers);
        Results.Visibility = Visibility.Collapsed;
        Status.Text = "";
    }

    private void SetResults(LibraryResult result)
    {
        var pack = result as TelegramPackResult;
        packName = pack?.Name;
        packTitle = pack?.Title;
        packUrl = pack?.SourceUrl;
        stickers = result is StickerListResult list ? list.Items : [];
        if (stickers.Length == 0)
        {
            Status.Text = telegram ? UiLanguage.T("贴纸包没有贴纸") : UiLanguage.T("未找到表情");
            return;
        }
        Results.Visibility = Visibility.Visible;
        if (wechat && result.Warnings is { Length: > 0 }) Status.Text = string.Join("\n", result.Warnings);
        masonry.SetItems(stickers);
        UpdateSelection();
    }

    private void Select(IEnumerable<int> indices)
    {
        selectionGesture.Reset();
        selected.Clear();
        selected.UnionWith(indices);
        UpdateSelection();
    }

    internal void InvertSelection() => Select(stickers.Where(item => !selected.Contains(item.Index))
        .Select(item => item.Index).ToArray());

    private void UpdateSelection()
    {
        Summary.Text = (string.IsNullOrEmpty(packTitle) ? "" : packTitle + " · ") + UiLanguage.F("共 {0} 张，已选 {1} 张", stickers.Length, selected.Count);
        foreach (var action in selectedActions) action.IsEnabled = selected.Count > 0;
        foreach (var tile in masonry.Realized.Values.OfType<StickerResultTile>())
            tile.SetSelected(selected.Contains(tile.Item.Index));
    }

    internal async Task ExportTelegramPackage()
    {
        if (!telegram || left || busy || stickers.Length == 0 || packName is null || packUrl is null) return;
        if (packagePrompts is null || packagePrompts.AskId(packTitle ?? packName) is not { } input) return;
        var id = input.Trim();
        if (id.Length is 0 or > 251 || id.EndsWith(".", StringComparison.Ordinal) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            id.ToLowerInvariant() is "全部表情" or "未分类" or "新建分类" or "全部" or "最近" or "all" ||
            Regex.IsMatch(id.Split('.')[0].TrimEnd(), @"\A(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]|CONIN\$|CONOUT\$)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            Status.Text = UiLanguage.T("资源包 ID 不能作为分组名称或 ZIP 文件名。");
            return;
        }
        if (chooseFolder(UiLanguage.T("选择资源包保存目录")) is not { } folder) return;
        var path = Path.Combine(folder, id + ".zip");
        bool overwrite = File.Exists(path);
        if (overwrite && !packagePrompts.ConfirmOverwrite(path)) return;
        bool exported = false;
        await Execute(TelegramRequest(TelegramOperation.SinglePackage, stickers) with
        {
            PackageId = id, Destination = folder, SourceUrl = packUrl, OverwritePackage = overwrite
        }, UiLanguage.T("正在导出资源包…"), LeavePolicy.FinishBeforeLeaving, result =>
        {
            exported = true;
            var summary = UiLanguage.F("处理成功 {0} 张，重复合并 {1} 张，获取失败跳过 {2} 张。", result.Count + result.Skipped, result.Skipped, result.Failed);
            Status.Text = string.Join("\n", new[] { $"ID: {id}", summary, result.Destination }
                .Concat(result.Warnings ?? []));
        }, reload: true, target: id);
        if (!left) packagePrompts.ShowResult(exported, Status.Text);
    }

    internal async Task Save(bool all, bool import)
    {
        if (left || busy || cleanup is not null) return;
        var items = all ? stickers : stickers.Where(item => selected.Contains(item.Index)).ToArray();
        if (items.Length == 0) return;
        string? destination = null;
        if (!import && (destination = SelectOutputFolder()) is null) return;
        string? target = !import ? null : telegram ? $"TG_{packName}" : category?.Value;
        LibraryCommand command = telegram
            ? TelegramRequest(TelegramOperation.Download, items) with { Destination = destination, Kind = import ? "library" : "files",
                OutputFormat = import ? "auto" : format!.Value, ZipOutput = !import && zip!.IsChecked == true }
            : import
                ? CacheRequest(CacheOperation.Import) with { Category = target, SelectedIds = items.Select(item => item.Id).ToArray() }
                : CacheRequest(CacheOperation.Export, items) with { Destination = destination, OutputFormat = format?.Value };
        bool exporting = !import && !telegram;
        var activity = import ? UiLanguage.T("正在导入…") : exporting ? UiLanguage.T("正在导出…") : UiLanguage.T("正在下载…");
        var policy = exporting ? LeavePolicy.CancelAndWait : LeavePolicy.FinishBeforeLeaving;
        await Execute(command, activity, policy, result =>
        {
            string summary = import
                ? UiLanguage.F("导入 {0} 张，重复 {1} 张，失败 {2} 张", result.Count, result.Skipped, result.Failed)
                : UiLanguage.F(exporting ? "导出 {0} 张，失败 {1} 张" : "下载 {0} 张，失败 {1} 张", result.Count, result.Failed);
            if (result.Cancelled > 0) summary = UiLanguage.T("导出已取消，") + summary;
            Status.Text = string.Join("\n", new[] { summary, result.Destination }.Concat(result.Warnings ?? [])
                .Where(text => !string.IsNullOrEmpty(text)));
        }, reload: import, target: target);
    }

    private async Task Execute(LibraryCommand command, string activity, LeavePolicy policy, Action<LibraryResult> complete,
        bool reload = false, string? target = null)
    {
        bool canCancel = policy == LeavePolicy.CancelAndWait;
        using var operation = work.Begin(policy, canCancel ? Work.ShowCancelling : null);
        CancelMediaReads();
        Options.IsEnabled = Results.IsEnabled = false;
        Work.Begin(activity, activity, canCancel ? () => work.RequestCancel() : null);
        try
        {
            var progress = operation.Progress(update =>
            {
                if (operation.Token.IsCancellationRequested) return;
                Work.Report(update.Phase switch
                {
                    "download" => update with { Detail = UiLanguage.F("正在下载：{0} / {1}", update.Current, update.Total) },
                    "export" => update with { Detail = update.Total > 0
                        ? UiLanguage.F("正在打包：{0} / {1}", update.Current, update.Total) : "正在打包…" },
                    "qq_export" => update with { Detail = UiLanguage.F("正在导出：{0} / {1}", update.Current, update.Total) },
                    "qq_recycle" => update with { Detail = UiLanguage.F("正在清理：{0} / {1}", update.Current, update.Total) },
                    _ => update
                });
            });
            var (result, snapshot) = await run(command, reload, operation.Token, progress);
            operation.StopReporting();
            if (left || !operation.AcceptsResult) return;
            if (snapshot is not null)
            {
                if (category is not null)
                    category.SetOptions(command is CategoryCreation ? target! : category.Value,
                        CategoryOptions(snapshot.Categories));
                accept(snapshot, string.IsNullOrEmpty(target) ? null : target);
            }
            if (result.Error is { } error)
                Status.Text = string.Join("\n", new[] { error }.Concat(result.Warnings ?? []));
            else complete(result);
            RecordLog(activity, result.Error is null && (command is TelegramCommand { Operation: TelegramOperation.Parse }
                or CacheCommand { Operation: CacheOperation.Scan }));
        }
        catch (OperationCanceledException) when (operation.Token.IsCancellationRequested)
        {
            // A cancellable write can be cancelled before it acquires the command gate.
            if (canCancel) { complete(new(Cancelled: 1)); RecordLog(activity); }
        }
        catch (Exception)
        {
            if (!left) Status.Text = command is CategoryCreation
                ? UiLanguage.T("新建分组失败，请检查名称是否已存在或不合法。") : UiLanguage.T("操作失败，请重试");
            if (!left) RecordLog(activity);
        }
        finally
        {
            operation.Dispose();
            Options.IsEnabled = Results.IsEnabled = true;
            Work.Dismiss();
            ResumeMediaReads();
        }
    }

    private void RecordLog(string activity, bool includesResults = false)
    {
        string text = includesResults && Results.Visibility == Visibility.Visible ? Summary.Text : Status.Text;
        foreach (var secret in new[] { token?.Password, apiProxy?.Text, networkProxy?.Text })
            if (!string.IsNullOrWhiteSpace(secret)) text = text.Replace(secret!.Trim(), "***");
        if (log.Count == 100) log.Dequeue();
        log.Enqueue($"{DateTime.Now:HH:mm:ss} {activity}\n{text}");
    }

    internal void Leave()
    {
        left = true;
        CloseCleanup(restoreFocus: false);
        ResetMedia();
        masonry.Dispose();
        token?.Clear();
    }
}
