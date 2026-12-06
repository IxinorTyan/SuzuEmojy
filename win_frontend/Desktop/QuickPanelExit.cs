using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using SuzuEmojy.Windows.Controls;

namespace SuzuEmojy.Windows.Desktop;

// The source has already handed off focus. Keep only its visual surface alive
// for the existing Fluent exit duration; do not delay or own the paste request.
internal sealed class QuickPanelExit
{
    internal const int ExitMilliseconds = 115;
    private const int ExtendedStyle = -20;
    private const int Layered = 0x00080000;
    private const int Transparent = 0x00000020;
    private const int NoActivate = 0x08000000;
    private const int DisableTransitions = 3; // DWMWA_TRANSITIONS_FORCEDISABLED
    private readonly Window window;
    private readonly FrameworkElement surface;
    private readonly DispatcherTimer watchdog;
    private int revision;
    private nint blockedHandle;
    private int addedStyles;
    private bool oldHitTest = true;
    internal bool IsDismissing { get; private set; }

    internal QuickPanelExit(Window window, FrameworkElement surface)
    {
        this.window = window;
        this.surface = surface;
        // A stalled compositor must not leave a transparent topmost window.
        watchdog = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(250) };
        watchdog.Tick += (_, _) => Finish(revision);
        window.SourceInitialized += (_, _) =>
        {
            // WPF owns the fade; don't let the desktop animate the same HWND on show or hide.
            int enabled = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, DisableTransitions, ref enabled, sizeof(int));
        };
        window.IsVisibleChanged += (_, _) => { if (!window.IsVisible) Reset(); };
        window.Closed += (_, _) => { Reset(); blockedHandle = 0; addedStyles = 0; };
        FluentMotion.Observe(surface, () => { if (IsDismissing && !FluentMotion.Enabled(surface)) Finish(revision); });
    }

    internal void Begin(bool animate)
    {
        if (IsDismissing || !window.IsVisible) return;
        if (!animate || !TryBlockInput())
        {
            window.Hide();
            return;
        }
        IsDismissing = true;
        oldHitTest = surface.IsHitTestVisible;
        surface.IsHitTestVisible = false;
        int current = ++revision;
        watchdog.Start();
        FluentMotion.Fade(surface, 0, ExitMilliseconds, true, () => Finish(current));
    }

    internal bool PrepareForWake()
    {
        if (!RestoreInput()) return false;
        if (IsDismissing) FluentMotion.Fade(surface, surface.Opacity, 0, false);
        StopDismissal();
        return true;
    }

    private void Finish(int current)
    {
        if (!IsDismissing || current != revision) return;
        if (window.IsVisible) window.Hide();
        else Reset();
    }

    private void Reset()
    {
        if (IsDismissing) FluentMotion.Fade(surface, 0, 0, false);
        StopDismissal();
        RestoreInput();
    }

    private void StopDismissal()
    {
        revision++;
        watchdog.Stop();
        if (!IsDismissing) return;
        IsDismissing = false;
        surface.IsHitTestVisible = oldHitTest;
    }

    private bool TryBlockInput()
    {
        if (!RestoreInput()) return false;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return false;
        int style = GetWindowLongW(handle, ExtendedStyle);
        // WS_EX_TRANSPARENT is mouse click-through for a layered window.
        // QuickPanel uses AllowsTransparency=True. Fail closed if that changes.
        if ((style & Layered) == 0) return false;
        int missing = (Transparent | NoActivate) & ~style;
        if (missing == 0) return true;
        if (SetWindowLongW(handle, ExtendedStyle, style | missing) == 0) return false;
        blockedHandle = handle;
        addedStyles = missing;
        if ((GetWindowLongW(handle, ExtendedStyle) & missing) == missing) return true;
        RestoreInput();
        return false;
    }

    private bool RestoreInput()
    {
        if (blockedHandle == 0) return true;
        if (IsWindow(blockedHandle))
        {
            int style = GetWindowLongW(blockedHandle, ExtendedStyle);
            if (style == 0 || ((style & addedStyles) != 0 &&
                (SetWindowLongW(blockedHandle, ExtendedStyle, style & ~addedStyles) == 0 ||
                    (GetWindowLongW(blockedHandle, ExtendedStyle) & addedStyles) != 0)))
            {
                Trace.TraceWarning("Could not restore quick panel input styles; will retry before showing.");
                return false;
            }
        }
        blockedHandle = 0;
        addedStyles = 0;
        return true;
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
