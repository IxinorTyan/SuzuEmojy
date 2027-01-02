using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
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
            var token = CancellationToken.None;
            void Sync(string data) => CloudSync.Run(data, new GitHubStore(origin), null, token);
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
            Sync(a);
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
            Sync(a);
            var first = Capture(a);
            if (first.Library.Resources.Length != 2 || first.Library.Categories.Single().Icon?.Type != "image" ||
                Capture(b).Library.Categories.Single().Id != first.Library.Categories.Single().Id)
                throw new Exception("Merging two nonempty galleries lost a resource or group binding");
            string Png(string dir) => Directory.GetFiles(Path.Combine(dir, "images"), "*.png").Single();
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
        }
        finally { CloudSync.Clear(root.FullName); }
    }
}
