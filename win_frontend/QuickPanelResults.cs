using System;
using System.Collections.Generic;

namespace SuzuEmojy.Windows;

internal sealed class QuickPanelResults
{
    private const int SearchLimit = 30;
    private (string Query, Sticker[] Matches, int Scanned)? search;
    private Sticker[] library = [];
    private readonly List<Sticker> recent = [];
    private int limit;

    internal QuickPanelResults(LibrarySnapshot snapshot) => Refresh(snapshot);

    internal void Refresh(LibrarySnapshot snapshot)
    {
        if (library != snapshot.Images) search = null;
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
        if (query.Length == 0) return recent.ToArray();
        if (search is { } cached && query == cached.Query) return cached.Matches;

        var matches = new List<Sticker>();
        int scanned = 0;
        if (search is { } previous && query.StartsWith(previous.Query, StringComparison.Ordinal))
        {
            // Only the scanned prefix is covered: the 30th match can leave a tail to search.
            foreach (var item in previous.Matches) Consider(item);
            scanned = previous.Scanned;
        }
        while (scanned < library.Length && matches.Count < SearchLimit) Consider(library[scanned++]);

        var result = matches.ToArray();
        search = (query, result, scanned);
        return result;

        void Consider(Sticker item)
        {
            if (item.Keywords.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) matches.Add(item);
        }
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
