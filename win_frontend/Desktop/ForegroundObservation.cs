using System;
using System.Runtime.InteropServices;

namespace SuzuEmojy.Windows.Desktop;

// Observe window switches and focus changes on the session's dispatcher thread.
// This lets a mouse-only wake use the last input even before another timer tick.
internal sealed class ForegroundObservation : IDisposable
{
    private const uint ForegroundEvent = 0x0003, FocusEvent = 0x8005;
    private const uint SkipOwnProcess = 0x0002; // Out-of-context notification, delivered on the registering thread.
    private readonly WinEvent callback;
    private readonly nint foregroundHook, focusHook;
    private readonly Action<nint> observe;

    internal ForegroundObservation(Action<nint> observe)
    {
        this.observe = observe;
        callback = OnEvent;
        foregroundHook = SetWinEventHook(ForegroundEvent, ForegroundEvent, 0, callback, 0, 0, SkipOwnProcess);
        focusHook = SetWinEventHook(FocusEvent, FocusEvent, 0, callback, 0, 0, SkipOwnProcess);
        Sample();
    }

    internal void Sample() => Record(GetForegroundWindow());

    private void OnEvent(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (eventType == FocusEvent)
        {
            window = GetAncestor(window, 2); // GA_ROOT
            if (window != GetForegroundWindow()) return;
        }
        Record(window);
    }

    private void Record(nint window)
    {
        // The taskbar can take foreground during a tray or taskbar click, but
        // it isn't the external app the user is sending back to.
        if (window != 0 && !WindowsInput.IsTaskbarWindow(window)) observe(window);
    }

    public void Dispose()
    {
        if (foregroundHook != 0) UnhookWinEvent(foregroundHook);
        if (focusHook != 0) UnhookWinEvent(focusHook);
    }

    private delegate void WinEvent(nint hook, uint eventType, nint window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEvent proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
}
