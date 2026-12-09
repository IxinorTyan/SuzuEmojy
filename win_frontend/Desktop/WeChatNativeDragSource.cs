using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.RegularExpressions;
using SuzuEmojy.Windows.WeChat;

namespace SuzuEmojy.Windows.Desktop;

// The source object is read while OLE still owns the current drag. Only the
// resolved path and account survive the callback; no private message is stored.
internal sealed class WeChatNativeDragSource : IDisposable
{
    private readonly CancellationTokenSource closing = new();
    private QtSourceProbe? probe;
    private Task? attaching;
    private int processId;
    internal string? Error { get; private set; }
    internal Action<string>? Diagnostics { get; set; }

    internal void Warm()
    {
        var processes = Process.GetProcessesByName("Weixin");
        try
        {
            var main = processes.OrderByDescending(p => p.WorkingSet64).FirstOrDefault();
            if (main is not null) Prepare(main.Id);
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal void Prepare(int id)
    {
        if (closing.IsCancellationRequested || (processId == id && (probe is not null || attaching is not null))) return;
        processId = id;
        probe?.Dispose(); probe = null;
        attaching = Attach(id);
    }

    private async Task Attach(int id)
    {
        Error = "正在定位微信拖拽对象，请稍后重新拖入。";
        QtSourceProbe? loaded = null;
        try
        {
            loaded = await Task.Run(() =>
            {
                var source = new QtSourceProbe(id, closing.Token);
                try { source.LocateObjects(_ => { }, closing.Token); return source; }
                catch { source.Dispose(); throw; }
            }, closing.Token);
            if (closing.IsCancellationRequested || processId != id) return;
            if (loaded.Objects.Count(o => o.Type == "QDragManager") != 1)
                throw new InvalidOperationException("尚未找到唯一的微信拖拽对象，请在微信内拖动一次表情后重新拖入。");
            probe = loaded; loaded = null;
            Error = null;
            Diagnostics?.Invoke("已绑定微信原生拖拽对象，未建立图片索引。");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or Win32Exception or UnauthorizedAccessException)
        {
            if (processId == id) Error = error.Message;
            Diagnostics?.Invoke("微信拖拽对象定位失败：" + error.Message);
        }
        finally
        {
            loaded?.Dispose();
            if (processId == id) attaching = null;
        }
    }

    internal WeChatDropFile[] Capture()
    {
        try
        {
            if (probe is null) throw new InvalidOperationException(Error ?? "未绑定微信拖拽对象。");
            var snapshot = probe.Capture() ?? throw new InvalidOperationException("未取得本次微信拖拽消息，请重新拖入。");
            var files = Resolve(snapshot, AccountDiscovery.Find());
            Diagnostics?.Invoke($"本次微信拖拽：定点定位 {files.Length} 个原文件，读取 {snapshot.ReadBytes} 字节消息数据。");
            return files;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or Win32Exception)
        { return [new("微信表情", Error: error.Message)]; }
    }

    internal static WeChatDropFile[] Resolve(QtSourceProbe.DragSnapshot snapshot, Account[] accounts)
    {
        var owners = accounts.Where(account => account.Name.Equals(snapshot.SourceAccount, StringComparison.OrdinalIgnoreCase) ||
            Regex.Replace(account.Name, "_[0-9a-fA-F]{4}$", "").Equals(snapshot.SourceAccount, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (owners.Length != 1) throw new InvalidOperationException("无法唯一确定本次拖拽的微信账号。");
        var ids = snapshot.Entries.Where(entry => entry.Format == "WeChat message record/resource-id")
            .Select(entry => entry.Text).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length != 1) throw new InvalidOperationException("本次消息没有唯一的表情原图标识，无法导入。");
        var resources = InternalResourceResolver.Resolve(ids, [owners[0].Path]);
        if (resources.Length != 1) throw new FileNotFoundException("本次表情尚未缓存在当前微信账号中。");
        var resource = resources[0];
        return [new(resource.Id, Source: resource.Path, ResourceId: resource.Id, Account: owners[0].Path)];
    }

    public void Dispose()
    {
        closing.Cancel();
        probe?.Dispose(); probe = null;
    }
}
