using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Drawing;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SuzuEmojy.Windows.WeChat;

internal sealed class EmoticonCache(string account, byte[] key)
{
    internal string Account { get; } = account;
    internal byte[] ReadBytes(byte[] bytes) => Decrypt(bytes, key);

    internal static string[] FindAccounts()
    {
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Tencent", "xwechat", "config");
        var roots = Directory.Exists(config)
            ? Directory.GetFiles(config, "*.ini").Select(File.ReadAllText)
                .Select(value => Path.Combine(value.Trim('\0', '\r', '\n', ' '), "xwechat_files"))
            : [];
        return roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(Directory.GetDirectories)
            .Where(path => Directory.Exists(Path.Combine(path, "business", "emoticon"))).ToArray();
    }

    internal IEnumerable<string> Files()
    {
        var business = Path.Combine(Account, "business", "emoticon");
        foreach (var sub in new[] { "Persist", "Thumb", "PersistStore", "ThumbStore", "Temp" })
        {
            var directory = Path.Combine(business, sub);
            if (Directory.Exists(directory))
                foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) yield return file;
        }
        var cache = Path.Combine(Account, "cache");
        if (Directory.Exists(cache))
            foreach (var month in Directory.EnumerateDirectories(cache))
            {
                var directory = Path.Combine(month, "Emoticon");
                if (Directory.Exists(directory))
                    foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)) yield return file;
            }
    }

    internal byte[] Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var encrypted = new MemoryStream();
        stream.CopyTo(encrypted);
        using var aes = Aes.Create();
        aes.Key = key;
        return Decrypt(encrypted.ToArray(), key);
    }

    internal static string? Format(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith("wxgf"u8) ? ".wxgf" : ImageBytes.Extension(bytes);

    internal static EmoticonCache Open(string account, Action<string> progress, CancellationToken token = default)
    {
        string folder = Path.GetFileName(account);
        string wxid = System.Text.RegularExpressions.Regex.Replace(folder, "_[0-9a-fA-F]{4}$", "");
        var probePaths = new EmoticonCache(account, []).Files()
            .Where(path => new FileInfo(path).Length is > 0 && new FileInfo(path).Length % 16 == 0)
            .Take(2).ToArray();
        var probes = probePaths.Select(File.ReadAllBytes).ToArray();
        if (probes.Length == 0) throw new InvalidOperationException("账户没有可用于验证的表情缓存");
        var seen = new HashSet<ulong>();
        foreach (var process in Process.GetProcessesByName("Weixin").OrderByDescending(p => p.WorkingSet64))
        {
            using (process)
            {
                var handle = OpenProcess(0x410, false, process.Id);
                if (handle == 0) { progress($"无法只读访问微信进程 {process.Id}，继续检查其他进程"); continue; }
                try
                {
                    progress($"只读检查微信进程 {process.Id}");
                    ulong address = 0;
                    var buffer = new byte[16 * 1024 * 1024 + 24];
                    while (VirtualQueryEx(handle, (nint)address, out var region, (nuint)Marshal.SizeOf<MemoryRegion>()) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        if (region.State == 0x1000 && region.Type == 0x20000 && region.Protect is 0x04 or 0x08 or 0x40)
                        {
                            for (ulong offset = 0; offset < region.Size;)
                            {
                                token.ThrowIfCancellationRequested();
                                var count = (int)Math.Min(16 * 1024 * 1024UL, region.Size - offset);
                                ReadProcessMemory(handle, (nint)(region.Base + offset), buffer, (nuint)count, out var read);
                                var found = FindKey(buffer.AsSpan(0, (int)read), wxid, probes, seen);
                                if (found is not null)
                                {
                                    progress($"表情密钥已通过 {probes.Length} 个真实文件的完整解密验证（不保存密钥）");
                                    return new EmoticonCache(account, found);
                                }
                                offset += (ulong)Math.Max(1, count - 24);
                            }
                        }
                        var next = region.Base + region.Size;
                        if (next <= address) break;
                        address = next;
                    }
                }
                finally { CloseHandle(handle); }
            }
        }
        throw new InvalidOperationException("未找到与当前表情缓存匹配的密钥，请保持对应微信账户登录");
    }

    internal static byte[] DeriveKey(ulong seed, string wxid)
    {
        using var md5 = MD5.Create();
        return md5.ComputeHash(Encoding.UTF8.GetBytes($"{seed}{wxid}EMOTICON"));
    }

    internal static byte[] Decrypt(byte[] bytes, byte[] key, PaddingMode padding = PaddingMode.PKCS7)
    {
        using var aes = Aes.Create();
        aes.Key = key; aes.IV = key; aes.Mode = CipherMode.CBC; aes.Padding = padding;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(bytes, 0, bytes.Length);
    }

    private static byte[]? FindKey(ReadOnlySpan<byte> memory, string wxid, byte[][] probes, HashSet<ulong> seen)
    {
        for (int i = 0; i < memory.Length; i++)
        {
            if (memory[i] is < 48 or > 57) continue;
            int start = i;
            ulong value = 0;
            while (i < memory.Length && memory[i] is >= 48 and <= 57)
            {
                if (i - start < 12) value = value * 10 + (uint)(memory[i] - 48);
                i++;
            }
            if (i - start is < 8 or > 12 || value is <= 100000000 or >= 4000000000 || !seen.Add(value)) continue;
            var candidate = DeriveKey(value, wxid);
            using var aes = Aes.Create();
            aes.Key = candidate;
            var first = Decrypt(probes[0].Take(16).ToArray(), candidate, PaddingMode.None);
            if (Format(first) is null) continue;
            try
            {
                if (probes.All(probe => Format(Decrypt(probe, candidate)) is not null)) return candidate;
            }
            catch (CryptographicException) { }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRegion
    {
        internal ulong Base, AllocationBase;
        internal uint AllocationProtect, Alignment1;
        internal ulong Size;
        internal uint State, Protect, Type, Alignment2;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] private static extern nuint VirtualQueryEx(nint process, nint address, out MemoryRegion info, nuint length);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(nint process, nint address, [Out] byte[] buffer, nuint count, out nuint read);
}
