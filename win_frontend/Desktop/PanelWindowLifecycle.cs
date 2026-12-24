using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows.Desktop;

// Owns the layered HWND's visibility, first frame and input lease for both panels.
// A temporary paste park is distinct from a user dismissal: it resumes without activation.
internal sealed class PanelWindowLifecycle
{
    private enum Phase { Hidden, Preparing, Revealing, Open, Dismissing, Parking, Parked }
    private const int Style = -16, Caption = 0x00C00000; // GWL_STYLE, WS_CAPTION
    private const int ExtendedStyle = -20;
    private const int Layered = 0x00080000;
    private const int Transparent = 0x00000020;
    private const int NoActivate = 0x08000000;
    private const int DisableTransitions = 3; // DWMWA_TRANSITIONS_FORCEDISABLED
    private readonly Window window;
    private readonly FrameworkElement surface;
    private readonly Func<Task> contentReady;
    private readonly Action<string>? trace;
    private readonly DispatcherTimer watchdog;
    private Phase phase;
    private int revision;
    private nint blockedHandle;
    private int addedStyles;
    private bool? originalHitTest;
    private Action? cancelFrame;
    internal bool IsDismissing => phase == Phase.Dismissing;

    internal PanelWindowLifecycle(Window window, FrameworkElement surface, Func<Task> contentReady)
    {
        this.window = window;
        this.surface = surface;
        this.contentReady = contentReady;
        // Showing the native surface and requesting foreground are separate steps for both panels.
        window.ShowActivated = false;
        SetOpacity(0);
        trace = PanelWakeTrace.Current?.Watch(window, surface, contentReady, () => $"{phase}/{revision}");
        watchdog = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher);
        watchdog.Tick += (_, _) => FinishExit(revision);
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            // DWM needs WS_CAPTION to animate maximize/restore. WindowChrome still draws the title bar.
            if (window is MainWindow)
                SetWindowLongW(handle, Style, GetWindowLongW(handle, Style) | Caption);
            // WPF owns the fade; don't let the desktop animate the same HWND on show or hide.
            SetDesktopTransitions(handle, false);
        };
        window.Closed += (_, _) =>
        {
            ChangePhase(Phase.Hidden);
            SetOpacity(0);
            ReleaseInput();
        };
        FluentMotion.Observe(surface, OnMotionChanged);
    }

    // Before native cursor placement/activation, restore any styles we leased on exit.
    internal bool PrepareForWake() => ReleaseInput();

    internal async Task Show(Action? place = null, Action? requestActivation = null, Task<bool>? activation = null)
    {
        trace?.Invoke("ShowRequested");
        bool restoring = window.WindowState == WindowState.Minimized;
        if (!restoring && phase is (Phase.Open or Phase.Preparing or Phase.Revealing))
        {
            place?.Invoke();
            requestActivation?.Invoke();
            return;
        }
        if (!PrepareForWake()) return;
        int current = ChangePhase(Phase.Preparing);
        bool newFrame = !window.IsVisible || restoring || surface.Opacity == 0;
        // Cancel the previous clock now, not after a foreground or wallpaper wait.
        SetOpacity(newFrame ? 0 : surface.Opacity);
        if (restoring) window.WindowState = WindowState.Normal;
        place?.Invoke();
        if (!window.IsVisible) ShowWithoutActivation();
        if (current != revision) return;
        requestActivation?.Invoke();
        if (activation is not null && !await activation)
        {
            trace?.Invoke("ActivationRejected");
            if (current == revision) Hide(Phase.Hidden);
            return;
        }
        if (activation is not null) trace?.Invoke("ActivationConfirmed");
        while (current == revision && window.IsVisible)
        {
            var readyFrame = contentReady();
            if (!readyFrame.IsCompleted)
            {
                await readyFrame;
                newFrame = true;
                continue;
            }
            if (newFrame && surface.Opacity == 0)
            {
                await WaitForFrame();
                newFrame = false;
                if (current != revision || !window.IsVisible) return;
                if (readyFrame != contentReady()) { newFrame = true; continue; }
            }
            phase = Phase.Revealing;
            trace?.Invoke("FadeInStarted");
            FluentMotion.Fade(surface, 1, FluentMotion.SurfaceDuration(surface), FluentMotion.Enabled(surface), () =>
            {
                phase = Phase.Open;
                if (window is MainWindow) UpdateDesktopTransitions();
                trace?.Invoke("FadeInCompleted");
            });
            return;
        }
    }

    private void ShowWithoutActivation()
    {
        if (window.WindowState != WindowState.Maximized)
        {
            window.Show();
            return;
        }

        // WPF requires ShowActivated for maximized windows. Suppress native
        // activation only during Show, so paste can resume without stealing focus.
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
        window.ShowActivated = true;
        source.AddHook(NoFocus);
        try { window.Show(); }
        finally
        {
            source.RemoveHook(NoFocus);
            window.ShowActivated = false;
        }

        static nint NoFocus(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
        {
            if (msg != 0x0046) return 0; // WM_WINDOWPOSCHANGING
            int offset = 2 * IntPtr.Size + 4 * sizeof(int); // WINDOWPOS.flags
            Marshal.WriteInt32(lParam, offset, Marshal.ReadInt32(lParam, offset) | 0x10); // SWP_NOACTIVATE
            return 0;
        }
    }

    private Task WaitForFrame()
    {
        var frame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan? firstFrame = null;
        cancelFrame = () =>
        {
            CompositionTarget.Rendering -= Rendering;
            frame.TrySetResult(false);
        };
        CompositionTarget.Rendering += Rendering;
        return frame.Task;

        void Rendering(object? sender, EventArgs e)
        {
            var renderingTime = ((RenderingEventArgs)e).RenderingTime;
            if (firstFrame is null)
            {
                trace?.Invoke("FirstWpfFrame");
                firstFrame = renderingTime;
                return;
            }
            // Rendering is a pre-draw notification. The first callback is
            // not evidence that the transparent surface has reached the
            // layered HWND. Keep it alive across a distinct render cycle;
            // layout can raise Rendering twice with the same timestamp.
            if (renderingTime <= firstFrame.Value) return;
            trace?.Invoke("NextWpfFrame");
            CompositionTarget.Rendering -= Rendering;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (frame.Task.IsCompleted) return;
                trace?.Invoke("FrameBoundaryPassed");
                cancelFrame = null;
                frame.TrySetResult(true);
            }));
        }
    }

    internal void Dismiss() => BeginExit(Phase.Dismissing);
    internal void ParkForPaste() => BeginExit(Phase.Parking);
    internal void ResumeAfterPaste()
    {
        if (phase is Phase.Parking or Phase.Parked) _ = Show();
    }

    // A quick panel that failed to activate must not stay around on top of another app.
    internal void HideImmediately() => Hide(Phase.Hidden);

    private void BeginExit(Phase next)
    {
        if (phase == next || !window.IsVisible) return;
        int current = ChangePhase(next);
        int duration = FluentMotion.SurfaceDuration(surface);
        if (surface.Opacity == 0 || window.WindowState == WindowState.Minimized)
        {
            CompleteExit(current);
            return;
        }
        bool blockInput = TryBlockInput();
        if (duration == 0 || !FluentMotion.VisibleMotion(surface) || !blockInput)
        {
            FinishExit(current);
            return;
        }
        // A temporary focus yield isn't a normal dismissal: keep it inside
        // AutoPaste's existing handoff budget even with a long visual setting.
        if (next == Phase.Parking) duration = Math.Min(duration, LibrarySnapshot.DefaultSurfaceDuration);
        watchdog.Interval = TimeSpan.FromMilliseconds(duration + 125);
        watchdog.Start();
        trace?.Invoke("FadeOutStarted");
        FluentMotion.Fade(surface, 0, duration, true, () => FinishExit(current));
    }

    private async void FinishExit(int current)
    {
        if (current != revision || phase is not (Phase.Dismissing or Phase.Parking)) return;
        watchdog.Stop();
        SetOpacity(0);
        // A snap still needs to submit the transparent frame before hiding the HWND.
        // Otherwise its last submitted surface is opaque when the next wake starts.
        trace?.Invoke("TransparentExitFrameRequested");
        await WaitForFrame();
        CompleteExit(current);
    }

    private void SetOpacity(double opacity) => FluentMotion.Fade(surface, opacity, 0, false);

    private void OnMotionChanged()
    {
        if (phase == Phase.Open && window is MainWindow) UpdateDesktopTransitions();
        if (FluentMotion.Enabled(surface)) return;
        if (phase is (Phase.Dismissing or Phase.Parking) && cancelFrame is null) FinishExit(revision);
        else if (phase == Phase.Revealing && contentReady().IsCompleted)
        {
            ChangePhase(Phase.Open);
            SetOpacity(1);
        }
    }

    private void CompleteExit(int current)
    {
        if (current != revision || phase is not (Phase.Dismissing or Phase.Parking)) return;
        Hide(phase == Phase.Parking ? Phase.Parked : Phase.Hidden);
    }

    private void Hide(Phase next)
    {
        var current = ChangePhase(next);
        SetOpacity(0);
        if (window.IsVisible) window.Hide();
        if (current != revision) return; // A visibility callback can issue a new wake.
        ReleaseInput();
    }

    private int ChangePhase(Phase next)
    {
        if (phase == Phase.Open && window is MainWindow && window.IsVisible)
            SetDesktopTransitions(new WindowInteropHelper(window).Handle, false);
        cancelFrame?.Invoke();
        cancelFrame = null;
        watchdog.Stop();
        phase = next;
        revision++;
        trace?.Invoke("PhaseChanged");
        return revision;
    }

    private bool TryBlockInput()
    {
        if (originalHitTest.HasValue) return true;
        if (!ReleaseInput()) return false;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        int style = GetWindowLongW(handle, ExtendedStyle);
        // WS_EX_TRANSPARENT is mouse click-through for a layered window.
        // Both panels use AllowsTransparency=True.
        if ((style & Layered) == 0) return false;
        int missing = (Transparent | NoActivate) & ~style;
        if (missing != 0)
        {
            if (SetWindowLongW(handle, ExtendedStyle, style | missing) == 0) return false;
            blockedHandle = handle;
            addedStyles = missing;
            if ((GetWindowLongW(handle, ExtendedStyle) & missing) != missing) return false;
        }
        originalHitTest = surface.IsHitTestVisible;
        surface.IsHitTestVisible = false;
        return true;
    }

    private bool ReleaseInput()
    {
        if (blockedHandle != 0 && IsWindow(blockedHandle))
        {
            int style = GetWindowLongW(blockedHandle, ExtendedStyle);
            if (style == 0 || ((style & addedStyles) != 0 &&
                (SetWindowLongW(blockedHandle, ExtendedStyle, style & ~addedStyles) == 0 ||
                    (GetWindowLongW(blockedHandle, ExtendedStyle) & addedStyles) != 0)))
            {
                Trace.TraceWarning("Could not restore panel input styles; will retry before showing.");
                return false;
            }
        }
        blockedHandle = 0;
        addedStyles = 0;
        if (originalHitTest is { } hitTest)
        {
            surface.IsHitTestVisible = hitTest;
            originalHitTest = null;
        }
        return true;
    }

    private void UpdateDesktopTransitions() =>
        SetDesktopTransitions(new WindowInteropHelper(window).Handle, FluentMotion.Enabled(surface));

    private static void SetDesktopTransitions(nint handle, bool enabled)
    {
        int disabled = enabled ? 0 : 1;
        DwmSetWindowAttribute(handle, DisableTransitions, ref disabled, sizeof(int));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint window, int index, int value);
    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint window);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
