using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using System.Drawing;


namespace SuzuEmojy.Windows.WeChat;

internal sealed record Account(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public override string ToString() => Name;
}

internal static class AccountDiscovery
{
    internal static Account[] Find(string? selected = null)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (selected is not null) AddRoot(selected);
        else
        {
            foreach (var account in EmoticonCache.FindAccounts()) folders.Add(account);
            AddRoot(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "xwechat_files"));
            AddRoot(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "xwechat_files"));
        }
        return folders.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).Select(path => new Account(path)).ToArray();

        void AddRoot(string root)
        {
            if (!Directory.Exists(root)) return;
            root = System.IO.Path.GetFullPath(root).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            if (IsAccount(root)) { folders.Add(root); return; }
            foreach (var child in Directory.EnumerateDirectories(root))
                if (IsAccount(child)) folders.Add(child);
        }
    }

    internal static bool IsAccount(string path) =>
        Directory.Exists(System.IO.Path.Combine(path, "business", "emoticon")) ||
        System.IO.Path.GetFileName(path).StartsWith("wxid_", StringComparison.OrdinalIgnoreCase) &&
        Directory.Exists(System.IO.Path.Combine(path, "cache"));
}
