using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SuzuEmojy.Windows;

internal static class CloudSyncTests
{
    internal static void Run(string output)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "cloud-" + Guid.NewGuid().ToString("N")));
        try
        {
            var origin = root.CreateSubdirectory("origin.git");
            void Git(string args)
            {
                using var p = Process.Start(new ProcessStartInfo("git.exe", args)
                    { WorkingDirectory = origin.FullName, UseShellExecute = false, CreateNoWindow = true })!;
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception("Could not prepare local Git origin");
            }
            Git("init --bare -q");
            Git("config uploadpack.allowFilter true");
            Git("config uploadpack.allowReachableSHA1InWant true");
            var a = root.CreateSubdirectory("A").FullName;
            var b = root.CreateSubdirectory("B").FullName;
            CheckSchedule(a);
            var token = CancellationToken.None;
            var automatic = new CloudAction(Automatic: true);
            var scheduler = new LibraryCommandScheduler();
            CloudResult Sync(string data, CloudAction? action = null) =>
                CloudSync.Run(data, new GitHubStore(origin), null, token, action, scheduler);
            var peer = new GitHubStore(origin).Peer;
            LanSyncWindowsLibrary.Capture Capture(string data)
            {
                var gallery = new LanSyncWindowsLibrary(data);
                return gallery.Read(gallery.Device(token), peer, token);
            }
            void Seed(string dir, string name, string image)
            {
                var folder = Directory.CreateDirectory(Path.Combine(dir, "images"));
                File.WriteAllBytes(Path.Combine(folder.FullName, name), Convert.FromBase64String(image));
                File.WriteAllText(Path.Combine(dir, "categories.json"), "{\"收藏\":[\"" + name + "\"]}");
            }
            Seed(a, "emoji.png", NativeIdentityTests.Rgba);
            Seed(b, "另一张.gif", "R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
            File.WriteAllText(Path.Combine(a, "category_icons.json"), "{\"收藏\":\"emoji.png\"}");
            var broken = Path.Combine(a, "images", "broken.gif");
            File.WriteAllBytes(broken, "GIF89a"u8.ToArray());
            try { Sync(a, automatic); throw new Exception("Unconfirmed automatic upload"); }
            catch (CloudConflictException) { }
            var upload = Sync(a);
            if (!upload.Message.Contains("跳过 1") || !File.Exists(broken)) throw new Exception("Broken GIF blocked first upload");
            if (upload.Recent is not { Uploaded: 1, Downloaded: 0, UploadFiles: ["emoji.png"] })
                throw new Exception("Upload summary included skipped file or category icon");
            // Commit the Git push, then abort the local transaction. Retrying must reuse that publication.
            using (var db = WindowsSqlite.OpenForWrite(Path.Combine(b, "features.db")))
            {
                db.Execute("CREATE TABLE lan_sync_state (key TEXT PRIMARY KEY, value TEXT NOT NULL)", token);
                db.Execute("CREATE TRIGGER fail_apply BEFORE INSERT ON lan_sync_state WHEN NEW.key LIKE 'revision:%' " +
                    "BEGIN SELECT RAISE(ABORT, 'sync interruption'); END", token);
            }
            try { Sync(b); throw new Exception("Expected the local transaction to abort"); }
            catch (LibrarySqliteException e) when (e.Message.Contains("sync interruption")) { }
            if (Capture(b).Library.Resources.Length != 1) throw new Exception("Failed transaction changed the library");
            using (var db = WindowsSqlite.OpenForWrite(Path.Combine(b, "features.db")))
                db.Execute("DROP TRIGGER fail_apply", token);
            var branch = Path.Combine(origin.FullName, GitHubStore.Branch.Replace('/', Path.DirectorySeparatorChar));
            string published = File.ReadAllText(branch);
            Sync(b);
            if (File.ReadAllText(branch) != published) throw new Exception("Recovery repeated the push");
            var download = Sync(a, automatic).Recent;
            if (download is not { Uploaded: 0, Downloaded: 1, DownloadFiles.Length: 1 } ||
                !File.Exists(Path.Combine(a, "images", download.DownloadFiles[0])))
                throw new Exception("Missing local preview for downloaded GIF");
            var first = Capture(a);
            if (first.Library.Resources.Length != 2 || first.Library.Categories.Single().Icon?.Type != "image" ||
                Capture(b).Library.Categories.Single().Id != first.Library.Categories.Single().Id)
                throw new Exception("Merging two nonempty galleries lost a resource or group binding");
            string Png(string dir) => Directory.GetFiles(Path.Combine(dir, "images"), "*.png").Single();
            var gif = Directory.GetFiles(b + "/images", "*.gif").Single();
            var original = File.ReadAllBytes(gif);
            File.WriteAllBytes(gif, original.Take(20).ToArray());
            LibraryEdits.Run(b, new KeywordEdit([Png(b)], KeywordChange.Add, "B"), token);
            var skipped = Sync(b);
            if (skipped.Recent != null || !skipped.Message.Contains("跳过 1") || File.ReadAllBytes(gif).Length != 20)
                throw new Exception("Local corrupt image was replaced or deleted");
            Sync(a);
            if (Capture(a).Library.Resources.Length != 2) throw new Exception("A corrupt file deleted a remote image");
            var otherGif = Directory.GetFiles(Path.Combine(a, "images"), "*.gif").Single(f => Path.GetFileName(f) != "broken.gif");
            LibraryEdits.Run(a, new KeywordEdit([otherGif], KeywordChange.Add, "edited"), token);
            Sync(a);
            Sync(b);
            Sync(b);
            File.WriteAllBytes(gif, original);
            Sync(b);
            if (!Capture(b).Library.Resources.Single(x => x.Key.StartsWith("f:")).Keywords.Contains("edited"))
                throw new Exception("Repair lost a remote edit");
            foreach (var dir in new[] { a, b })
                LibraryEdits.Run(dir, new KeywordEdit([Png(dir)], KeywordChange.Add, Path.GetFileName(dir)), token);
            Sync(a);
            Sync(b);
            Sync(a);
            var row = Capture(a).Library.Resources.Single(x => x.Key.StartsWith("p:"));
            if (!row.Keywords.SequenceEqual(new[] { "A", "B" })) throw new Exception("Offline keyword loss");
            LibraryEdits.Run(a, new KeywordEdit([Png(a)], KeywordChange.Add, "edit"), token);
            File.Delete(Png(b));
            Sync(b);
            try { Sync(a); throw new Exception("Delete/edit conflict ignored"); }
            catch (IOException e) when (e.Message.Contains("暂停同步")) { }
            if (!File.Exists(Png(a))) throw new Exception("Conflict deleted edited local file");
            Sync(b, CloudAction.Clear);
            var check = root.CreateSubdirectory("check");
            var marker = new GitHubStore(origin).Read(check.FullName, token)!;
            if (marker.Version != 2 || marker.Paths().Count != 0 || marker.Parent != null || marker.Generation == null)
                throw new Exception("Reset did not empty the branch");
            try { Sync(a, automatic); throw new Exception("Automatic sync after reset"); }
            catch (CloudResetException) { }
            if (!File.Exists(Png(a)) || !File.Exists(broken)) throw new Exception("Reset deleted a local file");
            Sync(a, new CloudAction(marker.Generation));
            try { Sync(b); throw new Exception("Stale device bypassed reset"); }
            catch (CloudResetException) { }
            Sync(b, new CloudAction(marker.Generation));
            Sync(b);
            if (!File.Exists(Png(b))) throw new Exception("Reconnection did not merge");
            // Both devices go offline with the same PNG and GIF. Each removes a different
            // sticker, and A also adds a new one. Neither full library should win.
            File.Delete(otherGif);
            var incoming = Path.Combine(a, "images", "new.gif");
            File.WriteAllBytes(incoming, Convert.FromBase64String("R0lGODdhAgACAIEAAP8AAAAAAAAAAAAAACwAAAAAAgACAAAIBgABCAQQEAA7"));
            File.Delete(Png(b));
            if (Sync(a).Recent is not { Uploaded: 1, RemovedCloud: 1, RemovedLocal: 0 } ||
                Sync(b, automatic).Recent is not { Downloaded: 1, RemovedCloud: 1, RemovedLocal: 1 } ||
                Sync(a).Recent is not { RemovedCloud: 0, RemovedLocal: 1 } || Sync(b).Recent != null)
                throw new Exception("Independent offline changes counted in the wrong direction");
            var survivor = Capture(a).Library.Resources.Single().Key;
            if (Capture(b).Library.Resources.Single().Key != survivor || !File.Exists(incoming))
                throw new Exception("Independent deletions resurrected a sticker or lost the new one");
            CheckBucketReset();
        }
        finally { CloudSync.Clear(root.FullName); }
    }

    private static void CheckSchedule(string path)
    {
        var vault = new CloudCredentials(path);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var session = new CloudAccount(null, new S3Login("https://storage.example", "auto", "test", "id", "secret"));
        if ((session with { Hours = 2 }).Due(now) || (session with { LastSync = 1 }).Due(now))
            throw new Exception("Scheduling without consent or first sync");
        foreach (var hours in new[] { 2, 24 })
        {
            var configured = session with { Hours = hours, LastSync = now - 3600 * hours };
            if (configured.Due(now - 1) || !configured.Due(now)) throw new Exception("Wrong sync interval");
        }
        try
        {
            vault.Save(session with { Hours = 2, LastSync = now - 7300,
                Recent = new(now - 7300, 1, 0, 0, 0, ["example.png"], []) });
            var snapshot = LibrarySnapshotReader.Read(path, CancellationToken.None);
            var owner = new MainWindow(snapshot, offscreen: true);
            int calls = 0;
            var panel = new CloudSyncDialog(owner, snapshot, vault, (connect, action, progress, token) =>
            {
                if (!action.Automatic || action.Clearing) throw new Exception("Unexpected action");
                calls++;
                return Task.FromResult(new CloudResult("图库已是最新。"));
            }, (_, _) => { });
            panel.RunIfDue();
            panel.RunIfDue();
            if (calls != 1 || vault.Read()!.LastSync < now) throw new Exception("Missed or duplicated silent sync");
            if (vault.Read()!.Recent?.Time != now - 7300) throw new Exception("Empty sync replaced recent changes");
            if (Environment.GetEnvironmentVariable("SUZU_PANEL_TEST") == "1")
            {
                owner.Left = -12000;
                owner.Top = -12000;
                owner.ShowInTaskbar = false;
                owner.ShowActivated = false;
                owner.Show();
                var waiting = new TaskCompletionSource<CloudResult>();
                CancellationToken request = default;
                int count = 0;
                var ui = new CloudSyncDialog(owner, snapshot, vault, (_, action, _, token) =>
                {
                    count++;
                    request = token;
                    return waiting.Task;
                }, (_, _) => { });
                ui.Show(true, snapshot);
                var child = owner.OwnedWindows.Cast<System.Windows.Window>().Single();
                child.Close();
                if (!ui.Running || request.IsCancellationRequested || child.IsVisible) throw new Exception("Did not minimize sync");
                ui.Show(true, snapshot);
                if (!child.IsVisible || count != 1) throw new Exception("Double sync from quick action");
                waiting.SetResult(new("图库已是最新。"));
                ui.Stop();
                child.Close();
            }
            panel.Stop();
            owner.Close();
            using var http = new HttpClient(new Bucket());
            var expired = new GitHubLogin("test", 1, 2, "", "", 0, 0);
            try
            {
                new GitHubSignIn(http).Connect(expired, _ => throw new Exception("Interactive prompt"),
                    (_, _) => throw new Exception("Installation prompt"), _ => { }, CancellationToken.None,
                    interactive: false).GetAwaiter().GetResult();
                throw new Exception("Expired credentials accepted");
            }
            catch (GitHubSignIn.LoginRequired) { }
        }
        finally { vault.Disconnect(); }
    }

    private static void CheckBucketReset()
    {
        var bucket = new Bucket();
        using var store = new CloudS3Store("https://storage.example", "auto", "gallery", "test", "test", bucket);
        var id = Guid.NewGuid().ToString("N");
        var marker = new CloudManifest(2, id, null, SyncLibrary.Empty, new(), new(), id);
        void Clear() => store.ClearCloud("", marker, null, CancellationToken.None);
        try { Clear(); throw new Exception("Interrupted cleanup unexpectedly succeeded"); }
        catch (IOException e) when (e.Message.Contains("503")) { }
        try { store.Read("", CancellationToken.None); throw new Exception("Read a partially cleared library"); }
        catch (IOException e) when (e.Message.Contains("清空尚未完成")) { }
        Clear();
        if (store.Read("", CancellationToken.None)?.Generation != id || bucket.Removed != 2)
            throw new Exception("Bucket reset did not delete both pages");
    }

    private sealed class Bucket : HttpMessageHandler
    {
        private const string Prefix = "suzuemojy/v1/";
        private const string Manifest = "/gallery/" + Prefix + CloudManifest.Path;
        private readonly string first = Prefix + "data/images/aa/" + new string('a', 64) + ".gif";
        private readonly string last = Prefix + new string('f', 32) + "/data/category_icons/bb/" + new string('b', 64) + ".png";
        private bool interrupt = true;
        private byte[] body = [];
        private int version;
        public int Removed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            string Tag() => $"\"v{version}\"";
            if (url.AbsolutePath == Manifest)
            {
                if (request.Method == HttpMethod.Put)
                {
                    if (request.Headers.IfMatch.Single().Tag != Tag()) throw new Exception("Missing version check");
                    body = await request.Content!.ReadAsByteArrayAsync();
                    version++;
                }
                response.Headers.ETag = new(Tag());
                response.Content = new ByteArrayContent(body);
            }
            else if (request.Method == HttpMethod.Get && url.AbsolutePath == "/gallery/")
            {
                bool next = url.Query.Contains("continuation-token=page%2B2%3D");
                string key = next ? last : Removed == 0 ? first : Prefix + "notes.txt";
                string cursor = next ? "" : "<NextContinuationToken>page+2=</NextContinuationToken>";
                response.Content = new StringContent($"<ListBucketResult><IsTruncated>{(next ? "false" : "true")}</IsTruncated>" +
                    $"<Contents><Key>{key}</Key></Contents><Contents><Key>{Prefix}data/images/private.png</Key></Contents>{cursor}</ListBucketResult>");
            }
            else if (request.Method == HttpMethod.Delete && url.AbsolutePath == "/gallery/" + (Removed == 0 ? first : last))
            {
                using var json = JsonDocument.Parse(body);
                if (!json.RootElement.GetProperty("clearing").GetBoolean()) throw new Exception("Missing clear marker");
                if (Removed == 1 && interrupt) { interrupt = false; response.StatusCode = HttpStatusCode.ServiceUnavailable; }
                else Removed++;
            }
            else throw new Exception("Unexpected request to " + url);
            return response;
        }
    }
}
