using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SuzuEmojy.Windows;
using SuzuEmojy.Windows.Desktop;
using SuzuEmojy.Windows.WeChat;
using Drawing = System.Drawing;

internal static class WeChatTests
{
    private const string Animated = "R0lGODlhBgAFAIEAAMg8tAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh+QQACQAAACwAAAAABgAFAAAIDAABCBxIsKDBgwIDAgAh+QQBDwABACwAAAAABgAFAIEoZCgAAAAAAAAAAAAIDAABCBxIsKDBgwIDAgA7";

    internal static async Task Run(string repo, string output, bool real = false)
    {
        output = Directory.CreateDirectory(Path.Combine(output, "wechat-" + Guid.NewGuid().ToString("N"))).FullName;
        if (real) { await Real(repo, output); return; }
        WeChatNativeMessageTests.Check();
        WeChatPeImageTests.Check();
        string accountsRoot = Directory.CreateDirectory(Path.Combine(output, "xwechat_files")).FullName;
        var account = new Account(Path.Combine(accountsRoot, "wxid_fixture_one_abcd"));
        var second = new Account(Path.Combine(accountsRoot, "wxid_fixture_two_1234"));
        var keys = new Dictionary<string, byte[]> {
            [account.Path] = EmoticonCache.DeriveKey(1234567890, "wxid_fixture_one"),
            [second.Path] = EmoticonCache.DeriveKey(2345678901, "wxid_fixture_two") };
        byte[] still = Png(1500, 1000), other = Png(900, 1200, true);
        byte[] gif = Convert.FromBase64String(Animated);
        Write(account, "business/emoticon/Persist/01/01-original", still);
        Write(account, "cache/2026-12/Emoticon/01/01-copy", still);
        Write(account, "business/emoticon/PersistStore/02/02-container", gif.Concat(gif).ToArray());
        Write(second, "business/emoticon/Persist/03/03-original", other);
        Write(second, "cache/2026-12/Emoticon/03/03-gif", gif);
        const string nativeId = "1234567890abcdef1234567890abcdef";
        Write(account, "business/emoticon/Persist/12/" + nativeId, still);
        Write(second, "business/emoticon/Persist/12/" + nativeId, other);
        var hashes = Directory.GetFiles(accountsRoot, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        using var service = new WeChatStickerOperations((path, _, _) => new(path, keys[path]),
            root => AccountDiscovery.Find(root ?? accountsRoot));
        string data = Path.Combine(output, "library");
        var commands = new LibraryCommands(repo, data, service);
        byte[] directSource = File.ReadAllBytes(Path.Combine(account.Path, "business/emoticon/Persist/01/01-original"));
        var direct = await commands.Run(new("wx_drag", Category: "直接拖入", WeChatFiles:
            [new("one.dat", directSource, Path.Combine(account.Path, "business/emoticon/Persist/01/01-original"))]), true);
        Require(direct.Result is { Count: 1, Failed: 0 } && service.ScannedFiles == 0 && service.KeyReads == 1,
            "Direct encrypted drag must decrypt only the supplied file without building a cache index.");
        var plain = await commands.Run(new("wx_drag", Category: "直接拖入", WeChatFiles: [new("plain.gif", gif)]), true);
        Require(plain.Result is { Count: 1, Failed: 0 } && service.ScannedFiles == 0 && service.KeyReads == 1,
            "Direct plaintext drag must not read process memory or enumerate the cache.");
        var noPayload = await commands.Run(new("wx_drag", Category: "直接拖入"), true);
        Require(noPayload.Result.Error is not null && service.ScannedFiles == 0, "Empty OLE data must not fall back to a full scan.");
        var oldDat = await commands.Run(new("wx_drag", Category: "旧版图片", WeChatFiles:
            [new("legacy.dat", other.Select(value => (byte)(value ^ 0x72)).ToArray())]), true);
        Require(oldDat.Result is { Count: 1, Failed: 0 } && service.ScannedFiles == 0 && service.KeyReads == 1,
            "A legacy XOR .dat drop must decode the supplied image without any account or memory scan.");
        var nativeSnapshot = new QtSourceProbe.DragSnapshot(DateTimeOffset.Now, 1, 2, 3, 4, 5, 6,
            "MessageMimeData", [new("WeChat message record/resource-id", 10, null, nativeId)], "", "", 1088, "wxid_fixture_one");
        var nativeFiles = WeChatNativeDragSource.Resolve(nativeSnapshot, [second, account]);
        Require(nativeFiles is [{ Account: not null, Source: not null }] && nativeFiles[0].Account == account.Path,
            "Native drag must bind the source account instead of selecting another account's copy of the same resource.");
        int readsBeforeNative = service.DropFileReads;
        var nativeDrop = await commands.Run(new("wx_drag", Category: "原生拖拽", WeChatFiles: nativeFiles), true);
        Require(nativeDrop.Result is { Count: 0, Skipped: 1, Failed: 0 } && service.DropFileReads == readsBeforeNative + 1 &&
            service.ScannedFiles == 0 && service.KeyReads == 1 && nativeDrop.Snapshot!.Images.Any(i => i.Categories.Contains("原生拖拽")),
            "Native resource import must read the exact file once, reuse the account key and use Suzu's normal category transaction.");
        try
        {
            WeChatNativeDragSource.Resolve(nativeSnapshot with { SourceAccount = "wxid_absent" }, [account, second]);
            throw new Exception("An unknown account was accepted.");
        }
        catch (InvalidOperationException) { }
        try
        {
            WeChatNativeDragSource.Resolve(nativeSnapshot with { Entries = [] }, [account, second]);
            throw new Exception("An empty current drag reused a previous resource.");
        }
        catch (InvalidOperationException) { }
        data = Path.Combine(output, "scanner-library");
        commands = new LibraryCommands(repo, data, service);
        var discovery = await commands.Run(new("wx_discover", Value: accountsRoot), false);
        Require(service.KeyReads == 1 && discovery.Result.Sources?.Length == 2, "Discovery must find two accounts without scanning memory.");
        var scan = await commands.Run(new("wx_scan", Value: accountsRoot, Account: account.Name), false);
        Require(scan.Result is { Error: null, Count: 2, Failed: 0 } && service.KeyReads == 1, "Scan must split GIF containers and deduplicate originals.");
        var items = scan.Result.Items!;
        string exportFolder = Path.Combine(output, "scan-export");
        var exported = await commands.Run(new("wx_export", Value: accountsRoot, Items: items, Destination: exportFolder), false);
        Require(exported.Result is { Count: 2, Failed: 0 } && Directory.GetFiles(exportFolder).Any(p => File.ReadAllBytes(p).SequenceEqual(still)),
            "Automatic export must preserve original static-image bytes.");
        var repeatExport = await commands.Run(new("wx_export", Value: accountsRoot, Items: items, Destination: exportFolder), false);
        Require(repeatExport.Result is { Count: 0, Skipped: 2 }, "Repeated exports must skip identical content.");
        var pngExport = await commands.Run(new("wx_export", Value: accountsRoot, Items: items, Destination: Path.Combine(output, "png-export"), OutputFormat: "png"), false);
        Require(pngExport.Result is { Count: 2, Failed: 0 } && Directory.GetFiles(pngExport.Result.Destination!).All(p => Path.GetExtension(p) == ".png"),
            "PNG export must convert the selected animation to a static PNG.");
        var gifExport = await commands.Run(new("wx_export", Value: accountsRoot, Items: items, Destination: Path.Combine(output, "gif-export"), OutputFormat: "gif"), false);
        Require(gifExport.Result is { Count: 2, Failed: 0 } && Directory.GetFiles(gifExport.Result.Destination!).Any(p => File.ReadAllBytes(p).SequenceEqual(gif)),
            "GIF export must preserve existing animations.");
        var preview = await commands.Run(new("wx_detail", Items: [items.Single(i => i.Animated)]), false);
        Require(preview.Result.Previews is [{ Native: not null }], "Animated detail must use Suzu's existing frame player.");
        var imported = await commands.Run(new("wx_import", Paths: items.Select(i => i.Id).ToArray(), Category: "扫描目标"), true);
        Require(imported.Result is { Count: 2, Failed: 0 } && imported.Snapshot!.Images.All(i => i.Categories.Contains("扫描目标")), "Scanner imports must reach the selected category.");
        var cleanStill = imported.Snapshot!.Images.Single(i => !i.Animated);
        using (var image = Drawing.Image.FromFile(cleanStill.Path))
            Require(image.Width == 720 && image.Height == 480 && System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(cleanStill.Path)).IndexOf("suzu-fixture-private-note", StringComparison.Ordinal) < 0, "Scanner import bypassed resizing or metadata cleaning.");
        Require(File.ReadAllBytes(imported.Snapshot.Images.Single(i => i.Animated).Path).SequenceEqual(gif), "Animated GIF cleaning must preserve animation bytes.");
        var repeated = await commands.Run(new("wx_import", Paths: items.Select(i => i.Id).ToArray(), Category: "另一个分类"), true);
        Require(repeated.Result is { Count: 0, Skipped: 2, Failed: 0 } && repeated.Snapshot!.Images.All(i => i.Categories.Contains("另一个分类")), "Exact duplicate handling must use the normal ingest transaction.");
        await commands.Run(new("wx_scan", Value: accountsRoot, Account: account.Name, Kind: "chat"), false);
        Require(service.KeyReads == 1, "A scope change must reuse only this account's validated session key.");
        var scannedSecond = await commands.Run(new("wx_scan", Value: accountsRoot, Account: second.Name), false);
        Require(scannedSecond.Result.Count == 2 && service.KeyReads == 2, "Accounts must not share the decryption key.");
        foreach (var file in hashes) Require(File.ReadAllBytes(file.Key).SequenceEqual(file.Value), "A scan/import modified WeChat source data.");
        await CategoryDrops(repo, output);
        await Bridge(repo, output);
        Console.WriteLine("WeChat tests passed: native 47 and 49/8 parsing, exact account/resource resolution, one-file imports without cache scanning, discovery, two-account AES, container splitting, previews, export formats, cleaning, deduplication, category drops and native OLE forwarding.");

        void Write(Account who, string relative, byte[] content)
        {
            string path = Path.Combine(who.Path, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var aes = Aes.Create(); aes.Key = keys[who.Path]; aes.IV = keys[who.Path];
            using var encrypt = aes.CreateEncryptor();
            File.WriteAllBytes(path, encrypt.TransformFinalBlock(content, 0, content.Length));
        }
    }

    private static async Task CategoryDrops(string repo, string output)
    {
        var constructor = typeof(DragEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(IDataObject), typeof(DragDropKeyStates), typeof(DragDropEffects), typeof(DependencyObject), typeof(Point)], null)!;
        foreach (bool grid in new[] { false, true })
        {
            string data = Path.Combine(output, "drop-" + grid);
            var commands = new LibraryCommands(repo, data);
            await commands.Run(new("create_category", Value: "当前"), true);
            await commands.Run(new("create_category", Value: "投放目标"), true);
            await commands.SaveSettings(new Dictionary<string, object> { ["sidebar_is_grid_mode"] = grid, ["disable_animations"] = true });
            var window = new MainWindow(await LibrarySnapshot.ReadAsync(data), true, commands);
            try
            {
                window.Show(); window.UpdateLayout();
                Button Find(string name) => Descendants(window.Categories).OfType<Button>().Single(b => Equals(b.ToolTip, name));
                Find("当前").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                foreach (bool bitmap in new[] { false, true })
                {
                    string path = Path.Combine(output, "drop-source-" + grid + "-" + bitmap + ".png");
                    File.WriteAllBytes(path, Png(1600, 800, bitmap));
                    IDataObject payload;
                    if (bitmap)
                    {
                        var image = new BitmapImage(new Uri(path)); image.Freeze();
                        payload = new DataObject(DataFormats.Bitmap, image);
                    }
                    else payload = new DataObject(DataFormats.FileDrop, new[] { path });
                    var changed = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Changed(LibrarySnapshot snapshot) => changed.TrySetResult(snapshot);
                    window.LibraryChanged += Changed;
                    var button = Find("投放目标");
                    var args = (DragEventArgs)constructor.Invoke([payload, DragDropKeyStates.LeftMouseButton, DragDropEffects.Copy, button, new Point(5, 5)]);
                    args.RoutedEvent = DragDrop.DropEvent; button.RaiseEvent(args);
                    Require(args.Handled && args.Effects == DragDropEffects.Copy, "Category list/tile rejected external drop.");
                    var snapshot = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    window.LibraryChanged -= Changed;
                    Require(snapshot.Images.Length == (bitmap ? 2 : 1) && snapshot.Images.All(i => i.Categories.SequenceEqual(["投放目标"])), "External drop used the current category instead of the icon's target.");
                    foreach (var sticker in snapshot.Images)
                    {
                        using var image = Drawing.Image.FromFile(sticker.Path);
                        Require(image.Width == 720 && image.Height == 360, "External category drop bypassed cleaning.");
                    }
                }
            }
            finally { window.Close(); }
        }
    }

