using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SuzuEmojy.Windows;

internal sealed record SyncCheckpoint(string Revision, SyncLibrary Library, string[]? Held = null);
internal sealed record SyncHistory(SyncCheckpoint Latest, SyncCheckpoint? Previous,
    Dictionary<string, string>? CloudNames = null, string? ApplyId = null)
{
    internal static SyncLibrary RetainBaseline(SyncLibrary committed, SyncLibrary? baseline, HashSet<string> held)
    {
        if (baseline is null || held.Count == 0) return committed;
        var categories = committed.Categories.Select(c => c.Id).ToHashSet();
        var order = new LinkedList<SyncResource>(committed.Resources);
        var nodes = new Dictionary<string, LinkedListNode<SyncResource>>();
        for (var node = order.First; node is not null; node = node.Next) nodes.Add(node.Value.Key, node);
        LinkedListNode<SyncResource>? next = null;
        foreach (var row in baseline.Resources.Reverse())
        {
            if (nodes.TryGetValue(row.Key, out var found)) { next = found; continue; }
            if (!held.Contains(row.Key)) continue;
            var value = row with { Categories = row.Categories.Where(categories.Contains).ToArray() };
            next = next is null ? order.AddLast(value) : order.AddBefore(next, value);
        }
        return committed with { Resources = order.ToArray() };
    }

    internal static SyncCheckpoint? MatchBaseline(SyncHistory? saved, string? revision)
    {
        if (revision is null && saved?.Previous is null) return null;
        if (revision is not null && SyncLibrary.IsId(revision))
        {
            if (saved?.Latest.Revision == revision) return saved.Latest;
            if (saved?.Previous?.Revision == revision) return saved.Previous;
        }
        throw new IOException("两端的同步记录不一致，已停止以避免覆盖或误删。");
    }
}
