using System;
using System.Collections.Generic;
using System.Linq;

namespace SuzuEmojy.Windows;

internal readonly record struct GalleryScope(Sticker[] Images, string? Category, bool NoTags, bool Unclassified,
    bool Animated, bool Still)
{
    internal bool All => Category is null && !NoTags && !Unclassified && Animated == Still;

    internal bool Includes(Sticker item) =>
        (Category is null || item.Categories.Contains(Category)) &&
        (!NoTags || string.IsNullOrWhiteSpace(item.Keywords)) &&
        (!Unclassified || item.Categories.Length == 0) &&
        (Animated == Still || item.Animated == Animated);
}

internal sealed class GallerySearch
{
    private GalleryScope lastScope;
    private string lastQuery = "";
    private Sticker[] lastResults = [];

    internal Sticker[] Find(GalleryScope scope, string input)
    {
        var query = input.Trim();
        // The previous view is complete only for the same immutable images and filters.
        bool narrow = scope == lastScope && query.StartsWith(lastQuery, StringComparison.Ordinal);
        if (narrow && query == lastQuery) return lastResults;

        var source = narrow ? lastResults : scope.Images;
        var results = query.Length == 0 && scope.All ? scope.Images : Filter(source, Matches);
        (lastScope, lastQuery, lastResults) = (scope, query, results);
        return results;

        bool Matches(Sticker item) => (narrow || scope.Includes(item)) &&
            (query.Length == 0 || item.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                item.Keywords.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static Sticker[] Filter(Sticker[] source, Func<Sticker, bool> matches)
    {
        // Delay allocating a result buffer until the first item is excluded.
        int prefix = 0;
        while (prefix < source.Length && matches(source[prefix])) prefix++;
        if (prefix == source.Length) return source;
        var results = new List<Sticker>(new ArraySegment<Sticker>(source, 0, prefix));
        for (int i = prefix + 1; i < source.Length; i++)
            if (matches(source[i])) results.Add(source[i]);
        return results.ToArray();
    }
}
