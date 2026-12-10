using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using SuzuEmojy.Windows.WeChat;

namespace SuzuEmojy.Windows.Desktop;

// The source object is read while OLE still owns the current drag. Only the
// resolved path and account survive the callback; no private message is stored.
internal sealed class WeChatNativeDragSource : IDisposable
{
    private readonly CancellationTokenSource closing = new();
    private readonly DispatcherTimer discovery = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private readonly WeChatPreparationQueue preparation = new();
    private readonly Func<(int Id, long Started, long Memory)[]> listProcesses;
    private readonly Func<int, CancellationToken, IWeChatSourceProbe> openProbe;
    private readonly Func<int, CancellationToken, Account[]> readAccounts;
    private bool discovering;
    private sealed class Binding
    {
        internal IWeChatSourceProbe? Probe;
        internal bool Preparing;
        internal Account[] Accounts = [];
        internal string? Error = "正在定位微信拖拽对象，请稍后重新拖入。";
        internal long Started;
        internal bool Removed;
    }
    private readonly Dictionary<int, Binding> bindings = new();
    private int processId;
    internal string? Error => bindings.TryGetValue(processId, out var binding) ? binding.Error : null;
    internal Action<string>? Diagnostics { get; set; }
    internal bool IsPrepared(int id) => bindings.TryGetValue(id, out var binding) && binding.Probe is not null;

    internal WeChatNativeDragSource(Func<(int Id, long Started, long Memory)[]>? listProcesses = null,
        Func<int, CancellationToken, IWeChatSourceProbe>? openProbe = null,
        Func<int, CancellationToken, Account[]>? readAccounts = null)
    {
        this.listProcesses = listProcesses ?? ListProcesses;
        this.openProbe = openProbe ?? ((id, token) => new QtSourceProbe(id, token));
        this.readAccounts = readAccounts ?? ((id, token) => WeChatProcessAccounts.Find(id, token, message => Diagnostics?.Invoke(message)));
        discovery.Tick += (_, _) => _ = Discover();
    }

    internal void Warm()
    {
        discovery.Start();
        _ = Discover();
    }