    private static async Task Bridge(string repo, string output)
    {
        var commands = new LibraryCommands(repo, Path.Combine(output, "bridge"));
        var window = new MainWindow(await LibrarySnapshot.ReadAsync(Path.Combine(output, "bridge")), true, commands);
        window.Show(); window.UpdateLayout();
        try
        {
            int calls = 0, captures = 0; bool allowed = true;
            using var bridge = new WeChatOleDropBridge(window, () => allowed, (_, _) => true,
                (_, files) => { Require(files is [{ ResourceId: "native-resource" }], "Native OLE bridge discarded the captured current resource."); calls++; return true; },
                () => { captures++; return [new("native.gif", Bytes: Convert.FromBase64String(Animated), ResourceId: "native-resource")]; });
            nint nativeTarget = GetProp(new WindowInteropHelper(window).Handle, "OleDropTargetInterface");
            var nativeEnter = NativeMethod<NativeEnter>(nativeTarget, 3);
            var nativeOver = NativeMethod<NativeOver>(nativeTarget, 4);
            var nativeLeave = NativeMethod<NativeLeave>(nativeTarget, 5);
            var nativeDrop = NativeMethod<NativeEnter>(nativeTarget, 6);
            var empty = new System.Windows.Forms.DataObject();
            nint pointer = Marshal.GetComInterfaceForObject(empty, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
            try
            {
                uint effect = 1;
                Require(nativeEnter(nativeTarget, pointer, 1, 0, ref effect) == 0 && effect == 1, "Registered COM target rejected WeChat's zero-format payload.");
                nativeDrop(nativeTarget, pointer, 0, 0, ref effect);
                Require(calls == 1 && captures == 1 && effect == 1, "Empty OLE drop did not capture the native current resource.");
                allowed = false; effect = 1;
                nativeEnter(nativeTarget, pointer, 1, 0, ref effect);
                Require(effect == 0 && calls == 1, "Non-WeChat empty drags must stay with WPF.");
                nativeLeave(nativeTarget);
            }
            finally { Marshal.Release(pointer); }
            string realDrop = Path.Combine(output, "native-forwarded.png");
            File.WriteAllBytes(realDrop, Png(1500, 1000));
            var regular = new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.FileDrop, new[] { realDrop });
            pointer = Marshal.GetComInterfaceForObject(regular, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
            try
            {
                var completed = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                window.LibraryChanged += snapshot => completed.TrySetResult(snapshot);
                Point screen = window.GalleryPage.PointToScreen(new Point(400, 260));
                long packed = (long)(uint)(int)screen.X | ((long)(int)screen.Y << 32);
                allowed = false; // This is an ordinary Explorer source, not a WeChat source.
                uint effect = 1;
                nativeEnter(nativeTarget, pointer, 1, packed, ref effect);
                Require(effect == 1, "Native WPF forwarding rejected a normal file DragEnter over the gallery.");
                nativeOver(nativeTarget, 1, packed, ref effect);
                nativeDrop(nativeTarget, pointer, 0, packed, ref effect);
                Require((await completed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Images.Length == 1,
                    "Native WPF forwarding lost a real external file Drop.");
                Require(calls == 1, "Ordinary OLE drags must not be intercepted.");
            }
            finally { Marshal.Release(pointer); }
        }
        finally { window.Close(); }
    }

    private static T NativeMethod<T>(nint target, int slot) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(
        Marshal.ReadIntPtr(Marshal.ReadIntPtr(target), slot * IntPtr.Size));
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int NativeEnter(nint self, nint data, uint keys, long point, ref uint effect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int NativeOver(nint self, uint keys, long point, ref uint effect);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int NativeLeave(nint self);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint window, string name);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Descendants(VisualTreeHelper.GetChild(root, i))) yield return child;
    }

