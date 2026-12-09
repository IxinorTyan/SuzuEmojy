using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
namespace SuzuEmojy.Windows.WeChat;

internal static class InternalResourceResolver
{
    internal sealed record Resource(string Id, string Path);

    internal static Resource[] Resolve(IEnumerable<string> hints, IEnumerable<string> accounts)
    {
        var ids = hints.Where(value => System.Text.RegularExpressions.Regex.IsMatch(value, "\\A[0-9a-fA-F]{32}\\z"))
            .Select(value => value.ToLowerInvariant()).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var found = new Dictionary<string, Resource>(StringComparer.OrdinalIgnoreCase);
        foreach (string account in accounts)
        {
            foreach (string id in ids)
            {
                foreach (string sub in new[] { "Persist", "PersistStore" })
                {
                    string path = Path.Combine(account, "business", "emoticon", sub, id.Substring(0, 2), id);
                    if (File.Exists(path)) found.TryAdd(id, new(id, path));
                }
            }
            string cache = Path.Combine(account, "cache");
            if (!Directory.Exists(cache)) continue;
            // Only month directory names are enumerated, never the image library.
            foreach (string month in Directory.EnumerateDirectories(cache))
                foreach (string id in ids)
                {
                    string path = Path.Combine(month, "Emoticon", id.Substring(0, 2), id);
                    if (File.Exists(path)) found.TryAdd(id, new(id, path));
                }
        }
        return found.Values.ToArray();
    }

}
