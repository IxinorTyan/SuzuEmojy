using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace SuzuEmojy.Windows;

internal sealed record S3Login(string Endpoint, string Region, string Bucket, string AccessKey, string SecretKey)
{
    public override string ToString() => $"{new Uri(Endpoint).Host} / {Bucket}";
}

internal sealed record CloudAccount(GitHubLogin? GitHub, S3Login? S3, int Hours = 0, long LastSync = 0,
    CloudRecent? Recent = null)
{
    internal bool Due(long now) => Hours is 2 or 24 && LastSync > 0 && now - LastSync >= Hours * 3600L;
}

// Isolate each library's connection even when several installations share a Windows account.
internal sealed class CloudCredentials
{
    private readonly string path;
    private readonly byte[] scope;
    internal bool Exists => File.Exists(path);
    internal string Images { get; }

    internal CloudCredentials(string library)
    {
        Images = Path.Combine(library, "images");
        using var hash = SHA256.Create();
        scope = hash.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(library).TrimEnd('\\').ToUpperInvariant()));
        path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SuzuEmojy", "Cloud", BitConverter.ToString(scope).Replace("-", "") + ".dpapi");
    }

    internal CloudAccount? Read()
    {
        if (!File.Exists(path)) return null;
        byte[] bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), scope, DataProtectionScope.CurrentUser);
        return JsonSerializer.Deserialize<CloudAccount>(bytes);
    }

    internal void Save(CloudAccount login)
    {
        byte[] bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(login), scope, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            RuntimePrimitives.CommitFile(temp, path, overwrite: true, CancellationToken.None);
        }
        finally { RuntimePrimitives.DiscardTemporaryFile(temp); }
    }

    internal void Disconnect() => File.Delete(path);
}
