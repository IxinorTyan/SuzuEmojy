using System;
using System.IO;
using System.Security.Cryptography;

namespace SuzuEmojy.Windows.WeChat;

internal static class NativeDragPlatform
{
    internal static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");
    internal static byte[] Sha256(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(bytes);
    }
    internal static bool IsPathFullyQualified(string path) => path.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathRooted(path) &&
        !string.IsNullOrEmpty(Path.GetPathRoot(path)) && Path.GetPathRoot(path)!.Length > 1 &&
        !Path.GetPathRoot(path)!.EndsWith(":", StringComparison.Ordinal);
}
