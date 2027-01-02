using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows.Desktop;

// Bridges the gallery window to the Windows shell; only the real entry point creates a session.
internal sealed class DesktopSession : IDisposable
{
    private readonly MainWindow window;
    private LibrarySnapshot settings;
    private readonly LibraryCommands commands;
    private readonly string data;
    private readonly QuickPanelResults results;
    private StickerSendMedia sendMedia;
    private readonly string cache;
    private readonly IPastePlatform input;
    private readonly FileClipboard.Writer writeClipboard;
    private readonly AutoPaste paste;
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer wakeTimer;
    private readonly DispatcherTimer closeTimer;
    private readonly PanelWake wake = new();
    private Window? openingPanel;
    private TaskCompletionSource<bool>? openingQuick;
    private readonly nint handle;
    private readonly MainWindowPlacement placement;
    internal PanelWindowLifecycle MainPresentation { get; }
    private readonly InboxMonitor inbox;
    private readonly CancellationTokenSource maintenance = new();
    private Task warmup = Task.CompletedTask;
    private Task importIndexWarmup = Task.CompletedTask;
    private bool importIndexStarted, importIndexAgain;
    private readonly ForegroundObservation? foregroundObservation;
    private PasteTarget? lastMainPasteTarget;
    private readonly HwndSource? hotkeyMessages;
    private readonly TrayIcon? tray;
    private GlobalHotkey? hotkey, quickHotkey;
    private int pendingRecents;
    private QuickPanel? quickPanel;
    private QuickPanel? sendingQuickPanel;
    private Action<Sticker>? quickActivate;
    private PendingCopy? preparing;
    private string? mainHotkeyError, quickHotkeyError;
    private bool recordingHotkey;
    private bool disposed, exiting, exitRequested;

    private sealed class PendingCopy(Window panel, CancellationTokenSource cancellation, PasteTarget? target, bool mayHandoff)
    {
        internal Window Panel { get; } = panel;
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal PasteTarget? Target { get; } = target;
        internal bool MayHandoff { get; set; } = mayHandoff;
    }

