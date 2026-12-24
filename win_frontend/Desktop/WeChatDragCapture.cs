using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace SuzuEmojy.Windows.Desktop;

// Track only the process where the mouse-down began. No cursor images, cache
// enumeration or process-memory reads are performed by the drag tracker.
internal sealed class WeChatDragCapture : IDisposable
{
    private readonly DispatcherTimer timer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private bool held, fromWeChat;
    private readonly Stopwatch release = Stopwatch.StartNew();
    internal Action<int>? DragStarted { get; set; }
    internal WeChatDragCapture()
    {
        timer.Tick += (_, _) => Sample();
    }

    internal void SetActive(bool active)
    {
        timer.IsEnabled = active;
        if (!active) held = fromWeChat = false;
    }

    internal bool IsWeChat
    {
        get { Sample(); return fromWeChat; }
    }

    private void Sample()
    {
        bool down = (GetAsyncKeyState(1) & 0x8000) != 0;
        if (down && !held)
        {
            fromWeChat = false;
            GetWindowThreadProcessId(GetForegroundWindow(), out uint id);
            try
            {
                using var source = Process.GetProcessById((int)id);
                fromWeChat = source.ProcessName.Equals("Weixin", StringComparison.OrdinalIgnoreCase);
                if (fromWeChat) DragStarted?.Invoke(source.Id);
            }
            catch (ArgumentException) { } // Source exited between Win32 and Process lookup.
        }
        // Keep the source identity through OLE's mouse-up -> Drop transition.
        if (!down && held) release.Restart();
        if (!down && !held && release.ElapsedMilliseconds > 250) { fromWeChat = false; }
        held = down;
    }

    public void Dispose() { timer.Stop(); }
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
}