    private static byte[] Png(int width, int height, bool alternate = false)
    {
        using var image = new Drawing.Bitmap(width, height);
        using (var g = Drawing.Graphics.FromImage(image))
        {
            g.Clear(alternate ? Drawing.Color.LightPink : Drawing.Color.LightSkyBlue);
            g.FillEllipse(Drawing.Brushes.DarkSlateBlue, width / 5, height / 5, width / 2, height / 2);
            g.FillRectangle(alternate ? Drawing.Brushes.Green : Drawing.Brushes.Orange, width / 2, height / 2, width / 3, height / 3);
        }
        using var stream = new MemoryStream(); image.Save(stream, Drawing.Imaging.ImageFormat.Png);
        stream.Position = 0;
        var decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var metadata = new BitmapMetadata("png");
        metadata.SetQuery("/tEXt/{str=Comment}", "suzu-fixture-private-note");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(decoded, null, metadata, null));
        using var output = new MemoryStream(); encoder.Save(output); return output.ToArray();
    }

    private static async Task Real(string repo, string output)
    {
        var commands = new LibraryCommands(repo, Path.Combine(output, "data"));
        try
        {
            var found = await commands.Run(new("wx_discover"), false);
            var accounts = found.Result.Sources ?? [];
            Require(accounts.Length > 0, "No local WeChat account available.");
            foreach (var account in accounts)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var scanned = await commands.Run(new("wx_scan", Value: found.Result.Destination, Account: account.Key), false);
                Require(scanned.Result.Error is null && scanned.Result.Count > 0, scanned.Result.Error ?? "Empty real scan.");
                var result = await commands.Run(new("wx_import", Paths: scanned.Result.Items!.Select(i => i.Id).ToArray(), Category: "微信实测"), true);
                Require(result.Result.Error is null && result.Result.Failed == 0 && result.Result.Count + result.Result.Skipped == scanned.Result.Count, "Real scanned image imports failed.");
                foreach (var image in result.Snapshot!.Images)
                {
                    Require(image.Categories.Contains("微信实测"), "Real image imported into wrong category.");
                    if (!image.Animated)
                    {
                        using var picture = Drawing.Image.FromFile(image.Path);
                        Require(Math.Max(picture.Width, picture.Height) <= ImportImageSize.MaxSide, "Real scan bypassed still-image cleaning.");
                    }
                }
                Console.WriteLine($"Real WeChat: {scanned.Result.Count} scanned, {scanned.Result.Failed} failures, {result.Result.Count} cleaned imports, {result.Snapshot.Images.Count(i => i.Animated)} animated; {watch.Elapsed.TotalSeconds:F1}s.");
                foreach (string warning in scanned.Result.Warnings ?? []) Console.WriteLine(warning);
                var exports = await commands.Run(new("wx_export", Value: found.Result.Destination, Items: scanned.Result.Items,
                    Destination: Path.Combine(output, "real-export")), false);
                Require(exports.Result.Error is null && exports.Result.Failed == 0 && exports.Result.Count + exports.Result.Skipped == scanned.Result.Count,
                    "Real scanned sticker export failed.");
            }

        }
        finally { await commands.ReleaseWeChat(); }
    }

    internal static async Task NativeLive(string repo, string output)
    {
        output = Directory.CreateDirectory(Path.Combine(output, "native-live-" + Guid.NewGuid().ToString("N"))).FullName;
        var processes = System.Diagnostics.Process.GetProcessesByName("Weixin");
        int processId;
        try { processId = processes.OrderByDescending(p => p.WorkingSet64).First().Id; }
        finally { foreach (var process in processes) process.Dispose(); }
        using var probe = new QtSourceProbe(processId);
        await Task.Run(() => probe.LocateObjects(Console.WriteLine));
        Console.WriteLine("READY: waiting for a current native WeChat sticker drag for 45 seconds.");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        QtSourceProbe.DragSnapshot? captured = null;
        while (watch.Elapsed < TimeSpan.FromSeconds(45))
        {
            captured = probe.Capture();
            if (captured is not null) break;
            await Task.Delay(16);
        }
        Require(captured is not null, "No current native drag observed.");
        var files = WeChatNativeDragSource.Resolve(captured!, AccountDiscovery.Find());
        using var service = new WeChatStickerOperations();
        var commands = new LibraryCommands(repo, Path.Combine(output, "library"), service);
        var result = await commands.Run(new("wx_drag", Category: "当前拖拽实测", WeChatFiles: files), true);
        Require(result.Result is { Error: null, Failed: 0, Count: 1 } && service.DropFileReads == 1 && service.ScannedFiles == 0,
            "Live native drag import failed: " + string.Join(";", result.Result.Warnings ?? []) + result.Result.Error);
        Console.WriteLine($"Live native drag: source account matched; {captured!.ReadBytes} message bytes read; one original read; no cache scan; imported {result.Result.Count} sticker, animated={result.Snapshot!.Images[0].Animated}.");
        await commands.ReleaseWeChat();
    }

    internal static async Task NativeReplay(string repo, string captures, string output)
    {
        output = Directory.CreateDirectory(Path.Combine(output, "native-replay-" + Guid.NewGuid().ToString("N"))).FullName;
        using var service = new WeChatStickerOperations();
        var commands = new LibraryCommands(repo, Path.Combine(output, "library"), service);
        int verified = 0;
        foreach (string directory in Directory.GetDirectories(captures))
        {
            string report = Path.Combine(directory, "location.json");
            if (!File.Exists(report)) continue;
            using var located = System.Text.Json.JsonDocument.Parse(File.ReadAllText(report));
            if (located.RootElement.GetProperty("Status").GetString() != "located") continue;
            string source = located.RootElement.GetProperty("Paths")[0].GetString()!;
            var owner = AccountDiscovery.Find().Single(a => source.StartsWith(a.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<QtSourceProbe.DragSnapshot>(File.ReadAllText(Path.Combine(directory, "source.json")))!;
            // Historical snapshots did not persist the wrapper's account. This
            // replay uses the account recorded by that drag's original locator;
            // it never dereferences expired pointers or claims a fresh live drag.
            snapshot = snapshot with { SourceAccount = owner.Name };
            var files = WeChatNativeDragSource.Resolve(snapshot, [owner]);
            Require(files.Single().Source == source, "Native replay resolved a different cache file.");
            byte[] before = File.ReadAllBytes(source);
            int reads = service.DropFileReads, keys = service.KeyReads;
            var imported = await commands.Run(new("wx_drag", Category: "原生拖拽实样", WeChatFiles: files), true);
            Require(imported.Result.Error is null && imported.Result.Failed == 0 && imported.Result.Count + imported.Result.Skipped == 1,
                string.Join(";", imported.Result.Warnings ?? []) + imported.Result.Error);
            Require(service.DropFileReads == reads + 1 && service.ScannedFiles == 0 && service.KeyReads <= keys + 1,
                "Real resource replay scanned the image library or read extra target files.");
            Require(before.SequenceEqual(File.ReadAllBytes(source)), "Replay modified the WeChat source file.");
            Console.WriteLine($"Real native replay {++verified}: current resource imported; one original file read; key reads={service.KeyReads}; scans={service.ScannedFiles}.");
        }
        Require(verified > 0 && service.KeyReads == 1, "No real capture replayed or session key was not reused.");
        var processes = System.Diagnostics.Process.GetProcessesByName("Weixin");
        int processId;
        try { processId = processes.OrderByDescending(p => p.WorkingSet64).First().Id; }
        finally { foreach (var process in processes) process.Dispose(); }
        using var probe = new QtSourceProbe(processId);
        probe.LocateObjects(Console.WriteLine);
        Require(probe.Layout.Emoji is not null && probe.Layout.AppEmoji is not null && probe.Objects.Count(o => o.Type == "QDragManager") == 1,
            "Current WeChat process did not match the integrated native drag parser.");
        Console.WriteLine($"Current WeChat {probe.Layout.Version}: native 47 and 49/8 layouts verified; unique drag manager bound. Replay is not a fresh end-to-end mouse drag.");
        await commands.ReleaseWeChat();
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