    internal DesktopSession(MainWindow window, LibrarySnapshot settings, string data, LibraryCommands commands,
        UpdateInstallation? update = null, IPastePlatform? input = null, FileClipboard.Writer? writeClipboard = null,
        Func<DisplayArea[]>? displays = null)
    {
        this.window = window;
        this.settings = settings;
        this.commands = commands;
        this.data = data;
        this.input = input ?? new WindowsInput();
        this.writeClipboard = writeClipboard ?? FileClipboard.TryCopy;
        window.Updates = update;
        window.InstallUpdate = update is null ? null : release => InstallUpdate(update, release);
        cache = Path.Combine(data, "cache", "gif_output");
        results = new QuickPanelResults(settings);
        sendMedia = new StickerSendMedia(cache, settings.Flag("convert_static_to_gif", true));
        paste = new AutoPaste(this.input, TimeProvider.System);
        timer = new DispatcherTimer(DispatcherPriority.Input, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += OnPasteTick;
        wakeTimer = new DispatcherTimer(DispatcherPriority.Input, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        wakeTimer.Tick += FinishActivation;
        closeTimer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(100) };
        closeTimer.Tick += FinishClosing;
        MainPresentation = new(window, window.Root, () => window.Wallpaper.ImageReady);
        placement = new MainWindowPlacement(window, new WindowPlacementStore(data), displays);
        inbox = new InboxMonitor(data, window.Dispatcher, window.ImportInbox);
        handle = placement.Handle;
        if (input is null)
        {
            foregroundObservation = new(ObservePasteForeground);
            // A message-only HWND keeps both shortcuts alive while the panel is hidden.
            hotkeyMessages = GlobalHotkey.CreateMessageHost();
            try { tray = TrayIcon.TryCreate(window.MenuPalette, ShowFromTray, OpenSettings, Exit); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                Trace.TraceWarning("Cannot create tray icon: {0}", error.Message);
            }
            BindHotkeys();
        }
        window.LibraryChanged += RefreshLibrary;
        window.ImagesResized += () => quickPanel?.Gallery.InvalidateThumbnails();
        window.HotkeyRecordingChanged += SetHotkeyRecording;
        window.StickerActivated += CopyMainSticker;
        window.Gallery.DragFilePath = DragFilePath;
        window.Activated += WindowActivated;
        window.Deactivated += WindowDeactivated;
        window.IsVisibleChanged += PanelVisibilityChanged;
        window.Closing += WindowClosing;
        SystemEvents.UserPreferenceChanged += SystemPreferenceChanged;
    }

    private void SystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        // SystemEvents may call back on its own thread. Read the effective mode
        // on the UI thread; explicit light/dark modes are unaffected.
        window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (disposed || window.AppliedDark == settings.Dark) return;
            window.RefreshAppearance();
            quickPanel?.RefreshAppearance(settings);
        }));
    }

    private void BindHotkeys()
    {
        if (recordingHotkey || hotkeyMessages is null) return;
        hotkey?.Dispose();
        quickHotkey?.Dispose();
        hotkey = GlobalHotkey.TryRegister(hotkeyMessages, 1, settings.String("global_hotkey", "ctrl+shift+e"), ToggleFromHotkey,
            out var mainError);
        quickHotkey = GlobalHotkey.TryRegister(hotkeyMessages, 2, settings.String("quick_panel_hotkey", "alt+2"), ToggleQuickPanel,
            out var quickError);
        bool changed = mainError != mainHotkeyError || quickError != quickHotkeyError;
        mainHotkeyError = mainError;
        quickHotkeyError = quickError;
        window.ShowHotkeyStatus(mainError, quickError, announce: changed && window.IsVisible);
    }

    private void SetHotkeyRecording(bool recording)
    {
        if (recordingHotkey == recording) return;
        recordingHotkey = recording;
        if (!recording) { BindHotkeys(); return; }
        // Let the settings field receive even the two currently registered combinations.
        hotkey?.Dispose();
        quickHotkey?.Dispose();
        hotkey = quickHotkey = null;
    }

    private void RefreshLibrary(LibrarySnapshot snapshot)
    {
        bool newImages = snapshot.Images.Length > settings.Images.Length;
        results.Refresh(snapshot);
        bool bindingsChanged = settings.String("global_hotkey", "ctrl+shift+e") != snapshot.String("global_hotkey", "ctrl+shift+e") ||
            settings.String("quick_panel_hotkey", "alt+2") != snapshot.String("quick_panel_hotkey", "alt+2");
        bool sendFormatChanged = settings.Flag("convert_static_to_gif", true) != snapshot.Flag("convert_static_to_gif", true);
        settings = snapshot;
        if (newImages && importIndexStarted) _ = WarmImportIndex();
        if (sendFormatChanged) sendMedia = new StickerSendMedia(cache, settings.Flag("convert_static_to_gif", true));
        if (bindingsChanged) BindHotkeys();
        // Keep the departing surface stable until the next wake.
        if (quickPanel is { IsDismissing: false } panel)
            panel.RefreshFromLibrary(snapshot, window.QuickThumbnailSize);
    }

    private void OpenSettings()
    {
        if (window.LibraryBusy || !window.IsEnabled) return;
        ShowFromTray();
        window.ShowSettings();
    }

    internal void Start(bool autostart, bool refurbish = false, MisplacedLibrary? misplaced = null)
    {
        window.Refurbishing = refurbish && misplaced is null;
        if (!autostart || tray is null)
        {
            ShowMain();
            window.ShowHotkeyStatus(mainHotkeyError, quickHotkeyError, announce: true);
        }
        else if ((mainHotkeyError ?? quickHotkeyError) is { } message) tray.NotifyHotkeysUnavailable(message);
        if (misplaced is not null && OpenInstallFolderForMigration(misplaced))
        {
            Exit();
            return;
        }
        window.Refurbishing = refurbish;
        warmup = WarmIndexes(StartupLibraryMigration.ShouldReportMaintenance(data, settings, refurbish), maintenance.Token);
    }

    private bool OpenInstallFolderForMigration(MisplacedLibrary misplaced)
    {
        var dialog = new FluentDialog(window, settings, "发现放错位置的旧图库", width: 520);
        dialog.AddMessage($"发现旧图库：\n{misplaced.Source}\n\n新版读取：\n{misplaced.Target}\n\n" +
            "退出后，先将外层已有的 data 改名备份，再把完整的旧 data 复制到 SuzuEmojy.exe 同级。不要合并目录。" +
            "放好后重新启动，等待首次后台维护完成。", MessageBoxImage.Warning);
        dialog.Button("打开安装目录并退出", () =>
        {
            try
            {
                using var explorer = Process.Start(new ProcessStartInfo(Path.GetDirectoryName(misplaced.Target)!) { UseShellExecute = true });
                dialog.DialogResult = true;
            }
            catch (Win32Exception error)
            {
                FluentDialog.ShowMessage(dialog, settings, "无法打开安装目录", error.Message, MessageBoxImage.Error);
            }
        }, primary: true);
        dialog.Button("继续使用当前图库", dialog.Close);
        return dialog.ShowModal() == true;
    }

    private async Task WarmIndexes(bool reportMaintenance, CancellationToken cancellation)
    {
        string? issue = null;
        try
        {
            if (window.Refurbishing)
            {
                try
                {
                    if (await commands.RefurbishOnStartup(cancellation) is { } refurbished && !disposed)
                        window.AcceptRefurbishedLibrary(refurbished);
                    if (reportMaintenance && StartupLibraryRefurbish.NeedsRun(data))
                        issue = "图库翻新未完成，请检查可用磁盘空间及图库访问权限。";
                }
                finally { window.Refurbishing = false; }
            }
            if (disposed || cancellation.IsCancellationRequested) return;
            inbox.Start();
            var repair = await commands.Run(new StartupMaintenance(), reload: true, cancellation);
            if (disposed || cancellation.IsCancellationRequested) return;
            issue = repair.Result.Error ?? issue;
            if (repair.Snapshot is { } snapshot) window.AcceptSnapshot(snapshot, null, updateSettings: false, preserveSelection: true);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) { issue = error.Message; }
        if (disposed || cancellation.IsCancellationRequested || exitRequested) return;
        if (issue is not null) Trace.TraceWarning("Could not maintain the old library: {0}", issue);
        if (reportMaintenance)
        {
            bool failed = issue is not null;
            var title = failed ? "图库维护未完成" : "图库维护完成";
            var message = failed ? $"{issue}\n请保留旧图库备份。" : "首次后台维护已完成。";
            if ((window.IsVisible && window.WindowState != WindowState.Minimized) || tray is null)
                window.GalleryNotice.Show(title, message, warning: failed);
            else tray.NotifyLibraryMaintenance(title, message, failed);
        }
        try
        {
            importIndexStarted = true;
            _ = WarmImportIndex(startup: true);
            await commands.Run(new IdentityWarmup(), reload: false, cancellation);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Trace.TraceWarning("Could not warm library indexes: {0}", error.Message); }
    }

    private Task WarmImportIndex(bool startup = false)
    {
        importIndexAgain = true;
        if (!importIndexWarmup.IsCompleted) return importIndexWarmup;
        return importIndexWarmup = Run();

        async Task Run()
        {
            try
            {
                do
                {
                    importIndexAgain = false;
                    await commands.Run(new ImportIndexWarmup(startup), reload: false, maintenance.Token);
                    startup = false;
                }
                while (importIndexAgain && !maintenance.IsCancellationRequested);
            }
            catch (OperationCanceledException) { }
            catch (IOException error) { Trace.TraceWarning("Could not refresh import identity indexes: {0}", error.Message); }
        }
    }

    private void ShowMain() => _ = MainPresentation.Show(place: placement.BeforeShow,
        requestActivation: () => { if (!window.IsActive) window.Activate(); });

    private void ShowFromTray()
    {
        foregroundObservation?.Sample();
        CancelHandoff();
        ClearWake();
        quickPanel?.Dismiss();
        if (!window.ShowGalleryPage()) return;
        ShowMain();
    }

    private void ToggleFromHotkey()
    {
        if (window.RecordingHotkey) return;
        // Snapshot the recipient before any cancellation or window preparation.
        var target = paste.CaptureForeground();
        CancelHandoff();
        ClearWake();
        bool hideMain = window.IsVisible && !MainPresentation.IsDismissing && window.WindowState != WindowState.Minimized && input.Foreground == handle;
        quickPanel?.Dismiss();
        if (hideMain)
        {
            placement.Flush();
            MainPresentation.Dismiss();
            return;
        }
        if (!window.ShowGalleryPage()) return;
        BeginActivation(window, handle, target);
        _ = MainPresentation.Show(place: placement.BeforeShow,
            requestActivation: () => ActivateFromHotkey(window, handle));
    }

    internal void ToggleQuickPanel()
    {
        if (window.RecordingHotkey) return;
        // The first wake constructs the panel. It must not precede focus capture.
        var target = paste.CaptureForeground();
        CancelHandoff();
        ClearWake();
        var panel = quickPanel ?? CreateQuickPanel();
        if (panel.IsVisible && !panel.IsDismissing) { panel.Dismiss(); return; }
        // A hotkey during the fade reverses it without hiding the window first.
        var prepared = PrepareQuickPanelForWake(panel);
        if (prepared is null) return;
        panel = prepared;
        panel.RefreshFromLibrary(settings, window.QuickThumbnailSize, resetSearch: true);
        // Reverse in place; moving a partially visible HWND first exposes the old frame at the cursor.
        nint panelHandle = panel.IsVisible ? (nint)new WindowInteropHelper(panel).Handle : CursorPlacement.Move(panel, panel.RequestedSize);
        var activation = BeginActivation(panel, panelHandle, target);
        _ = panel.Presentation.Show(requestActivation: () => ActivateFromHotkey(panel, panelHandle), activation: activation);
    }

    internal QuickPanel? PrepareQuickPanelForWake(QuickPanel panel, Func<QuickPanel, bool>? prepare = null)
    {
        prepare ??= candidate => candidate.Presentation.PrepareForWake();
        if (prepare(panel)) return panel;
        // Never reopen a window whose native input state is uncertain.
        // Retire the cached HWND and retry with a newly constructed panel.
        ReleaseQuickPanel();
        panel = CreateQuickPanel();
        if (prepare(panel)) return panel;
        ReleaseQuickPanel();
        const string message = "快速面板无法恢复，请再次尝试快捷键。";
        if (tray is not null) tray.NotifyHotkeysUnavailable(message);
        else Trace.TraceWarning(message);
        return null;
    }

    private QuickPanel CreateQuickPanel()
    {
        var panel = new QuickPanel(settings, results, commands: commands);
        panel.Gallery.DragFilePath = DragFilePath;
        quickPanel = panel;
        panel.ThumbnailSizeChanged += window.SetQuickThumbnailSize;
        quickActivate = sticker => CopySticker(panel, sticker, hide: true);
        panel.StickerActivated += quickActivate;
        panel.Activated += WindowActivated;
        panel.Deactivated += WindowDeactivated;
        panel.IsVisibleChanged += PanelVisibilityChanged;
        panel.Closing += QuickClosing;
        return panel;
    }

    private void PanelVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && sender is Window panel) EndPanelHandoff(panel);
    }

    private void QuickClosing(object? sender, CancelEventArgs e)
    {
        if (exiting || sender is not QuickPanel panel) return;
        e.Cancel = true; // Alt+F4 dismisses the panel without invalidating the reusable HWND.
        panel.Dismiss();
    }

    private Task<bool>? BeginActivation(Window panel, nint panelHandle, PasteTarget? target)
    {
        if (ReferenceEquals(panel, window) && target is not null) lastMainPasteTarget = target;
        openingPanel = panel;
        openingQuick = panel is QuickPanel ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        wake.Begin(panelHandle, target);
        wakeTimer.Start();
        return openingQuick?.Task;
    }

    private void ActivateFromHotkey(Window panel, nint panelHandle)
    {
        // Invoke synchronously from WM_HOTKEY, while Windows is processing the user's gesture.
        if (input.Foreground != panelHandle) input.RestoreForeground(panelHandle);
        if (input.Foreground != panelHandle) panel.Activate();
        ConfirmActivation(panel);
    }

    private bool ConfirmActivation(Window panel)
    {
        if (!ReferenceEquals(panel, openingPanel) || !wake.Confirm(new WindowInteropHelper(panel).Handle, input.Foreground))
            return false;
        openingPanel = null;
        wakeTimer.Stop();
        var opening = openingQuick;
        openingQuick = null;
        if (panel is QuickPanel quick) quick.FocusSearch();
        opening?.TrySetResult(true);
        return true;
    }

    private void FinishActivation(object? sender, EventArgs e)
    {
        wakeTimer.Stop();
        var panel = openingPanel;
        if (panel is null || ConfirmActivation(panel)) return;
        ClearWake();
    }

    private void CopyMainSticker(Sticker sticker) =>
        CopySticker(window, sticker, settings.Flag("hide_main_after_paste", false) && (tray is not null || hotkey is not null));

    private void ObservePasteForeground(nint foreground)
    {
        if (input.Identify(foreground)?.Process != input.OwnProcess)
            lastMainPasteTarget = paste.CaptureWindow(foreground);
    }

    private string? DragFilePath(Sticker sticker)
    {
        if (!window.Refurbishing) return sticker.Path;
        try { return commands.CaptureRefurbishingImage(sticker.Path, CancellationToken.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Cannot prepare sticker drag: {0}", error.Message);
            return null;
        }
    }

    private async void CopySticker(Window panel, Sticker sticker, bool hide)
    {
        if (ReferenceEquals(panel, window) && MainPresentation.IsDismissing) return;
        CancelSend();
        var panelHandle = new WindowInteropHelper(panel).Handle;
        var foreground = input.Foreground;
        // As in 1.x, main-panel clicks use the last external input even without
        // a hotkey. Quick-panel clicks use only their own captured wake target.
        // Freeze either target now, before the asynchronous clipboard work.
        var target = wake.Destination(panelHandle, foreground);
        if (ReferenceEquals(panel, window) && foreground == panelHandle) target = lastMainPasteTarget;
        if (foreground != panelHandle && WakeBelongsTo(panel)) ClearWake();
        uint baseline = input.ClipboardSequence;
        using var request = new CancellationTokenSource();
        var copy = preparing = new(panel, request, target, foreground == panelHandle);
        FileClipboard.CopyResult copied = FileClipboard.CopyResult.Failed;
        uint sequence = 0;
        try
        {
            var source = window.Refurbishing
                ? await Task.Run(() => commands.CaptureRefurbishingImage(sticker.Path, request.Token), request.Token)
                : sticker.Path;
            var media = await sendMedia.Prepare(source, request.Token);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (request.IsCancellationRequested) return;
                // Clipboard ownership belongs to the session, not a replaceable quick panel.
                copied = writeClipboard(handle, media, baseline, out sequence);
                if (copied != FileClipboard.CopyResult.Busy || attempt == 3) break;
                await Task.Delay(20, request.Token);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Trace.TraceWarning("Cannot prepare sticker copy: {0}", error.Message); }
        finally { if (ReferenceEquals(preparing, copy)) preparing = null; }

        if (request.IsCancellationRequested) return;
        bool ownsPanel = copy.MayHandoff && input.Foreground == panelHandle;
        if (copied != FileClipboard.CopyResult.Copied)
        {
            if (copied != FileClipboard.CopyResult.Superseded)
            {
                if (ownsPanel) MessageBox.Show(panel, UiLanguage.T("无法复制图片，请检查文件后重试。"), UiLanguage.T("复制失败"));
                else Trace.TraceWarning("Could not copy the selected sticker: {0}.", copied);
            }
            return;
        }
        if (ownsPanel) ClearWake();
        results.Record(sticker);
        bool armed;
        // RestoreForeground can synchronously raise Deactivated. Let the send
        // choose the dismissal after it has armed the handoff.
        var quick = hide && ownsPanel ? panel as QuickPanel : null;
        sendingQuickPanel = quick;
        try
        {
            armed = ownsPanel && copy.Target is { } destination && paste.Begin(destination, panelHandle, sequence,
                !hide && ReferenceEquals(panel, window) && window.IsVisible ? MainPresentation.ParkForPaste : null);
        }
        finally { sendingQuickPanel = null; }
        if (hide && ownsPanel && panel.IsVisible)
        {
            if (ReferenceEquals(panel, window)) placement.Flush();
            // The paste request waits for its own recipient. If foreground is
            // still here, the same dismissal releases it once the fade is done.
            if (quick is not null) quick.Dismiss();
            else MainPresentation.Dismiss();
        }
        if (!hide && ReferenceEquals(panel, window) && window.IsVisible)
            window.GalleryNotice.ShowCopyConfirmation(UiLanguage.T("已复制表情"), UiLanguage.T("可使用 Ctrl+V 粘贴。"));
        if (armed) timer.Start();
        else if (copy.Target is not null) tray?.NotifyPasteSkipped();
        SaveRecent(sticker);
    }

    private async void SaveRecent(Sticker sticker)
    {
        pendingRecents++;
        try
        {
            await window.RecordRecent(sticker, settings.RecentLimit);
        }
        catch (Exception error) { Trace.TraceWarning("Cannot save recent sticker: {0}", error.Message); }
        finally
        {
            pendingRecents--;
            if (exitRequested && !disposed && pendingRecents == 0) Exit();
        }
    }

    private void OnPasteTick(object? sender, EventArgs e)
    {
        var status = paste.Tick();
        if (status == PasteStatus.Waiting) return;
        timer.Stop();
        MainPresentation.ResumeAfterPaste();
        if (status == PasteStatus.Skipped) tray?.NotifyPasteSkipped();
    }

    private void CancelSend(bool restoreMain = true)
    {
        preparing?.Cancellation.Cancel();
        preparing = null;
        CancelHandoff(restoreMain);
    }

    private void CancelHandoff(bool restoreMain = true)
    {
        if (preparing is { } copy) copy.MayHandoff = false;
        timer.Stop();
        paste.Cancel();
        if (restoreMain) MainPresentation.ResumeAfterPaste();
    }

    private void ClearWake()
    {
        wakeTimer.Stop();
        openingPanel = null;
        openingQuick?.TrySetResult(false);
        openingQuick = null;
        wake.Clear();
    }

    private bool WakeBelongsTo(Window panel) => wake.Panel != 0 && wake.Panel == new WindowInteropHelper(panel).Handle;

    private void WindowActivated(object? sender, EventArgs e)
    {
        if (sender is not Window panel) return;
        if (panel is QuickPanel { IsDismissing: true } departing)
        {
            CancelHandoff();
            departing.Presentation.HideImmediately();
            return;
        }
        // The HWND may already be foreground when the first card is clicked,
        // before WPF delivers Activated. That event belongs to the same wake.
        // A real departure clears the wake in WindowDeactivated.
        if (WakeBelongsTo(panel)) ConfirmActivation(panel);
        else CancelHandoff();
    }

    private void EndPanelHandoff(Window panel)
    {
        if (preparing is { } copy && ReferenceEquals(copy.Panel, panel)) copy.MayHandoff = false;
        if (WakeBelongsTo(panel)) ClearWake();
    }

    private void WindowDeactivated(object? sender, EventArgs e)
    {
        if (sender is not Window panelWindow) return;
        if (WakeBelongsTo(panelWindow) && !wake.Activated) return; // Activation may not have completed yet.
        EndPanelHandoff(panelWindow);
        if (sender is QuickPanel { IsVisible: true, IsDismissing: false } panel && !ReferenceEquals(panel, sendingQuickPanel))
            panel.Dismiss();
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        placement.Flush();
        window.FlushSettings();
        if (tray is null && !exiting && window.CloudRunning)
        {
            e.Cancel = true;
            window.CancelCloud();
            closeTimer.Start();
            return;
        }
        if (!exiting && window.Refurbishing)
        {
            e.Cancel = true;
            CancelHandoff(restoreMain: false);
            if (tray is null) Exit();
            else MainPresentation.Dismiss();
            return;
        }
        if (DefersWindowClose(exiting, window.HasPendingWrite, pendingRecents))
        {
            // FlushSettings can start a write during Closing. Preserve the
            // request so the user does not have to click × again.
            e.Cancel = true;
            closeTimer.Start();
            return;
        }
        closeTimer.Stop();
        if (exiting || tray is null) CancelSend(restoreMain: false);
        else CancelHandoff(restoreMain: false);
        ClearWake();
        if (exiting || tray is null) return;
        e.Cancel = true;
        MainPresentation.Dismiss();
    }

    internal static bool DefersWindowClose(bool exiting, bool hasPendingWrite, int pendingRecents) =>
        !exiting && (hasPendingWrite || pendingRecents != 0);

    private void FinishClosing(object? sender, EventArgs e)
    {
        if ((exitRequested || tray is null) && window.CloudRunning) return;
        if (DefersWindowClose(exiting, window.HasPendingWrite, pendingRecents)) return;
        closeTimer.Stop();
        if (exitRequested) Exit();
        else window.Close();
    }

    private void Exit()
    {
        placement.Flush();
        window.FlushSettings();
        if (window.CloudRunning)
        {
            exitRequested = true;
            window.CancelCloud();
            closeTimer.Start();
            return;
        }
        if (window.Refurbishing)
        {
            exitRequested = true;
            maintenance.Cancel();
            closeTimer.Start();
            return;
        }
        if (window.HasPendingWrite || !window.IsEnabled) return;
        if (pendingRecents != 0) { exitRequested = true; return; }
        exiting = true;
        Application.Current.Shutdown();
    }

    private async Task InstallUpdate(UpdateInstallation installation, StagedUpdate release)
    {
        placement.Flush();
        window.FlushSettings();
        bool CanExit() => !window.CloudRunning && !window.HasPendingWrite && pendingRecents == 0 && warmup.IsCompleted;
        if (!CanExit()) throw new InvalidOperationException("图库仍在写入，请稍后重试。");
        window.IsEnabled = false;
        try
        {
            using var helper = await Task.Run(() => installation.Start(release));
            if (disposed || !CanExit())
            {
                UpdateInstallation.Stop(helper);
                throw new InvalidOperationException("图库仍在写入，请稍后重试。");
            }
            exiting = true;
            Application.Current.Shutdown();
        }
        finally { if (!exiting && !disposed) window.IsEnabled = true; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SystemEvents.UserPreferenceChanged -= SystemPreferenceChanged;
        foregroundObservation?.Dispose();
        placement.Dispose();
        inbox.Dispose();
        maintenance.Cancel();
        maintenance.Dispose();
        CancelSend(restoreMain: false);
        ClearWake();
        timer.Tick -= OnPasteTick;
        closeTimer.Stop();
        closeTimer.Tick -= FinishClosing;
        wakeTimer.Tick -= FinishActivation;
        window.StickerActivated -= CopyMainSticker;
        window.Gallery.DragFilePath = null;
        window.Activated -= WindowActivated;
        window.Deactivated -= WindowDeactivated;
        window.IsVisibleChanged -= PanelVisibilityChanged;
        window.Closing -= WindowClosing;
        window.LibraryChanged -= RefreshLibrary;
        window.HotkeyRecordingChanged -= SetHotkeyRecording;
        ReleaseQuickPanel();
        quickHotkey?.Dispose();
        hotkey?.Dispose();
        hotkeyMessages?.Dispose();
        tray?.Dispose();
    }

    private void ReleaseQuickPanel()
    {
        if (quickPanel is { } panel)
        {
            if (WakeBelongsTo(panel)) ClearWake();
            panel.StickerActivated -= quickActivate;
            panel.ThumbnailSizeChanged -= window.SetQuickThumbnailSize;
            panel.Activated -= WindowActivated;
            panel.Deactivated -= WindowDeactivated;
            panel.IsVisibleChanged -= PanelVisibilityChanged;
            panel.Closing -= QuickClosing;
            if (!disposed) panel.Close();
            quickPanel = null;
        }
    }
}
