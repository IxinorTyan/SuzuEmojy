using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Desktop;
using SuzuEmojy.Windows.WeChat;

internal static class WeChatAccountTests
{
    private const string Id = "1234567890abcdef1234567890abcdef";

    internal static void Run(string output)
    {
        string root = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(output), "accounts-" + Guid.NewGuid().ToString("N").Substring(0, 8))).FullName;
        Account Create(string location, string name, bool resource = true)
        {
            var account = new Account(Path.Combine(root, location, "xwechat_files", name));
            Directory.CreateDirectory(Path.Combine(account.Path, "business", "emoticon"));
            if (resource)
            {
                string file = Resource(account);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, new byte[] { 1, 2, 3 });
            }
            return account;
        }

        var one = Create("default", "wxid_one_abcd");
        var two = Create("default", "wxid_two_1234");
        var old = Create("old", "wxid_one_1234");
        var absent = Create("old", "wxid_one_5678", false);
        var exact = Create("default", "wxid_one");
        var clone = Create("isolated", one.Name);
        var letters = Create("letters", "wxid_letters_g7kz");
        var upper = Create("upper", "wxid_upper_Z9Qm");
        var renamed = new Account(Path.Combine(root, "redirected", "wxid_redirected_r8xz"));
        Directory.CreateDirectory(Path.GetDirectoryName(Resource(renamed))!);
        File.WriteAllBytes(Resource(renamed), new byte[] { 4, 5, 6 });
        var snapshot = new QtSourceProbe.DragSnapshot(DateTimeOffset.Now, 1, 2, 3, 4, 5, 6,
            "MessageMimeData", [new("WeChat message record/resource-id", 10, null, Id)], "", "", 1088, "wxid_one");
        var originals = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(file => file, File.ReadAllBytes);

        void Resolves(Account expected, Account[] discovered, Account[]? process = null, QtSourceProbe.DragSnapshot? drag = null)
        {
            var files = WeChatNativeDragSource.Resolve(drag ?? snapshot, discovered, process);
            Require(files is [{ Source: not null, Account: not null, ResourceId: Id }] &&
                files[0].Account == expected.Path && files[0].Source == Resource(expected), "Resolved the wrong source account or resource.");
        }
        void Rejects(string reason, Account[] discovered, Account[]? process = null, QtSourceProbe.DragSnapshot? drag = null)
        {
            try { WeChatNativeDragSource.Resolve(drag ?? snapshot, discovered, process); }
            catch (Exception error) when (error is InvalidOperationException or FileNotFoundException)
            {
                Require(error.Message.Contains(reason), "Wrong diagnostic: " + error.Message);
                return;
            }
            throw new Exception("Accepted an unresolved source account: " + reason);
        }

        Resolves(one, [two, one]); // Multiple distinct logged-in accounts.
        Resolves(exact, [old, one, exact]); // Exact name wins over suffix aliases.
        Resolves(one, [absent, one]); // Only one alias contains this resource.
        Resolves(one, [one, new Account(one.Path.ToUpperInvariant() + "\\"), one]);
        Resolves(clone, [one, old, exact], [clone]); // Source process beats default/old locations.
        Resolves(clone, [], [clone]); // Isolated root is absent from global configuration.
        Resolves(two, [one], [two]); // A peer's account-like ID is not the process owner.
        Resolves(one, [old, one], [one, new Account(one.Path + "\\")]);
        Resolves(one, [one], drag: snapshot with { SourceAccount = "WXID_ONE" });
        Resolves(one, [old, one], drag: snapshot with { SourceAccount = one.Name });
        Rejects("多个缓存目录", [one, old]);
        Rejects("多个缓存目录", [one, clone]); // Resolver must not collapse different roots by MD5.
        Rejects("多个缓存目录", [], [one, clone]);
        Rejects("未找到", [two], drag: snapshot with { SourceAccount = "wxid_missing" });
        Rejects("未取得", [one], drag: snapshot with { SourceAccount = null });
        Rejects("没有唯一", [one], drag: snapshot with { Entries = [] });
        Rejects("没有唯一", [one], drag: snapshot with { Entries = [.. snapshot.Entries,
            new("WeChat message record/resource-id", 10, null, "fedcba0987654321fedcba0987654321")] });
        Rejects("尚未缓存", [one, absent], [absent]); // Do not borrow a stale root's file.
        Rejects("尚未缓存", [two, absent]); // Do not borrow another account's identical resource ID.
        Resolves(one, [one], drag: snapshot with { Entries = [.. snapshot.Entries, snapshot.Entries[0]] });
        Resolves(letters, [one, two, letters], drag: snapshot with { SourceAccount = "wxid_letters" });
        Resolves(upper, [one, upper], drag: snapshot with { SourceAccount = "wxid_upper" });
        Resolves(renamed, [], [renamed], snapshot with { SourceAccount = "wxid_redirected" });
        foreach (string? context in new string?[] { "filehelper", "wxid_chat_peer", "123456789@chatroom", "brand_customer", null })
        {
            Resolves(one, [two, one], [one], snapshot with { SourceAccount = context });
            Resolves(two, [one, two], [two], snapshot with { SourceAccount = context });
            Rejects("尚未缓存", [one, two], [absent], snapshot with { SourceAccount = context });
            Rejects("多个缓存目录", [one, two], [one, two], snapshot with { SourceAccount = context });
        }
        Resolves(one, [two], [absent, one], snapshot with { SourceAccount = "filehelper" });
        Rejects("未找到", [one, two], [], snapshot with { SourceAccount = "filehelper" });
        Require(WeChatAccountIdentity.FromDirectory("wxid_letters_g7kz") == "wxid_letters" &&
            WeChatAccountIdentity.FromDirectory("wxid_upper_Z9Qm") == "wxid_upper" &&
            WeChatAccountIdentity.FromDirectory("wxid_fixture_abcdef") == "wxid_fixture_abcdef",
            "Account identity must remove the four-character alphanumeric directory discriminator, not an arbitrary suffix.");
        Require(EmoticonCache.DeriveKey(1234567890, WeChatAccountIdentity.FromDirectory(letters.Name))
            .SequenceEqual(EmoticonCache.DeriveKey(1234567890, "wxid_letters")),
            "Cache decryption and native drag matching disagree on account identity.");

        var paths = WeChatProcessAccounts.FromPaths([Resource(one), @"\\?\" + Resource(one), Resource(clone),
            Path.Combine(root, "xwechat_files", "all_users", "config.ini"), Path.Combine(root, "unrelated.dat")]);
        Require(paths.Length == 2 && paths.Any(account => account.Path == one.Path) && paths.Any(account => account.Path == clone.Path),
            "Open file paths did not discover and deduplicate the isolated account roots.");
        var redirectedPaths = WeChatProcessAccounts.FromPaths([Resource(renamed), @"\\?\" + Resource(renamed), renamed.Path]);
        Require(redirectedPaths is [{ Path: var redirectedPath }] && redirectedPath == renamed.Path,
            "Account structure detection still depends on the parent being named xwechat_files.");
        CheckHandles(one, clone);
        CheckHandles(renamed, letters);
        CheckManyAccounts(root, snapshot);
        foreach (var original in originals)
            Require(File.ReadAllBytes(original.Key).SequenceEqual(original.Value), "Account resolution modified a source file.");
        Console.WriteLine("WeChat multi-account tests passed: exact/alias/process roots, ambiguity, missing source, native handle discovery and read-only files.");
    }

    internal static int Hold(string path)
    {
        while (true)
        {
            using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                Console.WriteLine("ready"); Console.Out.Flush();
                string? next = Console.ReadLine();
                if (next is null or "exit") return 0;
                path = next;
            }
        }
    }

    private static void CheckManyAccounts(string root, QtSourceProbe.DragSnapshot snapshot)
    {
        var accounts = Enumerable.Range(0, 256).Select(index => new Account(Path.Combine(root, "many", "xwechat_files",
            $"wxid_many_{index:D4}_g7kz"))).ToArray();
        foreach (var account in accounts)
        {
            string resource = Resource(account);
            Directory.CreateDirectory(Path.GetDirectoryName(resource)!);
            File.WriteAllBytes(resource, new byte[] { 1, 2, 3 });
        }
        var reversed = accounts.Reverse().ToArray();
        foreach (var account in accounts)
        {
            var files = WeChatNativeDragSource.Resolve(snapshot with { SourceAccount = account.Name.Substring(0, account.Name.Length - 5) }, reversed);
            Require(files.Single().Account == account.Path, "Many-account resolution depended on discovery order.");
        }

        var children = new List<Process>();
        try
        {
            foreach (var account in accounts.Take(8)) children.Add(StartWorker(Resource(account)));
            foreach (var child in children) ReadReady(child);
            var watch = Stopwatch.StartNew();
            // Switch repeatedly among more than two live process IDs. The same
            // resource ID exists under every account; only the source may win.
            for (int round = 0; round < 3; round++)
                for (int index = children.Count - 1; index >= 0; index--)
                {
                    var process = WeChatProcessAccounts.Find(children[index].Id);
                    Require(process.Length == 1 && process[0].Path == accounts[index].Path, "Live multi-process discovery crossed accounts.");
                    var files = WeChatNativeDragSource.Resolve(snapshot with { SourceAccount = accounts[index].Name }, reversed, process);
                    Require(files.Single().Account == accounts[index].Path, "Switching among many source processes selected another account.");
                    var conversationFiles = WeChatNativeDragSource.Resolve(snapshot with { SourceAccount = "filehelper" }, reversed, process);
                    Require(conversationFiles.Single().Account == accounts[index].Path, "Conversation context overrode the process account.");
                }
            // A process can log out and reopen a different account without a new
            // PID. A fresh path snapshot must not retain its old account.
            children[0].StandardInput.WriteLine(Resource(accounts[255]));
            ReadReady(children[0]);
            var changed = WeChatProcessAccounts.Find(children[0].Id);
            Require(changed.Length == 1 && changed[0].Path == accounts[255].Path, "Same-PID account change retained the previous root.");
            Console.WriteLine($"Many-account tests passed: 256 directories, 8 simultaneous processes, 24 source switches and same-PID account replacement in {watch.ElapsedMilliseconds} ms.");
        }
        finally
        {
            foreach (var child in children)
            {
                if (!child.HasExited)
                {
                    child.StandardInput.WriteLine("exit");
                    if (!child.WaitForExit(5000)) { child.Kill(); child.WaitForExit(5000); }
                }
                child.Dispose();
            }
        }
    }

    private static Process StartWorker(string path) => Process.Start(new ProcessStartInfo(
        Path.Combine(AppContext.BaseDirectory, "SuzuEmojy.Windows.Tests.exe"),
        "--wechat-account-handle-worker " + WindowsCommandLine.QuoteArgument(path))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true })!;

    private static void ReadReady(Process child)
    {
        var ready = child.StandardOutput.ReadLineAsync();
        Require(ready.Wait(TimeSpan.FromSeconds(10)) && ready.Result == "ready", "Isolated account process did not start.");
    }

    private static void CheckHandles(Account own, Account remote)
    {
        using var file = File.Open(Resource(own), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var events = new List<ManualResetEvent>();
        try
        {
            // Force the native snapshot to grow beyond its initial 64 KiB.
            for (int index = 0; index < 1800; index++) events.Add(new ManualResetEvent(false));
            using var current = Process.GetCurrentProcess();
            int before = current.HandleCount;
            var watch = Stopwatch.StartNew();
            for (int repeat = 0; repeat < 3; repeat++)
            {
                var found = WeChatProcessAccounts.Find(current.Id);
                Require(found.Any(account => account.Path == own.Path) && found.All(account => account.Path != remote.Path),
                    "Native handle discovery missed the open account or selected an unopened account.");
            }
            current.Refresh();
            Require(current.HandleCount < before + 30, "Account discovery leaked duplicated handles.");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { WeChatProcessAccounts.Find(current.Id, cancelled.Token); throw new Exception("Cancellation was ignored."); }
            catch (OperationCanceledException) { }
            Console.WriteLine($"Native account handle discovery: three snapshots of 1,800+ handles in {watch.ElapsedMilliseconds} ms.");

            using var child = StartWorker(Resource(remote));
            try
            {
                ReadReady(child);
                var discovered = WeChatProcessAccounts.Find(child.Id);
                Require(discovered.Any(account => account.Path == remote.Path) && discovered.All(account => account.Path != own.Path),
                    "Account discovery crossed process boundaries.");
                child.StandardInput.WriteLine("exit");
                Require(child.WaitForExit(5000) && child.ExitCode == 0, "Account file worker did not exit normally.");
            }
            finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(5000); } }
        }
        finally { foreach (var item in events) item.Dispose(); }
    }

    private static string Resource(Account account) => Path.Combine(account.Path, "business", "emoticon", "Persist", "12", Id);
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
