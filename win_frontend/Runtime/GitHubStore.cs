using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SuzuEmojy.Windows;

// One bare repository per transfer. Never check out remote paths or save credentials in Git config.
internal sealed class GitHubStore : ICloudStore
{
    internal const string Branch = "refs/heads/suzu-sync-v1";
    private readonly string url;
    private readonly string? authorization;
    private readonly IProgress<CloudProgress>? progress;
    private readonly Dictionary<string, string> tree = new();
    private string repo = "";
    private string? head;
    public string Peer { get; }

    internal GitHubStore(string owner, long repoId, string accessToken, IProgress<CloudProgress>? progress = null)
    {
        this.progress = progress;
        url = "https://github.com/" + owner + "/SuzuEmojy-Library.git";
        authorization = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + accessToken));
        Peer = CloudSync.Peer("github:" + repoId);
    }

    // Integration tests only use disposable local origins.
    internal GitHubStore(DirectoryInfo origin)
    {
        url = new Uri(origin.FullName).AbsoluteUri;
        Peer = CloudSync.Peer(url);
    }

    private static string Executable()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "git", "git.exe");
        if (File.Exists(bundled)) return bundled;
        foreach (var path in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            if (!Path.IsPathRooted(path)) continue;
            var exe = Path.Combine(path, "git.exe");
            if (File.Exists(exe)) return exe;
        }
        throw new IOException("未找到 Git，请安装 Git for Windows 后重试。");
    }

    private ProcessStartInfo Start(string dir, string command)
    {
        var exe = Executable();
        var info = new ProcessStartInfo(exe, "-c user.name=SuzuEmojy -c user.email=sync@users.noreply.github.com " +
            "-c credential.helper= -c http.followRedirects=false -c http.sslBackend=schannel -c http.version=HTTP/1.1 " +
            "-c gc.auto=0 -c http.lowSpeedLimit=1 -c http.lowSpeedTime=120 " + command)
        {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
#if NETFRAMEWORK
        // Framework flushes the console encoding's BOM into the pipe before we can access BaseStream.
        if (Console.InputEncoding.CodePage == 65001 && Console.InputEncoding.GetPreamble().Length != 0)
            Console.InputEncoding = new UTF8Encoding(false);
#else
        info.StandardInputEncoding = new UTF8Encoding(false);
#endif
        var env = info.EnvironmentVariables;
        foreach (var key in env.Keys.Cast<string>().ToArray())
            if (key != null && key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)) env.Remove(key);
        env["GIT_CONFIG_GLOBAL"] = "NUL";
        env["LC_ALL"] = "C";
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_TERMINAL_PROMPT"] = "0";
        var bin = Path.GetDirectoryName(exe)!;
        if (File.Exists(Path.Combine(bin, "git-remote-https.exe")))
        {
            env["GIT_EXEC_PATH"] = bin;
            env["PATH"] = bin + ";" + Environment.SystemDirectory;
        }
        if (authorization != null)
        {
            env["GIT_CONFIG_COUNT"] = "1";
            env["GIT_CONFIG_KEY_0"] = "http." + url + ".extraHeader";
            env["GIT_CONFIG_VALUE_0"] = authorization;
            var target = new Uri(url);
            var proxy = WebRequest.DefaultWebProxy?.GetProxy(target);
            if (proxy != null && proxy != target) env["HTTPS_PROXY"] = proxy.AbsoluteUri;
        }
        return info;
    }

    private string Git(string command, CancellationToken token, string? input = null, string? directory = null,
        Action<Stream>? output = null)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(Start(directory ?? repo, command))!;
        using var cancel = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
        });
        var errors = Errors(process.StandardError);
        var writer = Task.Run(() =>
        {
            using var pipe = process.StandardInput.BaseStream;
            if (input != null)
            {
                var bytes = Encoding.UTF8.GetBytes(input);
                pipe.Write(bytes, 0, bytes.Length);
            }
        });
        try
        {
            var result = "";
            if (output == null) result = process.StandardOutput.ReadToEnd().Trim();
            else output(process.StandardOutput.BaseStream);
            process.WaitForExit();
            token.ThrowIfCancellationRequested();
            var error = errors.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw new IOException(error.Contains("stale info") || error.Contains("non-fast-forward")
                    ? "其他设备已更新云图库，请重新同步。" : "GitHub 传输失败，请检查网络和仓库权限后重试。");
            writer.GetAwaiter().GetResult();
            return result;
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    private async Task<string> Errors(StreamReader reader)
    {
        var error = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
        {
            if (line.StartsWith("Writing objects:", StringComparison.Ordinal))
            {
                var match = Regex.Match(line, @"(\d+)%");
                if (match.Success) progress?.Report(new("正在上传到 GitHub", int.Parse(match.Groups[1].Value), 100));
            }
            else if (error.Length < 4096) error.AppendLine(line);
        }
        return error.ToString();
    }

    private void Init(string path, CancellationToken token)
    {
        Directory.CreateDirectory(path);
        Git("init --bare --quiet --template=", token, directory: path);
        Git("remote add origin \"" + url + "\"", token, directory: path);
    }

    private bool ReadTree(string scratch, CancellationToken token)
    {
        repo = Path.Combine(scratch, "meta");
        Init(repo, token);
        var refs = Git("ls-remote --heads origin", token);
        if (refs.Length == 0) return false;
        if (!refs.Split('\n').Any(r => r.TrimEnd().EndsWith("\t" + Branch, StringComparison.Ordinal)))
            throw new IOException("同名仓库已有其他内容，未找到云图库。");
        Git("fetch --depth=1 --no-tags --filter=blob:none origin " + Branch, token);
        head = Git("rev-parse FETCH_HEAD", token);
        foreach (var line in Git("ls-tree -r FETCH_HEAD", token).Split('\n'))
        {
            var parts = line.TrimEnd('\r').Split('\t');
            if (parts.Length != 2 || !parts[0].StartsWith("100644 blob ", StringComparison.Ordinal))
                throw new IOException("云图库包含无法识别的文件。");
            tree.Add(parts[1], parts[0].Split(' ')[2]);
        }
        if (!tree.Remove(CloudManifest.Path)) throw new IOException("未找到云图库清单。");
        return true;
    }

    public CloudManifest? Read(string scratch, CancellationToken token)
    {
        if (!ReadTree(scratch, token)) return null;
        using var bytes = new MemoryStream();
        Git("show FETCH_HEAD:" + CloudManifest.Path, token, output: stream => stream.CopyTo(bytes));
        var doc = CloudManifest.Parse(bytes.ToArray());
        if (!doc.Paths().SetEquals(tree.Keys)) throw new IOException("云图库文件与清单不一致。");
        return doc;
    }

    public void ClearCloud(string scratch, CloudManifest marker, IProgress<CloudProgress>? progress, CancellationToken token)
    {
        if (!ReadTree(scratch, token)) return;
        if (tree.Keys.Any(path => !Regex.IsMatch(path,
            @"\Adata/(images|category_icons)/[a-f0-9]{2}/[a-f0-9]{64}\.(png|gif|jpg|jpeg|webp|bmp)\z")))
            throw new IOException("图库分支中存在其他文件，未清空。");
        Commit(marker, token, reset: true);
    }

    public void Download(IEnumerable<string> paths, Action<string, Stream> receive, CancellationToken token)
    {
        var batch = Path.Combine(repo, "batch");
        var all = paths.ToArray();
        for (int i = 0; i < all.Length; i += 64)
        {
            Init(batch, token);
            var group = all.Skip(i).Take(64).ToArray();
            string ids = string.Join("\n", group.Select(p => tree[p])) + "\n";
            Git("fetch --no-tags --no-write-fetch-head --stdin origin", token, ids, batch);
            Git("cat-file --batch", token, ids, batch, stream =>
            {
                using var input = new BufferedStream(stream, 65536);
                foreach (var path in group)
                {
                    var header = new StringBuilder();
                    int c;
                    while ((c = input.ReadByte()) != '\n' && c >= 0) header.Append((char)c);
                    var fields = header.ToString().Split(' ');
                    if (fields.Length != 3 || fields[1] != "blob" || fields[0] != tree[path])
                        throw new IOException("云图库缺少图片。");
                    using var blob = new Blob(input, long.Parse(fields[2]));
                    receive(path, blob);
                    if (blob.Position != blob.Length || input.ReadByte() != '\n') throw new EndOfStreamException();
                }
            });
            CloudSync.Clear(batch);
        }
    }

    private sealed class Blob(Stream source, long size) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => size;
        private long read;
        public override long Position { get => read; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (read == size) return 0;
            int n = source.Read(buffer, offset, (int)Math.Min(count, size - read));
            read += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public void Publish(CloudManifest doc, Dictionary<string, string> additions, CancellationToken token)
    {
        var added = additions.ToArray();
        for (int offset = 0; offset < added.Length; offset += 64)
        {
            var group = added.Skip(offset).Take(64).ToArray();
            var names = string.Join("\n", group.Select(p => Path.GetFullPath(p.Value).Replace('\\', '/'))) + "\n";
            var ids = Git("hash-object -w --no-filters --stdin-paths", token, names).Split('\n');
            for (int i = 0; i < group.Length; i++)
            {
                using var source = File.OpenRead(group[i].Value);
                if (LanSyncHost.Hex(LanSyncHost.HashFile(source, token)) != Path.GetFileNameWithoutExtension(group[i].Key))
                    throw new IOException("图片在同步期间被修改，请重试。");
                tree[group[i].Key] = ids[i].Trim();
            }
            progress?.Report(new("正在打包图片", offset + group.Length, added.Length));
        }
        Commit(doc, token, reset: false);
    }

    private void Commit(CloudManifest doc, CancellationToken token, bool reset)
    {
        tree[CloudManifest.Path] = Git("hash-object -w --stdin", token, JsonSerializer.Serialize(doc, CloudManifest.Json));
        var index = new StringBuilder();
        foreach (var path in doc.Paths().Append(CloudManifest.Path).OrderBy(p => p, StringComparer.Ordinal))
            index.Append("100644 ").Append(tree[path]).Append('\t').Append(path).Append('\n');
        Git("read-tree --empty", token);
        Git("update-index --index-info", token, index.ToString());
        string root = Git("write-tree --missing-ok", token);
        string commit = Git("commit-tree " + root + (reset || head == null ? "" : " -p " + head) + " -m " + doc.Revision, token);
        progress?.Report(new(reset ? "正在清空云端图库…" : "正在上传到 GitHub…"));
        Git($"push --progress --force-with-lease={Branch}:{head} origin {commit}:{Branch}", token);
    }

    public void Dispose() { }
}
