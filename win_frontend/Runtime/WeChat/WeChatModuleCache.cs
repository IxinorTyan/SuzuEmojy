using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SuzuEmojy.Windows.WeChat;

// Only parsed module RVAs are shared. Live addresses and account data remain
// process-local. Replacing the module invalidates its cached layout.
internal sealed class WeChatModuleCache<T>(Func<string, T> parse)
{
    private sealed record Entry(long Length, long Modified, Lazy<T> Value);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    internal T Get(string path)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        Entry entry;
        lock (gate)
        {
            if (!entries.TryGetValue(file.FullName, out entry!) || entry.Length != file.Length || entry.Modified != file.LastWriteTimeUtc.Ticks)
            {
                entry = new(file.Length, file.LastWriteTimeUtc.Ticks,
                    new Lazy<T>(() => parse(file.FullName), LazyThreadSafetyMode.ExecutionAndPublication));
                entries[file.FullName] = entry;
            }
        }
        try { return entry.Value.Value; }
        catch
        {
            lock (gate)
                if (entries.TryGetValue(file.FullName, out var current) && ReferenceEquals(current, entry)) entries.Remove(file.FullName);
            throw;
        }
    }
}
