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
    private const int ExtendedStyle = -20;
    private const int Layered = 0x00080000;
    private const int Transparent = 0x00000020;
    private const int NoActivate = 0x08000000;
    private const int DisableTransitions = 3; // DWMWA_TRANSITIONS_FORCEDISABLED
    private readonly Window window;
    private readonly FrameworkElement surface;
    private readonly Func<Task> contentReady;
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
        SetOpacity(0);
        watchdog = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher);
        watchdog.Tick += (_, _) => CompleteExit(revision);
        window.SourceInitialized += (_, _) =>
        {
            // WPF owns the fade; don't let the desktop animate the same HWND on show or hide.
            DisableDesktopTransitions(new WindowInteropHelper(window).Handle);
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

    internal async Task Show(bool? activate = null, Action? place = null, Task<bool>? activation = null)
    {
        bool restoring = window.WindowState == WindowState.Minimized;
        if (!restoring && phase is (Phase.Open or Phase.Preparing or Phase.Revealing))
        {
            place?.Invoke();
            return;
        }
        if (!PrepareForWake()) return;
        int current = ChangePhase(Phase.Preparing);
        bool newFrame = !window.IsVisible || restoring;
        if (newFrame)
        {
            // Set the initial opacity before native restore as well as before Show.
            SetOpacity(0);
            if (restoring) window.WindowState = WindowState.Normal;
        }
        place?.Invoke();
        if (!window.IsVisible)
        {
            if (activate is { } requested)
            {
                var showActivated = window.ShowActivated;
                window.ShowActivated = requested;
                try { window.Show(); }
                finally { window.ShowActivated = showActivated; }
            }
            else window.Show();
        }
        if (activation is not null && !await activation)
        {
            if (current == revision) Hide(Phase.Hidden);
            return;
        }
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
            FluentMotion.Fade(surface, 1, FluentMotion.SurfaceDuration(surface), FluentMotion.Enabled(surface), () => phase = Phase.Open);
            return;
        }
    }

    private Task WaitForFrame()
    {
        var frame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancelFrame = () =>
        {
            CompositionTarget.Rendering -= Rendering;
            frame.TrySetResult(false);
        };
        CompositionTarget.Rendering += Rendering;
        return frame.Task;

        void Rendering(object? sender, EventArgs e)
        {
            CompositionTarget.Rendering -= Rendering;
            cancelFrame = null;
            // Rendering is raised before the draw; resume below render priority
            // after WPF has submitted the frame with the final wallpaper/layout.
            window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => frame.TrySetResult(true)));
        }
    }

    internal void Dismiss() => BeginExit(Phase.Dismissing);
    internal void ParkForPaste() => BeginExit(Phase.Parking);
    internal void ResumeAfterPaste()
    {
        if (phase is Phase.Parking or Phase.Parked) _ = Show(activate: false);
    }

    // A quick panel that failed to activate must not stay around on top of another app.
    internal void HideImmediately() => Hide(Phase.Hidden);

    private void BeginExit(Phase next)
    {
        if (phase == next || !window.IsVisible) return;
        int current = ChangePhase(next);
        int duration = FluentMotion.SurfaceDuration(surface);
        if (duration == 0 || !FluentMotion.VisibleMotion(surface) || surface.Opacity == 0 || !TryBlockInput())
        {
            CompleteExit(current);
            return;
        }
        // A temporary focus yield isn't a normal dismissal: keep it inside
        // AutoPaste's existing handoff budget even with a long visual setting.
        if (next == Phase.Parking) duration = Math.Min(duration, LibrarySnapshot.DefaultSurfaceDuration);
        watchdog.Interval = TimeSpan.FromMilliseconds(duration + 125);
        watchdog.Start();
        FluentMotion.Fade(surface, 0, duration, true, () =>
        {
            // Submit the transparent end frame before hiding the reusable HWND.
            window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => CompleteExit(current)));
        });
    }

    private void SetOpacity(double opacity) => FluentMotion.Fade(surface, opacity, 0, false);

    private void OnMotionChanged()
    {
        if (FluentMotion.Enabled(surface)) return;
        if (phase is Phase.Dismissing or Phase.Parking) CompleteExit(revision);
        else if (phase == Phase.Revealing && contentReady().IsCompleted)
        {
            ChangePhase(Phase.Open);
            SetOpacity(1);
        }
    }

    private void CompleteExit(int current)
    {
        if (current != revision || phase is not (Phase.Dismissing or Phase.Parking)) return;
        if (originalHitTest.HasValue && surface.Opacity != 0) SetOpacity(0);
        Hide(phase == Phase.Parking ? Phase.Parked : Phase.Hidden);
    }

    private void Hide(Phase next)
    {
        var current = ChangePhase(next);
        if (window.IsVisible) window.Hide();
        if (current != revision) return; // A visibility callback can issue a new wake.
        SetOpacity(0);
        ReleaseInput();
    }

    private int ChangePhase(Phase next)
    {
        cancelFrame?.Invoke();
        cancelFrame = null;
        watchdog.Stop();
        phase = next;
        return ++revision;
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

    private static void DisableDesktopTransitions(nint handle)
    {
        int enabled = 1;
        DwmSetWindowAttribute(handle, DisableTransitions, ref enabled, sizeof(int));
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
