using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

public partial class AboutPage : UserControl
{
    private readonly Func<CancellationToken, Task<AvailableRelease?>> request;
    private CancellationTokenSource? checking;
    private AvailableRelease? available;
    private readonly OperationScope work = new();
    internal OperationScope PageWork => work;
    internal static readonly string InstalledVersion = (typeof(AboutPage).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "2.0.2").Split('+')[0];

    internal AboutPage(WindowsReleaseService updates, UpdateInstallation? installation = null,
        Func<StagedUpdate, Task>? install = null) : this(cancellation => updates.Check(InstalledVersion, cancellation))
    {
        DownloadUpdate.Click += async (_, _) =>
        {
            if (install is not null && installation?.Staged is { } stage)
            {
                CheckUpdate.IsEnabled = DownloadUpdate.IsEnabled = false;
                try { await install(stage); }
                catch (Exception error)
                {
                    Status.Show(UiLanguage.T("无法安装更新"), error.Message, warning: true, persistent: true);
                    Trace.TraceWarning("Could not start updater: {0}", error.Message);
                }
                finally { CheckUpdate.IsEnabled = DownloadUpdate.IsEnabled = true; }
            }
            else await Download(updates, installation);
        };
        CheckUpdate.Click += (_, _) =>
        {
            if (installation is not null) installation.Staged = null;
        };
        if (installation?.Staged is { } staged) ShowStaged(staged.Version);
    }

    internal AboutPage(Func<CancellationToken, Task<AvailableRelease?>> request, Action<string>? launchLink = null,
        Action<string>? copyText = null)
    {
        this.request = request;
        InitializeComponent();
        AuthorBio.Text = UiLanguage.T("常年多账号切换导致表情包互不相通，四处翻找极为繁琐，于是从零写下了 SuzuEmojy。\n致力于打造极致顺手、轻量快速的本地斗图与表情管理体验。希望这款小工具能陪伴你的每一次日常聊天与斗图！✨");
        LicenseStatement.Text = UiLanguage.T("1. 仅供个人学习与备份：表情扫描与贴纸下载仅用于用户对合法拥有资源的本地备份与整理。\n2. 遵守平台与法规规范：请在遵守相关法律法规及对应平台服务条款的前提下使用本软件。\n3. 尊重原创版权：表情包与贴纸资源著作权归原作者所有，请勿用于未经授权的商业用途或侵权传播。");
        VersionText.Text = UiLanguage.T("版本 ") + InstalledVersion;
        Features.ItemsSource = AboutPageContent.Features;
        CheckUpdate.Click += async (_, _) => await Check();
        Link(OpenProject, DesktopLinks.Project);
        Link(OpenAuthor, DesktopLinks.Author);
        Link(OpenReleases, WindowsReleaseService.Releases);
        Link(OpenLicense, DesktopLinks.Project + "/blob/main/LICENSE");
        CopyGroup.Click += (_, _) =>
        {
            try { (copyText ?? Clipboard.SetText)("834586488"); }
            catch (System.Runtime.InteropServices.ExternalException error) { Status.Show(UiLanguage.T("复制群号"), error.Message, warning: true); }
        };
        foreach (var item in AboutPageContent.Credits)
        {
            var entry = new Button { Content = UiLanguage.T("访问仓库"), Style = (Style)FindResource("FluentPushButton") };
            Link(entry, item.Uri);
            Credits.Children.Add(new SettingCard($"{item.Name} · {item.Author}", item.Detail,
                "M2,8 L7,3 L10,6 M6,10 L9,13 L14,8 M6,10 L10,6", entry));
        }

        void Link(Button button, string url) => button.Click += (_, _) =>
        {
            if (launchLink is not null) launchLink(url);
            else DesktopLinks.Open(url, error => Status.Show(UiLanguage.T("打开链接失败"), error, warning: true));
        };
    }

