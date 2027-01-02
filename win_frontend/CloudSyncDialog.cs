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
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

internal sealed class CloudSyncDialog
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30) };
    private readonly FluentDialog dialog;
    private readonly LibrarySnapshot library;
    private readonly TextBlock account = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly ProgressBar bar = new() { Height = 4, Margin = new Thickness(0, 12, 0, 0) };
    private readonly Button start, advanced, disconnect, clear, link, create, close;
    private readonly CloudCredentials credentials;
    private readonly Func<Func<ICloudStore>, CloudAction, IProgress<CloudProgress>, CancellationToken, Task<string>> synchronize;
    private CloudAccount? saved;
    private CancellationTokenSource? operation;
    private Action? open;

    internal CloudSyncDialog(Window owner, LibrarySnapshot library, CloudCredentials credentials,
        Func<Func<ICloudStore>, CloudAction, IProgress<CloudProgress>, CancellationToken, Task<string>> synchronize)
    {
        this.library = library;
        this.credentials = credentials;
        this.synchronize = synchronize;
        dialog = new(owner, library, UiLanguage.T("云端同步"), width: 544);
        dialog.Add(account);
        dialog.Add(status);
        bar.SetResourceReference(ProgressBar.ForegroundProperty, "Accent");
        bar.SetResourceReference(ProgressBar.BackgroundProperty, "Divider");
        System.Windows.Automation.AutomationProperties.SetLabeledBy(bar, status);
        dialog.Add(bar);
        start = dialog.Button("", () => _ = Run(CloudAction.Sync), primary: true);
        advanced = dialog.Button(UiLanguage.T("S3（高级）"), ConfigureS3);
        disconnect = dialog.Button(UiLanguage.T("断开连接"), Disconnect);
        clear = dialog.Button(UiLanguage.T("清空云端"), () =>
        {
            if (FluentDialog.Confirm(dialog, library, UiLanguage.T("清空云端图库"),
                UiLanguage.F("确定清空 {0} 中的云图库？本机图片会保留，此操作无法撤销。", account.Text)))
                _ = Run(CloudAction.Clear);
        });
        create = dialog.Button(UiLanguage.T("创建私有图库"), () => Open(GitHubSignIn.Create));
        link = dialog.Button("", () => open?.Invoke());
        close = dialog.Button(UiLanguage.T("关闭"), dialog.Close);
        dialog.Closing += (_, e) =>
        {
            if (operation is null) return;
            e.Cancel = true;
            operation.Cancel();
        };
    }

    internal void Show()
    {
        try
        {
            saved = credentials.Read();
            Ready();
        }
        catch (Exception error) when (error is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            Ready();
            advanced.Visibility = start.Visibility = Visibility.Collapsed;
            disconnect.Visibility = Visibility.Visible;
            status.Text = UiLanguage.T("无法读取本机登录，请断开后重新连接。");
        }
        dialog.ShowModal();
    }

    private void Ready()
    {
        account.Text = saved?.S3?.ToString() ?? (saved?.GitHub is { } git ? $"{git.Login} / {GitHubSignIn.Name}" : "GitHub");
        start.Visibility = Visibility.Visible;
        bar.Visibility = Visibility.Collapsed;
        advanced.Visibility = saved is null ? Visibility.Visible : Visibility.Collapsed;
        start.Content = saved is null ? UiLanguage.T("连接 GitHub") : UiLanguage.T("立即同步");
        clear.Visibility = disconnect.Visibility = saved is null ? Visibility.Collapsed : Visibility.Visible;
        link.Visibility = create.Visibility = Visibility.Collapsed;
        open = null;
        close.Content = UiLanguage.T("关闭");
        status.Text = saved is null ? UiLanguage.T("连接或创建私有图库。手机和电脑请使用同一 GitHub 账号。")
            : UiLanguage.T("同步图片、分组、关键词和删除操作。");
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
        try
        {
            credentials.Disconnect();
            saved = null;
            Ready();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { status.Text = UiLanguage.T("无法删除本机登录。"); }
    }

    private void Open(string url) => DesktopLinks.Open(url, error => status.Text = error);

    private void Login(string code)
    {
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
    }

    private async Task Run(CloudAction action)
    {
        using var cancel = new CancellationTokenSource();
        bool connecting = saved is null;
        operation = cancel;
        start.Visibility = advanced.Visibility = link.Visibility = clear.Visibility = disconnect.Visibility = Visibility.Collapsed;
        close.Content = UiLanguage.T("取消");
        status.Text = saved?.S3 is null ? UiLanguage.T("正在连接 GitHub…") : UiLanguage.T("正在同步…");
        string message;
        try
        {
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
                {
                    var session = new CloudAccount(value, null);
                    credentials.Save(session);
                    saved = session;
                }, cancel.Token);
                if (connecting)
                {
                    operation = null;
                    Ready();
                    return;
                }
                account.Text = $"{login.Login} / {GitHubSignIn.Name}";
                connect = () => new GitHubStore(login.Login, login.RepoId, login.AccessToken, progress);
            }
            link.Visibility = create.Visibility = Visibility.Collapsed;
            bar.Visibility = Visibility.Visible;
            Report(new(action.Clearing ? "正在清空云端图库…" : "正在同步…"));
            try { message = await synchronize(connect, action, progress, cancel.Token); }
            catch (CloudResetException reset)
            {
                if (!FluentDialog.Confirm(dialog, library, UiLanguage.T("重新同步"),
                    UiLanguage.T("云图库已被清空。继续同步会把本机图片重新上传，是否继续？")))
                {
                    operation = null;
                    Ready();
                    return;
                }
                message = await synchronize(connect, new CloudAction(reset.Generation), progress, cancel.Token);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            operation = null;
            dialog.Close();
            return;
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        { message = UiLanguage.T("连接中断或服务器无法访问。"); }
        catch (GitHubSignIn.PermissionRequired permission)
        {
            operation = null;
            Ready();
            status.Text = permission.Message;
            clear.Visibility = advanced.Visibility = Visibility.Collapsed;
            link.Content = UiLanguage.T("授权设置");
            link.Visibility = Visibility.Visible;
            open = () => Open(permission.Settings);
            return;
        }
        catch (Exception error) when (error is CryptographicException or UnauthorizedAccessException)
        { message = UiLanguage.T("无法保存本机登录。"); }
        catch (Exception error) { message = error.Message; }
        operation = null;
        Ready();
        status.Text = UiLanguage.T(message);
    }
}
