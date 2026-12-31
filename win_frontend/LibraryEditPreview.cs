using System;
using System.Collections.Generic;
using System.Linq;

namespace SuzuEmojy.Windows;

// A pending edit changes the displayed snapshot only. The writer's snapshot is
// still authoritative, including any other changes discovered during the save.
internal sealed class LibraryEditPreview
{
    private readonly LibraryCommand command;
    private readonly HashSet<string>? paths;
    private Category[]? previousCategories;
    private Sticker[]? previousImages;
    private Category[] categories = [];
    private Sticker[] images = [];
    internal string? Arrival { get; private set; }

    private LibraryEditPreview(LibraryCommand command)
    {
        this.command = command;
        if (command.Paths is { } requested) paths = new(requested, LibraryImagePaths.Comparer);
    }

    internal static LibraryEditPreview? For(LibraryCommand command) => command is
        MembershipEdit or ImageOrderEdit or CategoryOrderEdit ? new(command) : null;

    internal LibrarySnapshot Apply(LibrarySnapshot snapshot)
    {
        if (previousCategories != snapshot.Categories || previousImages != snapshot.Images)
        {
            previousCategories = categories = snapshot.Categories;
            previousImages = images = snapshot.Images;
            Arrival = null;
            switch (command)
            {
                case ImageOrderEdit.Subset:
                    var picked = new Dictionary<string, Sticker>(paths!.Count, paths.Comparer);
                    foreach (var item in images)
                        if (paths.Contains(item.Path)) picked.Add(item.Path, item);
                    if (picked.Count == command.Paths!.Length)
                        images = LibraryOrder.ApplySubset(images, Array.ConvertAll(command.Paths, path => picked[path]), paths, item => item.Path);
                    break;
                case ImageOrderEdit.Anchor anchor:
                    if (images.Any(item => paths!.Comparer.Equals(item.Path, anchor.Source)) &&
                        images.Any(item => paths!.Comparer.Equals(item.Path, anchor.Target)))
                        images = LibraryOrder.MoveAnchor(images, anchor.Source, anchor.Target, anchor.After, item => item.Path, paths!.Comparer);
                    break;
                case ImageOrderEdit.Edge edge:
                    images = LibraryOrder.MoveToEdge(images, paths!, edge.Front, item => item.Path);
                    break;
                case CategoryOrderEdit folders:
                    var byName = categories.ToDictionary(category => category.Name, StringComparer.Ordinal);
                    var order = folders.Names;
                    if (order.Length == categories.Length && order.All(byName.ContainsKey))
                        categories = Array.ConvertAll(order, name => byName[name]);
                    break;
                case MembershipEdit edit:
                    ApplyMembership(edit.From, edit.To);
                    break;
            }
        }
        return snapshot with { Categories = categories, Images = images };
    }

    private void ApplyMembership(string? from, string? to)
    {
        var order = categories.Select((category, index) => (category.Name, index))
            .ToDictionary(entry => entry.Name, entry => entry.index);
        if ((from is not null && !order.ContainsKey(from)) || (to is not null && !order.ContainsKey(to))) return;
        var original = images;
        for (int i = 0; i < original.Length; ++i)
        {
            var item = original[i];
            if (!paths!.Contains(item.Path)) continue;
            bool leaving = from is not null && from != to && item.Categories.Contains(from);
            bool joining = to is not null && !item.Categories.Contains(to);
            if (!leaving && !joining) continue;
            var membership = leaving ? item.Categories.Where(name => name != from).ToArray() : item.Categories;
            if (joining)
            {
                // The saved snapshot lists memberships in sidebar order.
                int index = Array.FindIndex(membership, name => order[name] > order[to!]);
                if (index < 0) index = membership.Length;
                membership = [.. membership.Take(index), to!, .. membership.Skip(index)];
            }
            if (ReferenceEquals(images, original)) images = (Sticker[])original.Clone();
            images[i] = item with { Categories = membership };
            Arrival = to;
        }
    }
}

internal static class LibraryOrder
{
    internal static bool IsAnchorNoOp<T>(IReadOnlyList<T> current, string source, string target, bool after,
        Func<T, string> key, IEqualityComparer<string> comparer)
    {
        if (comparer.Equals(source, target)) return true;
        for (int i = 0; i < current.Count; i++)
        {
            if (!comparer.Equals(key(current[i]), source)) continue;
            int neighbor = after ? i - 1 : i + 1;
            return neighbor >= 0 && neighbor < current.Count && comparer.Equals(key(current[neighbor]), target);
        }
        return false;
    }

    // Compute from the latest order, moving only the selected image.
    internal static T[] MoveAnchor<T>(IEnumerable<T> current, string source, string target, bool after,
        Func<T, string> key, IEqualityComparer<string> comparer)
    {
        var order = current.ToList();
        if (comparer.Equals(source, target)) return order.ToArray();
        int from = order.FindIndex(item => comparer.Equals(key(item), source));
        if (from < 0) throw new ArgumentException("图片不存在或不在当前图库");
        var moved = order[from];
        order.RemoveAt(from);
        int anchor = order.FindIndex(item => comparer.Equals(key(item), target));
        if (anchor < 0) throw new ArgumentException("图片不存在或不在当前图库");
        order.Insert(anchor + (after ? 1 : 0), moved);
        return order.ToArray();
    }

    // Keep unselected slots fixed when sorting a category or filtered view.
    internal static T[] ApplySubset<T>(T[] current, T[] requested, HashSet<string> selected, Func<T, string> key)
    {
        if (current.Length == requested.Length) return requested;
        var ordered = new T[current.Length];
        int next = 0;
        for (int i = 0; i < current.Length; i++)
        {
            var item = current[i];
            ordered[i] = selected.Contains(key(item)) ? requested[next++] : item;
        }
        return ordered;
    }

    internal static T[] MoveToEdge<T>(T[] current, HashSet<string> selected, bool front, Func<T, string> key)
    {
        var ordered = new T[current.Length];
        int start = 0, end = current.Length;
        foreach (var item in current)
            if (selected.Contains(key(item)) == front) ordered[start++] = item;
        for (int i = current.Length - 1; i >= 0; i--)
            if (selected.Contains(key(current[i])) != front) ordered[--end] = current[i];
        return ordered;
    }
}