    private async Task Check()
    {
        if (checking is not null) return;
        var operation = new CancellationTokenSource(TimeSpan.FromSeconds(38));
        checking = operation;
        CheckUpdate.IsEnabled = false;
        DownloadUpdate.Content = UiLanguage.T("下载更新…");
        DownloadUpdate.Visibility = Visibility.Collapsed;
        available = null;
        Status.Show(UiLanguage.T("检查更新"), UiLanguage.T("正在检查…"), persistent: true);
        Notes.Text = "";
        try
        {
            var release = await request(operation.Token);
            if (!ReferenceEquals(checking, operation)) return;
            if (release is null) Status.Show(UiLanguage.T("检查更新"), UiLanguage.T("没有可用的 Windows 2.x 更新。"), persistent: true);
            else
            {
                Status.Show(UiLanguage.T("发现新版本"), release.Version, persistent: true);
                Notes.Text = release.Notes;
                available = release;
                if (release.Name is not null) DownloadUpdate.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(checking, operation)) Status.Show(UiLanguage.T("检查更新失败"), UiLanguage.T("检查更新超时。"), warning: true);
        }
        catch (Exception error)
        {
            if (ReferenceEquals(checking, operation))
                Status.Show(UiLanguage.T("检查更新失败"), UiLanguage.T("暂时无法读取发布信息，可以重试或打开发布页。"), warning: true);
            Trace.TraceWarning("Release check failed: {0}", error.Message);
        }
        finally
        {
            operation.Dispose();
            if (ReferenceEquals(checking, operation)) { checking = null; CheckUpdate.IsEnabled = true; }
        }
    }

    private void ShowStaged(string version)
    {
        DownloadUpdate.Content = UiLanguage.T("重启并安装");
        DownloadUpdate.Visibility = Visibility.Visible;
        Status.Show("下载及校验完成", UiLanguage.F("版本 {0} 已就绪。安装不会修改图库。", version), persistent: true);
    }

    private async Task Download(WindowsReleaseService updates, UpdateInstallation? installation)
    {
        if (checking is not null || work.IsBusy || available is not { Name: { } name } release) return;
        string? destination = null;
        if (installation is null)
        {
            var picker = new SaveFileDialog { FileName = name, Filter = "ZIP|*.zip", OverwritePrompt = true };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
            destination = picker.FileName;
        }
        using var operation = work.Begin(LeavePolicy.CancelAndWait, DownloadProgress.ShowCancelling);
        CheckUpdate.IsEnabled = DownloadUpdate.IsEnabled = false;
        Status.Dismiss();
        DownloadProgress.Begin(UiLanguage.T("下载更新"), UiLanguage.T("正在校验发布信息…"), () => work.RequestCancel());
        try
        {
            destination ??= installation!.PrepareDownload();
            var digest = await updates.Save(InstalledVersion, release.Version, destination,
                operation.Progress(update =>
                {
                    if (!operation.Token.IsCancellationRequested)
                        DownloadProgress.Report(update with { Detail = update.Detail ?? UiLanguage.F("正在下载：{0}%", update.Current) });
                }), operation.Token);
            if (installation is null)
                Status.Show(UiLanguage.T("下载及校验完成"), UiLanguage.T("请解压到新目录；不会覆盖当前安装或图库。"), persistent: true);
            else
            {
                installation.Staged = new(release.Version, digest);
                ShowStaged(release.Version);
            }
        }
        catch (Exception error)
        {
            if (!operation.Token.IsCancellationRequested)
                Status.Show(UiLanguage.T("下载更新失败"), UiLanguage.T("可以重试或打开发布页。"), warning: true, persistent: true);
            Trace.TraceWarning("Release download failed: {0}", error.Message);
        }
        finally
        {
            operation.StopReporting();
            DownloadProgress.Dismiss();
            CheckUpdate.IsEnabled = DownloadUpdate.IsEnabled = true;
        }
    }

    internal void Cancel()
    {
        var operation = checking;
        checking = null;
        operation?.Cancel();
        Status.Dismiss();
    }
}
