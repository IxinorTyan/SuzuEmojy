using System;
using System.IO;
using System.Threading;
using System.Windows;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

namespace SuzuEmojy.Windows;

public partial class App : Application
{
    private DesktopSession? desktop;
    private Mutex? instance;
    private FileStream? libraryLease;

    protected override async void OnStartup(StartupEventArgs e)
    {
        FluentKeyboard.Install();
        base.OnStartup(e);
        if (e.Args.Length == 1 && e.Args[0] == PortableLayout.VerifyInstall)
        {
            try
            {
                var package = WindowsInstall.Locate(AppContext.BaseDirectory);
                Shutdown(package.Launcher is not null && (!package.Updatable || package.Version == AboutPage.InstalledVersion) &&
                    NativeWebp.Available && LegacyAnimatedGif.Available && NativeLottie.Available && WeChat.WxgfOpacity.Available ? 0 : 1);
            }
            catch (Exception) { Shutdown(1); }
            return;
        }
        try
        {
            instance = WindowsInstance.TryAcquire();
            if (instance is null)
            {
                Shutdown(0);
                return;
            }
            var portable = new DirectoryInfo(AppContext.BaseDirectory).Parent;
            if (portable is not null && File.Exists(Path.Combine(portable.FullName, PortableLayout.Launcher)) &&
                (UpdateGate.IsRunning() || UpdateGate.HasJournal(portable.FullName)))
            {
                Shutdown(1);
                return;
            }
            var install = WindowsInstall.Locate(AppContext.BaseDirectory);
            var root = install.Root;
            var data = install.Data;
            bool autostart = false;
            bool customData = false;
            bool tracePanelWake = false;
            bool traceWeChatDrag = false;
            for (var i = 0; i < e.Args.Length; i++)
            {
                if (e.Args[i] == "--autostart" && !autostart) autostart = true;
                else if (e.Args[i] == "--trace-panel-wake" && !tracePanelWake) tracePanelWake = true;
                else if (e.Args[i] == "--trace-wechat-drag" && !traceWeChatDrag) traceWeChatDrag = true;
                else if (e.Args[i] == "--data" && !customData && i + 1 < e.Args.Length)
                {
                    data = Path.GetFullPath(e.Args[++i]);
                    customData = true;
                }
                else throw new ArgumentException("Expected [--autostart] [--data <directory>] [--trace-panel-wake] [--trace-wechat-drag].");
            }
            libraryLease = LibraryRootLease.Acquire(data);
            var (library, misplaced) = await System.Threading.Tasks.Task.Run(() =>
            {
                try { IndexEditRecovery.Recover(data); }
                catch (Exception error)
                {
                    throw new IOException("图库索引恢复失败：" + error.Message +
                        "\n请保留整个图库和恢复日志，不要用旧版程序打开。" +
                        "\n退出后可在资源管理器中将原始图片目录复制到图库外的安全位置：" +
                        "\n" + Path.Combine(data, "images"), error);
                }
                StartupLibraryRefurbish.Recover(data);
                LanSyncWindowsLibrary.RecoverPending(data, CancellationToken.None);
                var snapshot = LibrarySnapshotReader.Read(data, CancellationToken.None);
                return (snapshot, StartupLibraryMigration.FindMisplaced(install, snapshot, autostart, customData));
            });
            UiLanguage.Initialize(library.String("language", "zh"));
            var commands = new LibraryCommands(root, data);
            var window = new MainWindow(library, commands: commands);
            if (traceWeChatDrag)
            {
                string trace = Path.Combine(install.DiagnosticsDirectory, "wechat-drag-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".log");
                var traceLock = new object();
                window.WeChatOleDiagnostics = message =>
                {
                    lock (traceLock) File.AppendAllText(trace, DateTime.Now.ToString("O") + " " + message + Environment.NewLine);
                };
                window.WeChatOleDiagnostics("微信拖拽目录诊断已启用；包含消息上下文标识和本地账号目录，不记录聊天正文、图片内容或密钥。");
                commands.WeChatDiagnostics = window.WeChatOleDiagnostics;
            }
            if (tracePanelWake) PanelWakeTrace.Current = new(root);
            window.StartupRegistration = LoginStartup.ForCurrentProcess(customData ? data : null, install.Launcher);
            MainWindow = window;
            desktop = new DesktopSession(window, library, data, commands,
                UpdateInstallation.For(install, data, customData));
            desktop.Start(autostart, StartupLibraryRefurbish.NeedsRun(data), misplaced);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "SuzuEmojy", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            desktop?.Dispose();
            PanelWakeTrace.Current?.Save();
            base.OnExit(e);
        }
        finally { libraryLease?.Dispose(); instance?.Dispose(); }
    }
}
