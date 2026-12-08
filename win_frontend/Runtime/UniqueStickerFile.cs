using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace SuzuEmojy.Windows;

internal static class UniqueStickerFile
{
    // A failed write must not expose a truncated sticker or replace an existing file.
    internal static string Write(string directory, string name, Action<Stream> write, CancellationToken token)
    {
        if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("无效的文件名");
        var staged = Path.Combine(directory, $".suzu-{Guid.NewGuid():N}.tmp");
        try
        {
            token.ThrowIfCancellationRequested();
            using (var output = File.Open(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None)) write(output);
            return Publish(staged, directory, name, token);
        }
        finally { RuntimePrimitives.DiscardTemporaryFile(staged); }
    }

    internal static string Publish(string staged, string directory, string name, CancellationToken token)
    {
        for (int i = 0; i < 10_000; i++)
        {
            string candidate = i == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)}_{i}{Path.GetExtension(name)}";
            var path = Path.Combine(directory, candidate);
            if (!Directory.Exists(path) && RuntimePrimitives.CommitFile(staged, path, overwrite: false, token)) return path;
        }
        throw new IOException("文件重名过多");
    }

    internal static string PackageStem(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = new string(value.Select(c => char.IsControl(c) || invalid.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        if (name.Length == 0) return "package";
        return Regex.IsMatch(name.Split('.')[0].TrimEnd(' '),
            @"\A(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? "_" + name : name;
    }

    internal static void Copy(Stream source, Stream output, CancellationToken token)
    {
        var bytes = new byte[128 * 1024];
        for (int n; (n = source.Read(bytes, 0, bytes.Length)) > 0;)
        {
            token.ThrowIfCancellationRequested();
            output.Write(bytes, 0, n);
        }
    }
}
