using System;
using System.Collections.Generic;
using System.Linq;

namespace SuzuEmojy.Windows;

internal sealed class QuickPanelResults
{
    private Sticker[] library = [];
    private readonly List<Sticker> recent = [];
    private int limit;

    internal QuickPanelResults(LibrarySnapshot snapshot) => Refresh(snapshot);

    internal void Refresh(LibrarySnapshot snapshot)
    {
        library = snapshot.Images;
        limit = snapshot.RecentLimit;
        // Pending sends come first. Resolve just these names against the new snapshot.
        var slots = new Dictionary<string, int>(LibraryImagePaths.Comparer);
        foreach (var item in recent) slots.TryAdd(item.Name, slots.Count);
        foreach (var name in snapshot.Recent ?? []) slots.TryAdd(name, slots.Count);
        if (slots.Count == 0) return;

        var ordered = new Sticker?[slots.Count];
        int remaining = slots.Count;
        foreach (var item in library)
        {
            if (!slots.TryGetValue(item.Name, out int index) || ordered[index] is not null) continue;
            ordered[index] = item;
            if (--remaining == 0) break;
        }
        recent.Clear();
        foreach (var item in ordered)
        {
            if (item is null) continue;
            recent.Add(item);
            if (recent.Count == limit) break;
        }
    }

    internal Sticker[] Find(string input)
    {
        var query = input.Trim();
        return query.Length == 0 ? recent.ToArray() : library
            .Where(item => item.Keywords.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).Take(30).ToArray();
    }

    internal void Record(Sticker original)
    {
        // A retained card can still refer to the previous snapshot.
        int index = recent.FindIndex(item => LibraryImagePaths.Comparer.Equals(item.Name, original.Name));
        if (index >= 0)
        {
            original = recent[index];
            recent.RemoveAt(index);
        }
        recent.Insert(0, original);
        if (recent.Count > limit) recent.RemoveAt(limit);
    }
}
