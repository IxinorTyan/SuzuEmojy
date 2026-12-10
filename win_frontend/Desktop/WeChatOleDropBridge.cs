using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Interop;

namespace SuzuEmojy.Windows.Desktop;

[ComImport, Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IWeChatOleDropTarget
{
    [PreserveSig] int DragEnter(nint data, uint keys, long point, ref uint effect);
    [PreserveSig] int DragOver(uint keys, long point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint data, uint keys, long point, ref uint effect);
}

// WPF rejects an IDataObject with zero formats before raising DragEnter/Drop.
// Standard file/bitmap/link data keeps the original WPF target, even when it
// comes from WeChat. Only its private payload needs native message resolution.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class WeChatOleDropBridge : IWeChatOleDropTarget, IDisposable
{
    private readonly Func<bool> available;
    private readonly Func<Point, bool, bool> route;
    private readonly Func<Point, WeChatDropFile[], bool> receive;
    private readonly Func<WeChatDropFile[]> nativeCapture;
    private readonly Func<string?>? nativeIdentity;
    private readonly Action<string?>? standardIdentity;
    private readonly nint window, original;
    private readonly Enter forwardEnter, forwardDrop;
    private readonly Over forwardOver;
    private readonly Leave forwardLeave;
    private bool intercepted, disposed, standardFromWeChat;

    internal WeChatOleDropBridge(Window owner, Func<bool> available, Func<Point, bool, bool> route,
        Func<Point, WeChatDropFile[], bool> receive, Func<WeChatDropFile[]> nativeCapture,
        Func<string?>? nativeIdentity = null, Action<string?>? standardIdentity = null)
    {
        this.available = available; this.route = route; this.receive = receive; this.nativeCapture = nativeCapture;
        this.nativeIdentity = nativeIdentity; this.standardIdentity = standardIdentity;
        window = new WindowInteropHelper(owner).Handle;
        original = GetProp(window, "OleDropTargetInterface");
        if (original == 0) throw new InvalidOperationException("未找到 WPF OLE 拖放目标");
        Marshal.AddRef(original);
        forwardEnter = Method<Enter>(3); forwardOver = Method<Over>(4);
        forwardLeave = Method<Leave>(5); forwardDrop = Method<Enter>(6);
        Marshal.ThrowExceptionForHR(RevokeDragDrop(window));
        int result = RegisterDragDrop(window, this);
        if (result != 0)
        {
            RegisterOriginal(window, original); Marshal.Release(original);
            Marshal.ThrowExceptionForHR(result);
        }
    }

    private T Method<T>(int slot) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(
        Marshal.ReadIntPtr(Marshal.ReadIntPtr(original), slot * IntPtr.Size));

    public int DragEnter(nint data, uint keys, long point, ref uint effect)
    {
        bool fromWeChat = available();
        intercepted = fromWeChat && !HasStandardPayload(data);
        standardFromWeChat = fromWeChat && !intercepted;
        if (!intercepted) return forwardEnter(original, data, keys, point, ref effect);
        effect = Requested(point, effect, false);
        return 0;
    }

    private static bool HasStandardPayload(nint data)
    {
        if (data == 0) return false;
        // Query formats only; do not materialize a bitmap or request delayed file
        // rendering during DragEnter. WPF owns reading the ordinary payload.
        var query = Marshal.GetDelegateForFunctionPointer<QueryData>(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(data), 5 * IntPtr.Size));
        foreach (string name in new[] { DataFormats.FileDrop, DataFormats.Bitmap, DataFormats.Dib,
            "DeviceIndependentBitmapV5", DataFormats.Html, "text/uri-list", "UniformResourceLocatorW", "UniformResourceLocator" })
        {
            var format = new FORMATETC
            {
                cfFormat = unchecked((short)DataFormats.GetDataFormat(name).Id),
                dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1,
                tymed = TYMED.TYMED_HGLOBAL | TYMED.TYMED_GDI | TYMED.TYMED_ISTREAM
            };
            if (query(data, ref format) == 0) return true;
        }
        return false;
    }
    public int DragOver(uint keys, long point, ref uint effect)
    {
        if (!intercepted) return forwardOver(original, keys, point, ref effect);
        effect = Requested(point, effect, false); return 0;
    }
    public int DragLeave()
    {
        standardFromWeChat = false;
        if (!intercepted) return forwardLeave(original);
        intercepted = false; return 0;
    }
    public int Drop(nint data, uint keys, long point, ref uint effect)
    {
        if (!intercepted)
        {
            string? identity = standardFromWeChat ? nativeIdentity?.Invoke() : null;
            standardFromWeChat = false;
            standardIdentity?.Invoke(identity);
            try { return forwardDrop(original, data, keys, point, ref effect); }
            finally { standardIdentity?.Invoke(null); }
        }
        intercepted = false;
        if (Requested(point, effect, false) != 0)
        {
            var payload = nativeCapture();
            effect = receive(new Point(unchecked((int)point), unchecked((int)(point >> 32))), payload) ? 1u : 0u;
        }
        else effect = 0;
        return 0;
    }

    private uint Requested(long packed, uint effect, bool drop) => (effect & 1) != 0 &&
        route(new Point(unchecked((int)packed), unchecked((int)(packed >> 32))), drop) ? 1u : 0u;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (IsWindow(window)) { RevokeDragDrop(window); RegisterOriginal(window, original); }
        Marshal.Release(original);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Enter(nint self, nint data, uint keys, long point, ref uint effect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Over(nint self, uint keys, long point, ref uint effect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Leave(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryData(nint self, ref FORMATETC format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint window, string name);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("ole32.dll")] private static extern int RevokeDragDrop(nint window);
    [DllImport("ole32.dll")] private static extern int RegisterDragDrop(nint window, IWeChatOleDropTarget target);
    [DllImport("ole32.dll", EntryPoint = "RegisterDragDrop")] private static extern int RegisterOriginal(nint window, nint target);
}
