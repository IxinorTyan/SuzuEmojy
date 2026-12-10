using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SuzuEmojy.Windows.WeChat;

// Inspect only file-handle paths owned by the drag's process. No files are read,
// no handles in WeChat are closed, and no process-wide handle table is queried.
internal static class WeChatProcessAccounts
{
    internal static Account[] Find(int processId, CancellationToken token = default, Action<string>? diagnostics = null)
    {
        nint process = OpenProcess(0x40 | 0x400, false, processId);
        if (process == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        nint snapshot = 0;
        try
        {
            int size = 65536;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                snapshot = Marshal.AllocHGlobal(size);
                int status = NtQueryInformationProcess(process, 51, snapshot, size, out int needed);
                if (status == 0) break;
                Marshal.FreeHGlobal(snapshot); snapshot = 0;
                if (status != unchecked((int)0xc0000004) && status != unchecked((int)0xc0000023))
                    throw new Win32Exception((int)RtlNtStatusToDosError(status));
                size = Math.Max(needed, checked(size * 2));
            }

            var paths = new List<string>();
            int diskHandles = 0, unnamed = 0;
            long count = Marshal.ReadIntPtr(snapshot).ToInt64();
            int stride = Marshal.SizeOf<HandleEntry>();
            var name = new StringBuilder(32768);
            for (int index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                var entry = Marshal.PtrToStructure<HandleEntry>(snapshot + 2 * IntPtr.Size + index * stride);
                if (!DuplicateHandle(process, entry.Handle, GetCurrentProcess(), out nint file, 0, false, 2)) continue;
                try
                {
                    // Never query names for pipes or other non-disk objects.
                    if (GetFileType(file) != 1) continue;
                    diskHandles++;
                    uint length = GetFinalPathNameByHandle(file, name, (uint)name.Capacity, 0);
                    if (length == 0) length = GetFinalPathNameByHandle(file, name, (uint)name.Capacity, 8);
                    if (length > 0 && length < name.Capacity) paths.Add(name.ToString());
                    else unnamed++;
                }
                finally { CloseHandle(file); }
            }
            var accounts = FromPaths(paths);
            diagnostics?.Invoke($"进程 {processId}：句柄 {count}，磁盘句柄 {diskHandles}，取得路径 {paths.Count}，路径查询失败 {unnamed}，账号目录 {accounts.Length}。");
            foreach (var account in accounts) diagnostics?.Invoke("进程账号目录：" + account.Path);
            return accounts;
        }
        finally
        {
            if (snapshot != 0) Marshal.FreeHGlobal(snapshot);
            CloseHandle(process);
        }
    }

    internal static Account[] FromPaths(IEnumerable<string> paths) => paths.Select(NormalizePath)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(AccountPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Select(path => new Account(path)).ToArray();

    private static string NormalizePath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path.Substring(8);
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
        return path;
    }

    private static string? AccountPath(string path)
    {
        // Multi-instance/sandbox tools can rename or redirect xwechat_files.
        // Validate the account's actual cache structure, not its parent's name.
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (AccountDiscovery.IsAccount(directory.FullName)) return directory.FullName;
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleEntry
    {
        internal nint Handle, HandleCount, PointerCount;
        internal uint GrantedAccess, ObjectTypeIndex, Attributes, Reserved;
    }

    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint process, int informationClass,
        nint information, int size, out int returned);
    [DllImport("ntdll.dll")] private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(nint sourceProcess,
        nint source, nint targetProcess, out nint target, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(nint file);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetFinalPathNameByHandle(
        nint file, StringBuilder name, uint length, uint flags);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
