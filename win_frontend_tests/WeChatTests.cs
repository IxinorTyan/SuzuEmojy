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
        output = Directory.CreateDirectory(Path.Combine(output, "wechat-" + Guid.NewGuid().ToString("N").Substring(0, 8))).FullName;
        if (real) { await Real(repo, output); return; }
        WeChatFormatTests.Check();
        GifContentMatchTests.Check(output);
        WeChatOriginalDownloadTests.Check(output);
        await WeChatOriginalMatchTests.Run(repo, output);
        await WeChatWarmupTests.Run(output);
        WeChatAccountTests.Run(output);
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
        var direct = await commands.Run(new WeChatDropImport(Category: "直接拖入", Files:
            [new("one.dat", directSource, Path.Combine(account.Path, "business/emoticon/Persist/01/01-original"))]), true);
        Require(direct.Result is { Count: 1, Failed: 0 } && service.ScannedFiles == 0 && service.KeyReads == 1,
            "Direct encrypted drag must decrypt only the supplied file without building a cache index.");
        var plain = await commands.Run(new WeChatDropImport(Category: "直接拖入", Files: [new("plain.gif", gif)]), true);
        Require(plain.Result is { Count: 1, Failed: 0 } && service.ScannedFiles == 0 && service.KeyReads == 1,
            "Direct plaintext drag must not read process memory or enumerate the cache.");
        var noPayload = await commands.Run(new WeChatDropImport([], "直接拖入"), true);
        Require(noPayload.Result.Error is not null && service.ScannedFiles == 0, "Empty OLE data must not fall back to a full scan.");
        var oldDat = await commands.Run(new WeChatDropImport(Category: "旧版图片", Files:
            [new("legacy.dat", other.Select(value => (byte)(value ^ 0x72)).ToArray())]), true);
        Require(oldDat.Result is { Count: 1, Failed: 0 } && service.ScannedFiles == 0 && service.KeyReads == 1,
            "A legacy XOR .dat drop must decode the supplied image without any account or memory scan.");
        var nativeSnapshot = new QtSourceProbe.DragSnapshot(DateTimeOffset.Now, 1, 2, 3, 4, 5, 6,
            "MessageMimeData", [new("WeChat message record/resource-id", 10, null, nativeId)], "", "", 1088, "wxid_fixture_one");
        var nativeFiles = WeChatNativeDragSource.Resolve(nativeSnapshot, [second, account]);
        Require(nativeFiles is [{ Account: not null, Source: not null }] && nativeFiles[0].Account == account.Path,
            "Native drag must bind the source account instead of selecting another account's copy of the same resource.");
        const string nativeOriginalUrl = "https://vweixinf.tc.qq.com/current-resource";
        var originalSnapshot = nativeSnapshot with { Entries = [.. nativeSnapshot.Entries,
            new("WeChat message record/original-url",10,null,nativeOriginalUrl)] };
        var originalFiles = WeChatNativeDragSource.Resolve(originalSnapshot,[second,account]);
        Require(originalFiles[0].Account == account.Path && originalFiles[0].OriginalUrl == nativeOriginalUrl,
            "Original CDN URL lost its current source-account/resource binding.");
        var conflictingUrls = originalSnapshot with { Entries = [.. originalSnapshot.Entries,
            new("WeChat message record/original-url",10,null,"https://vweixinf.tc.qq.com/other-resource")] };
        Require(WeChatNativeDragSource.Resolve(conflictingUrls,[second,account])[0].OriginalUrl is null,
            "Picked one of conflicting original CDN resources.");
        int readsBeforeNative = service.DropFileReads;
        var nativeDrop = await commands.Run(new WeChatDropImport(Category: "原生拖拽", Files: nativeFiles), true);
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
        var discovery = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Discover, Folder: accountsRoot), false);
        Require(service.KeyReads == 1 && discovery.Result is DiscoveryResult { Sources.Length: 2 }, "Discovery must find two accounts without scanning memory.");
        var scan = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Scan, Folder: accountsRoot, Account: account.Name), false);
        Require(scan.Result is { Error: null, Count: 2, Failed: 0 } && service.KeyReads == 1, "Scan must split GIF containers and deduplicate originals.");
        var items = ((StickerListResult)scan.Result).Items;
        string exportFolder = Path.Combine(output, "scan-export");
        var exported = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Export, Folder: accountsRoot, Items: items, Destination: exportFolder), false);
        Require(exported.Result is { Count: 2, Failed: 0 } && Directory.GetFiles(exportFolder).Any(p => File.ReadAllBytes(p).SequenceEqual(still)),
            "Automatic export must preserve original static-image bytes.");
        var repeatExport = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Export, Folder: accountsRoot, Items: items, Destination: exportFolder), false);
        Require(repeatExport.Result is { Count: 0, Skipped: 2 }, "Repeated exports must skip identical content.");
        var pngExport = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Export, Folder: accountsRoot, Items: items, Destination: Path.Combine(output, "png-export"), OutputFormat: "png"), false);
        Require(pngExport.Result is { Count: 2, Failed: 0 } && Directory.GetFiles(pngExport.Result.Destination!).All(p => Path.GetExtension(p) == ".png"),
            "PNG export must convert the selected animation to a static PNG.");
        var gifExport = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Export, Folder: accountsRoot, Items: items, Destination: Path.Combine(output, "gif-export"), OutputFormat: "gif"), false);
        Require(gifExport.Result is { Count: 2, Failed: 0 } && Directory.GetFiles(gifExport.Result.Destination!).Any(p => File.ReadAllBytes(p).SequenceEqual(gif)),
            "GIF export must preserve existing animations.");
        var preview = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Detail, Items: [items.Single(i => i.Animated)]), false);
        Require(preview.Result is StickerPreviewResult { Previews: [{ Native: not null }] }, "Animated detail must use Suzu's existing frame player.");
        var imported = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Import, SelectedIds: items.Select(i => i.Id).ToArray(), Category: "扫描目标"), true);
        Require(imported.Result is { Count: 2, Failed: 0 } && imported.Snapshot!.Images.All(i => i.Categories.Contains("扫描目标")), "Scanner imports must reach the selected category.");
        var cleanStill = imported.Snapshot!.Images.Single(i => !i.Animated);
        using (var image = Drawing.Image.FromFile(cleanStill.Path))
            Require(image.Width == 720 && image.Height == 480 && System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(cleanStill.Path)).IndexOf("suzu-fixture-private-note", StringComparison.Ordinal) < 0, "Scanner import bypassed resizing or metadata cleaning.");
        Require(File.ReadAllBytes(imported.Snapshot.Images.Single(i => i.Animated).Path).SequenceEqual(gif), "Animated GIF cleaning must preserve animation bytes.");
        var repeated = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Import, SelectedIds: items.Select(i => i.Id).ToArray(), Category: "另一个分类"), true);
        Require(repeated.Result is { Count: 0, Skipped: 2, Failed: 0 } && repeated.Snapshot!.Images.All(i => i.Categories.Contains("另一个分类")), "Exact duplicate handling must use the normal ingest transaction.");
        await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Scan, Folder: accountsRoot, Account: account.Name, Kind: "chat"), false);
        Require(service.KeyReads == 1, "A scope change must reuse only this account's validated session key.");
        var scannedSecond = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Scan, Folder: accountsRoot, Account: second.Name), false);
        Require(scannedSecond.Result.Count == 2 && service.KeyReads == 2, "Accounts must not share the decryption key.");
        var isolated = new Account(Path.Combine(output, "isolated", "redirected", "wxid_fixture_one_g7kz"));
        keys[isolated.Path] = EmoticonCache.DeriveKey(3456789012, "wxid_fixture_one");
        Write(isolated, "business/emoticon/Persist/12/" + nativeId, other);
        string isolatedSource = Path.Combine(isolated.Path, "business", "emoticon", "Persist", "12", nativeId);
        byte[] isolatedBefore = File.ReadAllBytes(isolatedSource);
        var isolatedFiles = WeChatNativeDragSource.Resolve(nativeSnapshot with { SourceAccount = "filehelper" }, [account, second], [isolated]);
        int readsBeforeIsolated = service.DropFileReads;
        var isolatedDrop = await commands.Run(new WeChatDropImport(Category: "多开独立目录", Files: isolatedFiles), true);
        Require(isolatedDrop.Result is { Count: 1, Failed: 0 } && service.KeyReads == 3 &&
            service.DropFileReads == readsBeforeIsolated + 1 && isolatedDrop.Snapshot!.Images.Any(image => image.Categories.Contains("多开独立目录")) &&
            isolatedBefore.SequenceEqual(File.ReadAllBytes(isolatedSource)),
            "An isolated account with the same name must import with its own path/key even when global discovery cannot see it.");
        foreach (var file in hashes) Require(File.ReadAllBytes(file.Key).SequenceEqual(file.Value), "A scan/import modified WeChat source data.");
        await CategoryDrops(repo, output);
        await Bridge(repo, output);
        await ImportFeedback(repo, output);
        Console.WriteLine("WeChat tests passed: native 47 and 49/8 parsing, exact account/resource resolution, one-file imports without cache scanning, discovery, two-account AES, container splitting, previews, export formats, cleaning, deduplication, category drops, native OLE forwarding and shared single/batch/queued import feedback.");

        void Write(Account who, string relative, byte[] content)
        {
            string path = Path.Combine(who.Path, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var aes = Aes.Create(); aes.Key = keys[who.Path]; aes.IV = keys[who.Path];
            using var encrypt = aes.CreateEncryptor();
            File.WriteAllBytes(path, encrypt.TransformFinalBlock(content, 0, content.Length));
        }
    }

    private static async Task ImportFeedback(string repo, string output)
    {
        string data = Path.Combine(output, "import-feedback");
        var commands = new LibraryCommands(repo, data);
        var window = new MainWindow(await LibrarySnapshot.ReadAsync(data), true, commands);
        window.Show(); window.UpdateLayout();
        int progressShown = 0;
        var diagnostics = new List<string>();
        window.WeChatOleDiagnostics = diagnostics.Add;
        window.ActivityProgress.IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) progressShown++; };
        try
        {
            byte[] bytes = Png(1500, 1000);
            string source = Path.Combine(output, "feedback-source.png");
            File.WriteAllBytes(source, bytes);
            var ordinaryImport = window.ImportFiles([source], "普通分类");
            Require(window.ActivityProgress.Visibility == Visibility.Visible && window.ActivityProgress.Heading.Text == "正在导入",
                "Ordinary single imports must immediately announce work through shared progress.");
            await ordinaryImport;
            var success = Notice();
            Require(success == ("导入完成", "成功添加了 1 个表情包", "✓", true), "Ordinary import success feedback changed.");
            await window.ImportFiles([source], "普通分类");
            var duplicate = Notice();
            Require(duplicate == ("导入完成", "该图片已存在，已跳过保存", "✓", false), "Ordinary duplicate feedback changed.");

            byte[] other = Png(900, 1200, true);
            window.GalleryNotice.Dismiss();
            var wechatImport = window.ImportWeChatFiles([new("first.png", Bytes: other)], "微信分类");
            Require(window.ActivityProgress.Visibility == Visibility.Visible && window.ActivityProgress.Heading.Text == "正在导入",
                "WeChat single imports must announce work through the same progress component.");
            await wechatImport;
            Require(Notice() == success, "WeChat success must use the same notice and animation as an ordinary import.");
            window.GalleryNotice.Dismiss();
            await window.ImportWeChatFiles([new("duplicate.png", Bytes: other)], "微信分类");
            Require(Notice() == duplicate, "WeChat duplicates must use the same notice as an ordinary import.");

            var first = window.ImportWeChatFiles([new("queued.png", Bytes: bytes)], "排队分类");
            var second = window.ImportFiles([source], "排队分类");
            var third = window.ImportWeChatFiles([new("queued-again.png", Bytes: other)], "排队分类");
            await Task.WhenAll(first, second, third);
            Require(Notice() == duplicate && progressShown == 7 && !window.HasPendingWrite &&
                window.ActivityProgress.Visibility == Visibility.Collapsed,
                "Every mixed-source queued import must own progress and preserve its terminal feedback.");
            var snapshot = await LibrarySnapshot.ReadAsync(data);
            Require(snapshot.Images.Length == 2 && snapshot.Images.All(image => image.Categories.Contains("排队分类")),
                "Shared import feedback lost deduplication or queued category routing.");
            string broken = Path.Combine(output, "feedback-broken.png");
            File.WriteAllBytes(broken, [1, 2, 3]);
            await window.ImportFiles([broken], "普通分类");
            var failure = Notice();
            await window.ImportWeChatFiles([new("broken.png", Bytes: [1, 2, 3])], "微信分类");
            Require(progressShown == 9 && window.GalleryNotice.Visibility == Visibility.Visible &&
                window.ActivityProgress.Visibility == Visibility.Collapsed,
                "Single failed imports must finish their progress and report a shared warning.");
            var wechatFailure = Notice();
            Require(wechatFailure.Heading == failure.Heading && wechatFailure.Symbol == failure.Symbol &&
                !wechatFailure.Sliding && wechatFailure.Detail.StartsWith("成功导入 0 张，跳过 0 张，失败 1 张。", StringComparison.Ordinal),
                "WeChat failure must use the shared warning summary and include its provider details.");
            Require(diagnostics.Any(message => message.StartsWith("微信导入警告：", StringComparison.Ordinal)) &&
                diagnostics.Any(message => message.Contains("失败 1")),
                "WeChat diagnostics did not record the post-capture import failure.");

            await window.ImportFiles([source, source], "普通分类");
            var batch = Notice();
            int before = progressShown;
            var nativeBatch = window.ImportWeChatFiles([new("a.png", Bytes: bytes), new("b.png", Bytes: bytes)], "微信批量");
            Require(window.ActivityProgress.Visibility == Visibility.Visible, "WeChat batches must use shared import progress.");
            await nativeBatch;
            Require(Notice() == batch && progressShown == before + 1 && window.ActivityProgress.Visibility == Visibility.Collapsed,
                "WeChat batches must count payloads and use the same summary as ordinary batches.");
            await window.ImportWeChatFiles([new("good.png", Bytes: Png(700, 500, true)), new("bad.png", Bytes: [1, 2, 3])], "混合批量");
            Require(window.GalleryNotice.Heading.Text == "部分文件处理失败" &&
                window.GalleryNotice.Detail.Text.Contains("成功导入 1 张，跳过 0 张，失败 1 张。") &&
                window.ActivityProgress.Visibility == Visibility.Collapsed && !window.HasPendingWrite,
                "A mixed WeChat batch must report successful and failed images together.");

            (string Heading, string Detail, string Symbol, bool Sliding) Notice()
            {
                Require(window.GalleryNotice.Visibility == Visibility.Visible && !window.LibraryBusy && window.Root.IsEnabled &&
                    !window.GalleryNotice.IsHitTestVisible, "Import feedback must be visible without blocking the gallery.");
                return (window.GalleryNotice.Heading.Text, window.GalleryNotice.Detail.Text,
                    window.GalleryNotice.Symbol.Text, window.GalleryNotice.NoticeCard.RenderTransform is TranslateTransform);
            }
        }
        finally { window.Close(); }
    }

    private static async Task CategoryDrops(string repo, string output)
    {
        var constructor = typeof(DragEventArgs).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(IDataObject), typeof(DragDropKeyStates), typeof(DragDropEffects), typeof(DependencyObject), typeof(Point)], null)!;
        foreach (bool grid in new[] { false, true })
        {
            string data = Path.Combine(output, "drop-" + grid);
            var commands = new LibraryCommands(repo, data);
            await commands.Run(new CategoryCreation("当前"), true);
            await commands.Run(new CategoryCreation("投放目标"), true);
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
            int calls = 0, captures = 0, identityCaptures = 0; bool allowed = true;
            string? identityForStandard = null;
            using var bridge = new WeChatOleDropBridge(window, () => allowed, (_, _) => true,
                (_, files) => { Require(files is [{ ResourceId: "native-resource" }], "Native OLE bridge discarded the captured current resource."); calls++; return true; },
                () => { captures++; return [new("native.gif", Bytes: Convert.FromBase64String(Animated), ResourceId: "native-resource")]; },
                () => { identityCaptures++; return identityForStandard; }, identity => window.StandardWeChatIdentity = identity);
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
            var imported = new HashSet<string>();
            async Task ForwardStandard(System.Windows.Forms.DataObject payload, bool fromWeChat, int width, int height)
            {
                nint standard = Marshal.GetComInterfaceForObject(payload, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
                var completed = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Changed(LibrarySnapshot snapshot) => completed.TrySetResult(snapshot);
                window.LibraryChanged += Changed;
                try
                {
                    Point screen = window.GalleryPage.PointToScreen(new Point(400, 260));
                    long packed = (long)(uint)(int)screen.X | ((long)(int)screen.Y << 32);
                    allowed = fromWeChat;
                    uint effect = 1;
                    nativeEnter(nativeTarget, standard, 1, packed, ref effect);
                    Require(effect == 1, "Native WPF forwarding rejected a standard DragEnter over the gallery.");
                    nativeOver(nativeTarget, 1, packed, ref effect);
                    nativeDrop(nativeTarget, standard, 0, packed, ref effect);
                    var snapshot = await completed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Require(snapshot.Images.Length == imported.Count + 1, "Native WPF forwarding lost a standard image Drop.");
                    var added = snapshot.Images.Single(i => !imported.Contains(i.Path));
                    using var image = Drawing.Image.FromFile(added.Path);
                    Require(image.Width == width && image.Height == height, "Standard OLE image bypassed ordinary import cleaning.");
                    imported.Add(added.Path);
                    Require(effect == 1 && calls == 1 && captures == 1,
                        "Standard image payloads must not resolve a WeChat account or capture a private resource.");
                }
                finally { window.LibraryChanged -= Changed; Marshal.Release(standard); }
            }
            string realDrop = Path.Combine(output, "native-forwarded.png");
            File.WriteAllBytes(realDrop, Png(1500, 1000));
            await ForwardStandard(new(System.Windows.Forms.DataFormats.FileDrop, new[] { realDrop }), false, 720, 480);

            string wechatDrop = Path.Combine(output, "wechat-standard.png");
            File.WriteAllBytes(wechatDrop, Png(1400, 700, true));
            var file = new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.FileDrop, new[] { wechatDrop });
            file.SetData("WeChatPrivateTest", false, "private metadata alongside a usable file");
            await ForwardStandard(file, true, 720, 360);

            using var bitmap = new Drawing.Bitmap(700, 1400);
            using (var graphics = Drawing.Graphics.FromImage(bitmap)) graphics.Clear(Drawing.Color.LimeGreen);
            var pixels = new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.Bitmap, bitmap);
            pixels.SetData("WeChatPrivateTest", false, "private metadata alongside a usable bitmap");
            await ForwardStandard(pixels, true, 360, 720);

            string originalGif = Path.Combine(output, "standard-original.gif");
            byte[] originalBytes = Convert.FromBase64String(Animated); File.WriteAllBytes(originalGif, originalBytes);
            var seeded = await commands.Run(new ImageImport([originalGif]), true);
            window.AcceptSnapshot(seeded.Snapshot!, null, updateSettings: false);
            int beforeReturn = seeded.Snapshot!.Images.Length, previousIdentityCaptures = identityCaptures;
            identityForStandard = WeChatOriginalMatchTests.Md5(originalBytes);
            string returnedStandardPath = Path.Combine(output, "wechat-transcoded-return.png");
            File.WriteAllBytes(returnedStandardPath, Png(330, 291, true));
            var returned = new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.FileDrop, new[] { returnedStandardPath });
            nint returnedPointer = Marshal.GetComInterfaceForObject(returned, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
            var completedReturn = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Returned(LibrarySnapshot snapshot) => completedReturn.TrySetResult(snapshot);
            window.LibraryChanged += Returned;
            try
            {
                Point screen = window.GalleryPage.PointToScreen(new Point(400, 260));
                long packed = (long)(uint)(int)screen.X | ((long)(int)screen.Y << 32);
                allowed = true; uint effect = 1;
                nativeEnter(nativeTarget, returnedPointer, 1, packed, ref effect);
                nativeDrop(nativeTarget, returnedPointer, 0, packed, ref effect);
                var snapshot = await completedReturn.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Require(snapshot.Images.Length == beforeReturn && effect == 1 && calls == 1 && captures == 1 &&
                    identityCaptures == previousIdentityCaptures + 1 && window.StandardWeChatIdentity is null &&
                    snapshot.Images.Any(item => File.ReadAllBytes(item.Path).SequenceEqual(originalBytes)),
                    "Standard WPF forwarding did not retain and then clear the native identity, or recaptured/decrypted a private payload.");
            }
            finally { window.LibraryChanged -= Returned; Marshal.Release(returnedPointer); identityForStandard = null; }

            var privateOnly = new System.Windows.Forms.DataObject("WeChatPrivateTest", "no standard image");
            pointer = Marshal.GetComInterfaceForObject(privateOnly, typeof(System.Runtime.InteropServices.ComTypes.IDataObject));
            try
            {
                allowed = true;
                uint effect = 1;
                nativeEnter(nativeTarget, pointer, 1, 0, ref effect);
                nativeDrop(nativeTarget, pointer, 0, 0, ref effect);
                Require(effect == 1 && calls == 2 && captures == 2, "Private-only WeChat payload must keep native resource capture.");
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
            var found = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Discover), false);
            var accounts = (found.Result as DiscoveryResult)?.Sources ?? [];
            Require(accounts.Length > 0, "No local WeChat account available.");
            foreach (var account in accounts)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var scanned = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Scan, Folder: found.Result.Destination, Account: account.Key), false);
                Require(scanned.Result.Error is null && scanned.Result.Count > 0, scanned.Result.Error ?? "Empty real scan.");
                var items = ((StickerListResult)scanned.Result).Items;
                var result = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Import, SelectedIds: items.Select(i => i.Id).ToArray(), Category: "微信实测"), true);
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
                var exports = await commands.Run(new CacheCommand(CacheSource.WeChat, CacheOperation.Export, Folder: found.Result.Destination, Items: items,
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
        var files = WeChatNativeDragSource.Resolve(captured!, AccountDiscovery.Find(), WeChatProcessAccounts.Find(processId));
        using var service = new WeChatStickerOperations();
        var commands = new LibraryCommands(repo, Path.Combine(output, "library"), service);
        var result = await commands.Run(new WeChatDropImport(Category: "当前拖拽实测", Files: files), true);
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
            var imported = await commands.Run(new WeChatDropImport(Category: "原生拖拽实样", Files: files), true);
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
