using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

internal sealed class CloudSyncDialog
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30) };
    private readonly FluentDialog dialog;
    private LibrarySnapshot library;
    private readonly TextBlock account = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ProgressBar bar = new() { Height = 4, Margin = new Thickness(0, 12, 0, 0) };
    private readonly Button start, advanced, cancelTransfer, link, create, close;
    private readonly CloudCredentials credentials;
    private readonly Func<Func<ICloudStore>, CloudAction, IProgress<CloudProgress>, CancellationToken, Task<CloudResult>> synchronize;
    private CloudAccount? saved;
    private CancellationTokenSource? operation;
    private Action? open;

    private readonly MainWindow owner;
    private readonly Action<string, string> notify;
    private readonly StackPanel schedule = new() { Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBlock last = new() { Margin = new Thickness(0, 9, 0, 0) };
    private readonly StackPanel recent = new() { Margin = new Thickness(0, 14, 0, 0) };
    private readonly ThumbnailDecoder thumbnails = new(2);
    private readonly Button manage;
    private long retryAfter;
    private bool stopped, authenticating;
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal bool Running => operation != null;
    internal void Cancel() => operation?.Cancel();

    internal CloudSyncDialog(MainWindow owner, LibrarySnapshot library, CloudCredentials credentials,
        Func<Func<ICloudStore>, CloudAction, IProgress<CloudProgress>, CancellationToken, Task<CloudResult>> synchronize,
        Action<string, string> notify)
    {
        this.owner = owner;
        this.notify = notify;
        this.library = library;
        this.credentials = credentials;
        this.synchronize = synchronize;
        dialog = new(owner, library, UiLanguage.T("云端同步"), width: 496);
        dialog.Add(account);
        dialog.Add(status);
        bar.SetResourceReference(ProgressBar.ForegroundProperty, "Accent");
        bar.SetResourceReference(ProgressBar.BackgroundProperty, "Divider");
        System.Windows.Automation.AutomationProperties.SetLabeledBy(bar, status);
        dialog.Add(bar);
        dialog.Add(last);
        dialog.Add(recent);
        recent.IsVisibleChanged += (_, _) => ShowRecent();
        dialog.Add(schedule);
        schedule.Children.Add(new TextBlock { Text = UiLanguage.T("静默同步"), FontWeight = FontWeights.SemiBold });
        var options = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        schedule.Children.Add(options);
        foreach (var (hours, text) in new[] { (0, "仅手动"), (2, "每 2 小时"), (24, "每天一次") })
        {
            var item = new RadioButton { Content = UiLanguage.T(text), Tag = hours,
                Style = (Style)dialog.FindResource("FluentRadioButton"), Margin = new Thickness(0, 0, 18, 0) };
            item.Click += (_, _) =>
            {
                if (saved == null || Running) return;
                try { Save(saved with { Hours = hours }); retryAfter = 0; }
                catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException)
                {
                    Ready();
                    status.Text = UiLanguage.T("保存失败");
                }
            };
            options.Children.Add(item);
        }
        start = dialog.Button("", () => _ = Run(CloudAction.Sync), primary: true);
        advanced = dialog.Button(UiLanguage.T("S3（高级）"), ConfigureS3);
        var menu = new FluentMenu(owner.MenuPalette);
        manage = dialog.Button(UiLanguage.T("管理"), () => menu.IsOpen = true);
        menu.PlacementTarget = manage;
        menu.AddItem(UiLanguage.T("断开连接"), Disconnect);
        menu.AddSeparator();
        menu.AddItem(UiLanguage.T("清空云端"), () =>
        {
            if (saved != null && !Running && FluentDialog.Confirm(dialog, library, UiLanguage.T("清空云端图库"),
                UiLanguage.F("确定清空 {0} 中的云图库？本机图片会保留，此操作无法撤销。", account.Text)))
                _ = Run(CloudAction.Clear);
        });
        create = dialog.Button(UiLanguage.T("创建私有图库"), () => Open(GitHubSignIn.Create));
        link = dialog.Button("", () => open?.Invoke());
        cancelTransfer = dialog.Button(UiLanguage.T("取消"), () => operation?.Cancel());
        close = dialog.Button(UiLanguage.T("关闭"), dialog.Close);
        dialog.Closing += (_, e) =>
        {
            if (stopped || owner.Dispatcher.HasShutdownStarted) return;
            e.Cancel = true;
            if (authenticating) operation?.Cancel();
            dialog.Hide();
        };
        try { saved = credentials.Read(); Ready(); }
        catch (Exception error) when (error is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            Ready();
            advanced.Visibility = start.Visibility = Visibility.Collapsed;
            link.Content = UiLanguage.T("断开连接");
            link.Visibility = Visibility.Visible;
            open = Disconnect;
            status.Text = UiLanguage.T("无法读取本机登录，请断开后重新连接。");
        }
    }

    private void Save(CloudAccount value)
    {
        credentials.Save(value);
        saved = value;
    }

    internal void Stop()
    {
        stopped = true;
        operation?.Cancel();
    }

    private void Pause()
    {
        retryAfter = long.MaxValue;
        if (saved is not { Hours: > 0 }) return;
        try { Save(saved with { Hours = 0 }); }
        catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException)
        { /* Keep this session paused even when the settings cannot be written. */ }
    }

    internal void RunIfDue()
    {
        if (Running || (dialog.IsVisible && !dialog.IsEnabled) || stopped || saved?.Due(Now) != true || Now < retryAfter) return;
        _ = Run(new CloudAction(Automatic: true), silent: true);
    }

    internal void Show(bool quick, LibrarySnapshot snapshot)
    {
        library = snapshot;
        FluentTheme.Apply(dialog, library);
        if (!dialog.IsVisible)
        {
            dialog.Owner ??= owner;
            dialog.Show();
            if (quick && !Running && saved is { LastSync: > 0 } && retryAfter != long.MaxValue)
                _ = Run(CloudAction.Sync);
        }
        dialog.Activate();
    }

    private void ShowRecent()
    {
        recent.Children.Clear();
        if (!recent.IsVisible || saved?.Recent is not { } change) return;
        var time = DateTimeOffset.FromUnixTimeSeconds(change.Time).LocalDateTime.ToString("MM-dd HH:mm");
        recent.Children.Add(new TextBlock { Text = UiLanguage.T("最近变动") + "   " + time, FontWeight = FontWeights.SemiBold });
        void Counts(string left, string right)
        {
            var row = new UniformGrid { Columns = 2, Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(new TextBlock { Text = left, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(new TextBlock { Text = right, TextWrapping = TextWrapping.Wrap });
            recent.Children.Add(row);
        }
        Counts(UiLanguage.F("上传 {0} 张", change.Uploaded), UiLanguage.F("下载 {0} 张", change.Downloaded));
        var previews = new UniformGrid { Columns = 2 };
        recent.Children.Add(previews);
        foreach (var files in new[] { change.UploadFiles, change.DownloadFiles })
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal };
            previews.Children.Add(strip);
            _ = ShowSamples(strip, files);
        }
        Counts(UiLanguage.F("云端移除 {0} 张", change.RemovedCloud), UiLanguage.F("本机移除 {0} 张", change.RemovedLocal));
    }

    private async Task ShowSamples(StackPanel strip, string[] files)
    {
        foreach (var name in files)
        {
            var source = await thumbnails.LoadAsync(Path.Combine(credentials.Images, name), 96, CancellationToken.None);
            if (!strip.IsVisible) return;
            if (source != null) strip.Children.Add(new Image { Width = 42, Height = 42,
                Margin = new Thickness(0, 6, 6, 0), Source = source, ToolTip = name });
        }
    }

    private void Ready()
    {
        account.Text = saved?.S3?.ToString() ?? (saved?.GitHub is { } git ? $"{git.Login} / {GitHubSignIn.Name}" : "GitHub");
        start.Visibility = Visibility.Visible;
        bar.Visibility = cancelTransfer.Visibility = Visibility.Collapsed;
        advanced.Visibility = saved is null ? Visibility.Visible : Visibility.Collapsed;
        start.Content = saved is null ? UiLanguage.T("连接 GitHub") : UiLanguage.T("立即同步");
        manage.Visibility = saved is null ? Visibility.Collapsed : Visibility.Visible;
        recent.Visibility = saved?.Recent == null ? Visibility.Collapsed : Visibility.Visible;
        schedule.Visibility = last.Visibility = saved is { LastSync: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (saved is { LastSync: > 0 })
        {
            last.Text = UiLanguage.F("上次同步：{0}", DateTimeOffset.FromUnixTimeSeconds(saved.LastSync).LocalDateTime.ToString("MM-dd HH:mm"));
            foreach (RadioButton item in ((WrapPanel)schedule.Children[1]).Children)
                item.IsChecked = (int)item.Tag == saved.Hours;
        }
        link.Visibility = create.Visibility = Visibility.Collapsed;
        open = null;
        close.Content = UiLanguage.T("关闭");
        status.Text = saved is null ? UiLanguage.T("连接或创建私有图库。手机和电脑请使用同一 GitHub 账号。")
            : UiLanguage.T("同步图片、分组、关键词和删除操作。");
        notify("cloud", saved is { LastSync: > 0 } ? last.Text : UiLanguage.T("云端同步"));
    }

    private void ConfigureS3()
    {
        var form = new FluentDialog(dialog, library, "S3 / Cloudflare R2", width: 460);
        TextBox Input(string label, string value = "")
        {
            var field = new TextBox { Style = (Style)form.FindResource("FluentField"), Text = value, Margin = new Thickness(0, 4, 0, 8) };
            form.AddMessage(label);
            System.Windows.Automation.AutomationProperties.SetName(field, label);
            form.Add(field);
            return field;
        }
        var endpoint = Input(UiLanguage.T("服务地址或 Cloudflare 账户 ID"));
        var region = Input(UiLanguage.T("区域"), "auto");
        var bucket = Input(UiLanguage.T("存储桶"));
        var id = Input("Access Key ID");
        form.AddMessage("Secret Access Key");
        var secret = new PasswordBox { Style = (Style)form.FindResource("FluentPasswordField"), Margin = new Thickness(0, 4, 0, 8) };
        System.Windows.Automation.AutomationProperties.SetName(secret, "Secret Access Key");
        form.Add(secret);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        form.Add(feedback);
        form.Button(UiLanguage.T("保存"), () =>
        {
            var url = endpoint.Text.Trim().TrimEnd('/');
            if (Regex.IsMatch(url, @"\A[A-Fa-f0-9]{32}\z")) url = $"https://{url}.r2.cloudflarestorage.com";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var server) || server.Scheme != Uri.UriSchemeHttps ||
                server.UserInfo.Length != 0 || server.PathAndQuery != "/" || server.Fragment.Length != 0)
            {
                feedback.Text = UiLanguage.T("请输入 HTTPS 服务地址或 Cloudflare 账户 ID。");
                return;
            }
            var connection = new S3Login(server.GetLeftPart(UriPartial.Authority), region.Text.Trim(),
                bucket.Text.Trim(), id.Text.Trim(), secret.Password.Trim());
            if (!Regex.IsMatch(connection.Region, @"\A[a-zA-Z0-9-]+\z"))
            {
                feedback.Text = UiLanguage.T("请输入有效的区域。");
                return;
            }
            if (!Regex.IsMatch(connection.Bucket, @"\A[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\z") || connection.Bucket.Contains(".."))
            {
                feedback.Text = UiLanguage.T("请输入有效的存储桶名称。");
                return;
            }
            if (connection.AccessKey.Length == 0 || connection.SecretKey.Length == 0)
            {
                feedback.Text = UiLanguage.T("请填写所有字段。");
                return;
            }
            try
            {
                var session = new CloudAccount(null, connection);
                credentials.Save(session);
                saved = session;
                form.DialogResult = true;
            }
            catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException or IOException)
            { feedback.Text = UiLanguage.T("无法保存本机登录。"); }
        }, primary: true);
        form.Button(UiLanguage.T("取消"), form.Close);
        if (form.ShowModal() == true) Ready();
    }

    private void Disconnect()
    {
        if (Running) return;
        try
        {
            credentials.Disconnect();
            saved = null;
            retryAfter = 0;
            Ready();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { status.Text = UiLanguage.T("无法删除本机登录。"); }
    }

    private void Open(string url) => DesktopLinks.Open(url, error => status.Text = error);

    private void Login(string code)
    {
        if (!dialog.IsVisible) throw new GitHubSignIn.LoginRequired();
        authenticating = true;
        close.Content = UiLanguage.T("关闭");
        account.Text = UiLanguage.F("登录码：{0}", code);
        link.Content = UiLanguage.T("复制并打开 GitHub");
        link.Visibility = Visibility.Visible;
        open = () =>
        {
            try
            {
                Clipboard.SetText(code);
                status.Text = UiLanguage.T("登录码已复制，在 GitHub 粘贴并确认。");
            }
            catch (ExternalException) { status.Text = UiLanguage.T("请在 GitHub 输入上方登录码。"); }
            Open(GitHubSignIn.Device);
        };
        open();
    }

    private void Install(string url, string user)
    {
        if (!dialog.IsVisible) throw new GitHubSignIn.LoginRequired();
        authenticating = true;
        close.Content = UiLanguage.T("关闭");
        account.Text = user;
        status.Text = UiLanguage.T("在 GitHub 选择 Only select repositories，勾选 SuzuEmojy-Library 并安装。还没有图库可先创建。All repositories 会授权访问所有仓库。");
        if (saved is null) create.Visibility = Visibility.Visible;
        link.Visibility = Visibility.Visible;
        link.Content = UiLanguage.T("打开安装页");
        open = () => Open(url);
        open();
    }

    private void Report(CloudProgress update)
    {
        string message = UiLanguage.T(update.Message);
        bar.IsIndeterminate = update.Total <= 0;
        if (update.Total > 0)
        {
            bar.Maximum = update.Total;
            bar.Value = update.Done;
            int percent = (int)(100L * update.Done / update.Total);
            message += update.Message == "正在上传到 GitHub" ? $"  {percent}%" : $"  {update.Done} / {update.Total}  ({percent}%)";
        }
        status.Text = message;
        notify("cloud-busy", message);
    }

    private async Task Run(CloudAction action, bool silent = false)
    {
        if (Running || stopped) return;
        using var cancel = new CancellationTokenSource();
        bool connecting = saved is null;
        operation = cancel;
        start.Visibility = advanced.Visibility = link.Visibility = manage.Visibility = schedule.Visibility = recent.Visibility = Visibility.Collapsed;
        bar.Visibility = Visibility.Visible;
        cancelTransfer.Visibility = connecting ? Visibility.Collapsed : Visibility.Visible;
        authenticating = connecting;
        close.Content = UiLanguage.T(connecting ? "取消" : "后台运行");
        Report(new(saved?.S3 is null ? "正在连接 GitHub…" : "正在同步…"));
        string message;
        bool success = false;
        try
        {
            if (action.Clearing && saved != null)
                Save(saved with { Hours = 0, LastSync = 0, Recent = null });
            var progress = new Progress<CloudProgress>(update =>
            {
                if (operation == cancel) Report(update);
            });
            Func<ICloudStore> connect;
            if (saved?.S3 is { } s3)
                connect = () => new CloudS3Store(s3.Endpoint, s3.Region, s3.Bucket, s3.AccessKey, s3.SecretKey, progress: progress);
            else
            {
                var login = await new GitHubSignIn(Http).Connect(saved?.GitHub, Login, Install, value =>
                    Save(saved == null ? new CloudAccount(value, null) : saved with { GitHub = value }),
                    cancel.Token, interactive: !silent);
                if (connecting)
                {
                    operation = null;
                    Ready();
                    return;
                }
                account.Text = $"{login.Login} / {GitHubSignIn.Name}";
                connect = () => new GitHubStore(login.Login, login.RepoId, login.AccessToken, progress);
            }
            authenticating = false;
            link.Visibility = create.Visibility = Visibility.Collapsed;
            close.Content = UiLanguage.T("后台运行");
            Report(new(action.Clearing ? "正在清空云端图库…" : "正在同步…"));
            CloudResult result;
            try { result = await synchronize(connect, action, progress, cancel.Token); }
            catch (CloudResetException reset)
            {
                Save(saved! with { Hours = 0, LastSync = 0, Recent = null });
                if (silent || !dialog.IsVisible || !FluentDialog.Confirm(dialog, library, UiLanguage.T("重新同步"),
                    UiLanguage.T("云图库已被清空。继续同步会把本机图片重新上传，是否继续？")))
                    throw;
                result = await synchronize(connect, new CloudAction(reset.Generation), progress, cancel.Token);
            }
            message = result.Message;
            if (!action.Clearing) Save(saved! with { LastSync = Now, Recent = result.Recent ?? saved!.Recent });
            retryAfter = 0;
            success = true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            retryAfter = Now + 900;
            message = UiLanguage.T("已取消");
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        { message = UiLanguage.T("连接中断或服务器无法访问。"); }
        catch (GitHubSignIn.PermissionRequired permission)
        {
            Pause();
            operation = null;
            Ready();
            status.Text = (silent ? UiLanguage.T("静默同步已暂停。") : "") + permission.Message;
            advanced.Visibility = Visibility.Collapsed;
            link.Content = UiLanguage.T("授权设置");
            link.Visibility = Visibility.Visible;
            open = () => Open(permission.Settings);
            notify("cloud-error", status.Text);
            return;
        }
        catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException)
        { message = UiLanguage.T("无法保存本机登录。"); }
        catch (Exception error)
        {
            if (error is GitHubSignIn.LoginRequired or CloudResetException or CloudConflictException)
                Pause();
            message = error.Message;
        }
        finally { authenticating = false; }
        operation = null;
        if (stopped) return;
        Ready();
        status.Text = UiLanguage.T(message);
        if (!success && !cancel.IsCancellationRequested)
        {
            if (retryAfter != long.MaxValue) retryAfter = Now + 900;
            else if (silent) status.Text = UiLanguage.T("静默同步已暂停。") + status.Text;
            notify("cloud-error", status.Text);
        }
    }
}