    private static (int Id, long Started, long Memory)[] ListProcesses()
    {
        var found = new List<(int Id, long Started, long Memory)>();
        foreach (var process in Process.GetProcessesByName("Weixin"))
            using (process)
                try { found.Add((process.Id, process.StartTime.ToUniversalTime().Ticks, process.WorkingSet64)); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
        return found.OrderByDescending(process => process.Memory).ToArray();
    }

    internal async Task Discover()
    {
        if (discovering || closing.IsCancellationRequested) return;
        discovering = true;
        try
        {
            var processes = await Task.Run(listProcesses, closing.Token);
            if (closing.IsCancellationRequested) return;
            foreach (var previous in bindings.ToArray())
                if (!processes.Any(process => process.Id == previous.Key &&
                    (previous.Value.Started == 0 || process.Started == previous.Value.Started))) Remove(previous.Key);
            foreach (var process in processes)
            {
                if (bindings.TryGetValue(process.Id, out var existing)) { existing.Started = process.Started; continue; }
                var binding = new Binding { Started = process.Started };
                bindings.Add(process.Id, binding);
                QueueAttach(process.Id, binding);
            }
        }
        catch (OperationCanceledException) { }
        finally { discovering = false; }
    }

    private void Remove(int id)
    {
        var binding = bindings[id];
        binding.Removed = true;
        binding.Probe?.Dispose();
        binding.Probe = null;
        bindings.Remove(id);
        preparation.Remove(id);
    }

    private void QueueAttach(int id, Binding binding)
    {
        binding.Preparing = true;
        _ = preparation.Enqueue(id, () => Attach(id, binding));
    }

    internal void Prepare(int id)
    {
        if (closing.IsCancellationRequested) return;
        foreach (var expired in bindings.Where(pair => pair.Value.Probe is { IsRunning: false }).ToArray())
            Remove(expired.Key);
        processId = id;
        preparation.Prefer(id);
        if (!bindings.TryGetValue(id, out var binding)) bindings.Add(id, binding = new());
        if (binding.Probe is null && !binding.Preparing) QueueAttach(id, binding);
    }

    private Account[] ReadAccounts(int id)
    {
        try { return readAccounts(id, closing.Token); }
        catch (Win32Exception error)
        {
            Diagnostics?.Invoke($"微信进程 {id} 的账号文件路径不可用：{error.Message}");
            return [];
        }
    }

    private async Task Attach(int id, Binding binding)
    {
        binding.Error = "正在定位微信拖拽对象，请稍后重新拖入。";
        var elapsed = Stopwatch.StartNew();
        IWeChatSourceProbe? loaded = null;
        try
        {
            loaded = await Task.Run(() =>
            {
                var source = openProbe(id, closing.Token);
                try
                {
                    source.Locate(closing.Token);
                    binding.Accounts = ReadAccounts(id);
                    return source;
                }
                catch { source.Dispose(); throw; }
            }, closing.Token);
            if (closing.IsCancellationRequested || binding.Removed) return;
            if (loaded.ManagerCount != 1)
                throw new InvalidOperationException("尚未找到唯一的微信拖拽对象，请在微信内拖动一次表情后重新拖入。");
            binding.Probe = loaded; loaded = null;
            binding.Error = null;
            Diagnostics?.Invoke($"已绑定微信进程 {id} 的原生拖拽对象，准备耗时 {elapsed.ElapsedMilliseconds} ms，读取 {binding.Probe.BytesRead / 1048576.0:F1} MiB，找到 {binding.Accounts.Length} 个进程账号目录，未建立图片索引。");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or Win32Exception or UnauthorizedAccessException)
        {
            binding.Error = error.Message;
            Diagnostics?.Invoke("微信拖拽对象定位失败：" + error.Message);
        }
        finally
        {
            loaded?.Dispose();
            binding.Preparing = false;
        }
    }

    internal string? CaptureIdentity()
    {
        try
        {
            if (!bindings.TryGetValue(processId, out var binding) || binding.Probe is null) return null;
            var snapshot = binding.Probe.Capture();
            var ids = snapshot?.Entries.Where(entry => entry.Format == "WeChat message record/resource-id")
                .Select(entry => entry.Text).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string? id = ids is { Length: 1 } ? ids[0] : null;
            Diagnostics?.Invoke($"微信标准图片拖拽：原始资源标识 {id ?? "未提供"}；不定位账号或读取缓存。");
            return id;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or Win32Exception)
        {
            Diagnostics?.Invoke("微信标准图片未附加原始身份，继续普通导入：" + error.Message);
            return null;
        }
    }

    internal WeChatDropFile[] Capture()
    {
        try
        {
            if (!bindings.TryGetValue(processId, out var binding) || binding.Probe is null)
                throw new InvalidOperationException(Error ?? "未绑定微信拖拽对象。");
            var snapshot = binding.Probe.Capture() ?? throw new InvalidOperationException("未取得本次微信拖拽消息，请重新拖入。");
            // Only lightweight handle paths are refreshed on drop. No module
            // parsing or object scan is restarted for an already warm process.
            var pathsElapsed = Stopwatch.StartNew();
            binding.Accounts = ReadAccounts(processId);
            Diagnostics?.Invoke($"本次账号路径刷新耗时 {pathsElapsed.ElapsedMilliseconds} ms。");
            var discovered = binding.Accounts.Length == 0 ? AccountDiscovery.Find() : [];
            Diagnostics?.Invoke($"当前拖拽：进程 {snapshot.ProcessId}，消息上下文 {snapshot.SourceAccount}，进程目录 {binding.Accounts.Length}，全局目录 {discovered.Length}，资源标识数 {snapshot.Entries.Count(entry => entry.Format == "WeChat message record/resource-id")}。");
            foreach (var account in discovered) Diagnostics?.Invoke("全局账号目录：" + account.Path);
            var files = Resolve(snapshot, discovered, binding.Accounts);
            Diagnostics?.Invoke($"本次微信拖拽：定点定位 {files.Length} 个原文件，读取 {snapshot.ReadBytes} 字节消息数据。");
            return files;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or Win32Exception)
        {
            Diagnostics?.Invoke("拖拽失败：" + error.Message);
            return [new("微信表情", Error: error.Message)];
        }
    }

    internal static WeChatDropFile[] Resolve(QtSourceProbe.DragSnapshot snapshot, Account[] accounts, Account[]? processAccounts = null)
    {
        // The native wrapper string can be a conversation (filehelper, a peer,
        // or a group), not the logged-in account. Process file paths establish
        // ownership; never discard them just because that string differs.
        var owners = Unique(processAccounts ?? []);
        if (owners.Length == 0)
        {
            if (string.IsNullOrEmpty(snapshot.SourceAccount))
                throw new InvalidOperationException("未取得本次拖拽的微信进程账号目录或可匹配的账号标识，请重新拖入。");
            owners = Match(accounts);
        }
        if (owners.Length == 0)
            throw new InvalidOperationException("未找到本次拖拽的微信账号目录，请检查微信存储位置或多开工具的数据目录。");
        var ids = snapshot.Entries.Where(entry => entry.Format == "WeChat message record/resource-id")
            .Select(entry => entry.Text).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length != 1) throw new InvalidOperationException("本次消息没有唯一的表情原图标识，无法导入。");
        // Resolve separately: the resource resolver deduplicates by ID, so using
        // all accounts in one call would silently choose the first account.
        var found = owners.SelectMany(owner => InternalResourceResolver.Resolve(ids, [owner.Path])
            .Select(resource => (Owner: owner, Resource: resource))).ToArray();
        if (found.Length == 0) throw new FileNotFoundException("本次表情尚未缓存在当前微信账号中。");
        if (found.Length > 1)
            throw new InvalidOperationException("本次拖拽的微信账号对应多个缓存目录，且均包含该表情，无法确定来源目录。");
        var (owner, resource) = found[0];
        var urls = snapshot.Entries.Where(entry => entry.Format == "WeChat message record/original-url")
            .Select(entry => entry.Text).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return [new(resource.Id, Source: resource.Path, ResourceId: resource.Id, Account: owner.Path,
            OriginalUrl: urls.Length == 1 ? urls[0] : null)];

        Account[] Match(Account[] candidates)
        {
            var unique = Unique(candidates);
            var exact = unique.Where(account => account.Name.Equals(snapshot.SourceAccount, StringComparison.OrdinalIgnoreCase)).ToArray();
            return exact.Length > 0 ? exact : unique.Where(account => WeChatAccountIdentity.FromDirectory(account.Name)
                .Equals(snapshot.SourceAccount, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        static Account[] Unique(Account[] candidates) => candidates.Select(account => new Account(Path.GetFullPath(account.Path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
            .GroupBy(account => account.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
    }

    public void Dispose()
    {
        closing.Cancel();
        discovery.Stop();
        preparation.Clear();
        foreach (var binding in bindings.Values) binding.Removed = true;
        foreach (var binding in bindings.Values) { binding.Probe?.Dispose(); binding.Probe = null; }
        bindings.Clear();
    }
}
