using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using SuzuEmojy.Windows.Desktop;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatWarmupTests
{
    internal static void BenchmarkLayout(string module, string output)
    {
        var watch = Stopwatch.StartNew();
        var first = QtSourceProbe.CachedLayout(module);
        long cold = watch.ElapsedMilliseconds;
        watch.Restart();
        for (int index = 0; index < 32; index++)
            Require(ReferenceEquals(first, QtSourceProbe.CachedLayout(module)), "Warm processes did not share the parsed layout.");
        double warm = watch.Elapsed.TotalMilliseconds;
        watch.Restart();
        var uncached = QtSourceProbe.InspectLayout(module);
        long baseline = watch.ElapsedMilliseconds;
        Require(JsonSerializer.Serialize(first) == JsonSerializer.Serialize(uncached), "Caching changed the native module layout.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(new {
            Version = first.Version, Sha256 = first.Sha256, ColdMilliseconds = cold,
            UncachedMilliseconds = baseline, Warm32Milliseconds = warm,
            WarmPerProcessMilliseconds = warm / 32, LayoutIdentical = true,
            Scope = "Actual module parse only; not end-to-end drag latency"
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Actual WeChat {first.Version}: cold parse {cold} ms; uncached parse {baseline} ms; 32 cached lookups {warm:F2} ms; native layouts identical. Not end-to-end drag latency.");
    }

    internal static async Task Run(string output)
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(output), "warm-" + Guid.NewGuid().ToString("N").Substring(0, 8))).FullName;
        await Cache(root);
        await Queue();
        await Source(root);
        Console.WriteLine("WeChat warmup passed: shared/invalidation-aware module parse, bounded priority queue, startup/new-process discovery, no warm drag scan, same-PID account refresh and disposal.");
    }

    private static async Task Cache(string root)
    {
        string module = Path.Combine(root, "module.bin");
        File.WriteAllText(module, "version1");
        int parsed = 0;
        var cache = new WeChatModuleCache<object>(path => { Interlocked.Increment(ref parsed); return new object(); });
        var values = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => cache.Get(module))));
        Require(parsed == 1 && values.All(value => ReferenceEquals(value, values[0])), "Concurrent accounts parsed the same module more than once.");
        File.AppendAllText(module, "changed");
        var next = cache.Get(module);
        Require(parsed == 2 && !ReferenceEquals(values[0], next), "A replaced module reused the previous layout.");
        File.SetLastWriteTimeUtc(module, DateTime.UtcNow.AddMinutes(1));
        Require(!ReferenceEquals(next, cache.Get(module)) && parsed == 3, "Same-length module timestamp change did not invalidate the layout.");
        int attempts = 0;
        var retry = new WeChatModuleCache<object>(_ => ++attempts == 1 ? throw new IOException("test") : new object());
        try { retry.Get(module); throw new Exception("The initial parse should have failed."); }
        catch (IOException) { }
        Require(retry.Get(module) is not null && attempts == 2, "A failed initial parse permanently poisoned the cache.");
    }

    private static async Task Queue()
    {
        var queue = new WeChatPreparationQueue();
        var release = new TaskCompletionSource<bool>();
        var order = new List<int>();
        int active = 0, peak = 0;
        Task Work(int id) => queue.Enqueue(id, async () =>
        {
            active++; peak = Math.Max(peak, active); order.Add(id);
            if (id == 1) await release.Task;
            active--;
        });
        var first = Work(1);
        var second = Work(2);
        var third = Work(3);
        var same = Work(2);
        var fourth = Work(4);
        Require(ReferenceEquals(second, same) && order.SequenceEqual(new[] { 1 }), "Queue duplicated pending work or started concurrent scans.");
        queue.Prefer(3);
        queue.Remove(4);
        release.SetResult(true);
        await Task.WhenAll(first, second, third);
        Require(peak == 1 && order.SequenceEqual(new[] { 1, 3, 2 }) && fourth.IsCanceled, "Current drag did not take priority over queued background accounts.");

        var hold = new TaskCompletionSource<bool>();
        var running = queue.Enqueue(5, () => hold.Task);
        var pending = queue.Enqueue(6, () => throw new Exception("A disposed queue ran pending work."));
        queue.Clear(); hold.SetResult(true);
        await running;
        Require(pending.IsCanceled, "Stopping prewarming left pending scans alive.");
    }

    private sealed class Probe(int process, QtSourceProbe.DragSnapshot snapshot) : IWeChatSourceProbe
    {
        public bool IsRunning { get; set; } = true;
        public int ManagerCount { get; set; } = 1;
        public long BytesRead => 1024;
        internal int Scans;
        internal bool Disposed;
        internal int Worker;
        internal Action<CancellationToken>? Scan;
        public void Locate(CancellationToken token)
        {
            Worker = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref Scans);
            Scan?.Invoke(token);
        }
        public QtSourceProbe.DragSnapshot Capture() => snapshot with { ProcessId = process };
        public void Dispose() { Disposed = true; }
    }

    private static async Task Source(string root)
    {
        const string id = "1234567890abcdef1234567890abcdef";
        Account Create(string name)
        {
            var account = new Account(Path.Combine(root, "xwechat_files", name));
            string file = Path.Combine(account.Path, "business", "emoticon", "Persist", "12", id);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
            return account;
        }
        var one = Create("wxid_one_abcd");
        var two = Create("wxid_two_g7kz");
        var three = Create("wxid_three_g7kz");
        var snapshot = new QtSourceProbe.DragSnapshot(DateTimeOffset.Now, 1, 0, 0, 0, 0, 0, "MessageMimeData",
            [new("WeChat message record/resource-id", 10, null, id)], "", "", 0, "filehelper");
        var first = new Probe(1, snapshot);
        var second = new Probe(2, snapshot);
        (int Id, long Started, long Memory)[] processes = [(1, 100, 1)];
        var probes = new Dictionary<int, Probe> { [1] = first, [2] = second };
        var accounts = new Dictionary<int, Account[]> { [1] = [one], [2] = [two] };
        int opens = 0, uiThread = Environment.CurrentManagedThreadId;
        using var release = new ManualResetEventSlim();
        first.Scan = token => release.Wait(token);
        using var source = new WeChatNativeDragSource(() => processes,
            (process, _) => { Interlocked.Increment(ref opens); return probes[process]; }, (process, _) => accounts[process]);
        await source.Discover();
        await Until(() => Volatile.Read(ref first.Scans) == 1);
        Require(!source.IsPrepared(1) && first.Worker != uiThread, "Startup preparation scanned on the UI thread.");
        release.Set();
        await Until(() => source.IsPrepared(1));
        for (int index = 0; index < 20; index++) source.Prepare(1);
        Require(opens == 1 && first.Scans == 1 && source.Error is null, "Single-account warm clicks restarted preparation or showed a waiting error.");
        Require(source.Capture().Single().Account == one.Path, "Warm single account could not capture immediately.");
        var originalAccounts = accounts[1];
        accounts[1] = [];
        Require(source.CaptureIdentity() == id && first.Scans == 1, "Standard identity required an account directory or a new object scan.");
        accounts[1] = originalAccounts;

        processes = [(1, 100, 1), (2, 200, 1)];
        await source.Discover();
        await Until(() => source.IsPrepared(2));
        Require(source.Capture().Single().Account == one.Path, "Background discovery stole the current drag's process identity.");
        for (int index = 0; index < 20; index++)
        {
            source.Prepare(2);
            Require(source.Error is null && source.Capture().Single().Account == two.Path, "Warm account switch entered preparation.");
            source.Prepare(1);
        }
        Require(opens == 2 && first.Scans == 1 && second.Scans == 1, "Warm account switches rescanned process memory.");

        accounts[1] = [three];
        Require(source.Capture().Single().Account == three.Path && first.Scans == 1, "Same-PID account replacement needed a full rescan or used stale paths.");
        processes = [(1, 100, 1)];
        await source.Discover();
        Require(second.Disposed && !source.IsPrepared(2), "Exited account retained its process handle.");
        var replacement = new Probe(1, snapshot);
        probes[1] = replacement;
        processes = [(1, 300, 1)];
        await source.Discover();
        await Until(() => source.IsPrepared(1));
        Require(first.Disposed && replacement.Scans == 1, "Reused PID retained an old live-object binding.");

        var lazy = new Probe(3, snapshot) { ManagerCount = 0 };
        probes[3] = lazy; accounts[3] = [three];
        processes = [(1, 300, 1), (3, 400, 1)];
        await source.Discover();
        await Until(() => lazy.Disposed);
        Require(!source.IsPrepared(3), "An account without a drag manager was falsely marked ready.");
        probes[3] = new Probe(3, snapshot);
        source.Prepare(3);
        await Until(() => source.IsPrepared(3), "retry lazy manager");
        Require(source.Capture().Single().Account == three.Path, "First real drag could not retry a lazily created manager.");
        source.Dispose();
        Require(replacement.Disposed && probes[3].Disposed, "Stopping the prewarmer retained live probes.");
        using var began = new ManualResetEventSlim();
        using var aborted = new ManualResetEventSlim();
        var slow = new Probe(4, snapshot)
        {
            Scan = token =>
            {
                began.Set();
                try { token.WaitHandle.WaitOne(); token.ThrowIfCancellationRequested(); }
                finally { aborted.Set(); }
            }
        };
        using var closing = new WeChatNativeDragSource(() => [(4, 400, 1)], (_, _) => slow, (_, _) => [one]);
        await closing.Discover();
        await Until(() => began.IsSet);
        closing.Dispose();
        await Until(() => aborted.IsSet && slow.Disposed);
        Require(!closing.IsPrepared(4), "A late prewarm result was published after disposal.");
        Console.WriteLine("Single-account warm path: 20 repeated prepares, 20 multi-account switches, no repeated module/object preparation.");
    }

    private static async Task Until(Func<bool> ready, string stage = "preparation")
    {
        var deadline = Stopwatch.StartNew();
        while (!ready())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Warmup did not settle: " + stage);
            await Task.Delay(10);
        }
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
