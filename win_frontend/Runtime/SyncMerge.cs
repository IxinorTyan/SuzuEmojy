using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SuzuEmojy.Windows;

// The caller chooses the preferred side for conflicting edits, IDs and order.
internal sealed record SyncMerge(SyncLibrary Library, Dictionary<string, string> PreferredBindings,
    Dictionary<string, string> OtherBindings)
{
    internal static SyncMerge Reconcile(SyncLibrary? baseline, SyncLibrary preferred, SyncLibrary other,
        ISet<string>? previouslyHeld = null, HashSet<string>? held = null, bool incomplete = false)
    {
        SyncLibrary.Validate(preferred);
        SyncLibrary.Validate(other);
        if (held is { Count: > 0 })
        {
            preferred = preferred.Without(held);
            other = other.Without(held);
            baseline = baseline?.Without(held);
        }
        // A checkpoint can contain extra recovery rows beyond the live resource limit.
        if (baseline is not null) SyncLibrary.Validate(baseline, previouslyHeld);
        var old = baseline ?? SyncLibrary.Empty;
        // Defer unsafe folder deletes without changing the membership used by Edited.
        var folders = incomplete || held is { Count: > 0 }
            ? WithoutUnsafeFolderDeletes(old, preferred, other) : old.Categories;
        var oldCategories = folders.ToDictionary(c => c.Id);
        var preferredIds = preferred.Categories.ToDictionary(c => c.Id, c => c.Id);
        var otherIds = other.Categories.ToDictionary(c => c.Id, c => c.Id);
        var unmatched = preferred.Categories.Where(c => !oldCategories.ContainsKey(c.Id)).ToDictionary(c => c.Name);
        bool remapped = false;
        foreach (var c in other.Categories)
            if (!oldCategories.ContainsKey(c.Id) && !preferredIds.ContainsKey(c.Id) &&
                unmatched.TryGetValue(c.Name, out var match) && !otherIds.ContainsKey(match.Id))
            {
                otherIds[c.Id] = match.Id;
                remapped = true;
            }

        if (remapped) other = Remap(other, otherIds);
        var preferredCategories = preferred.Categories.ToDictionary(c => c.Id);
        var otherCategories = other.Categories.ToDictionary(c => c.Id);
        var preferredResources = preferred.Resources.ToDictionary(r => r.Key);
        Dictionary<string, HashSet<string>>? preferredMembers = null, oldMembers = null;
        var categoriesById = new Dictionary<string, SyncCategory>();
        var restoreMembers = new HashSet<string>();
        foreach (var id in preferredCategories.Keys.Union(otherCategories.Keys))
        {
            var prior = oldCategories.GetValueOrDefault(id);
            var left = preferredCategories.GetValueOrDefault(id);
            var right = otherCategories.GetValueOrDefault(id);
            if (left is null || right is null)
            {
                var kept = (left ?? right)!;
                if (prior is null) categoriesById.Add(id, kept);
                else if (left is not null && (left != prior || MembershipChanged(id)))
                {
                    // The other side removed the folder, so its missing links are not individual edits.
                    categoriesById.Add(id, left);
                    restoreMembers.Add(id);
                }
                continue;
            }
            categoriesById.Add(id, new(id, ResolveField(prior?.Name, left.Name, right.Name)!,
                ResolveField(prior?.Icon, left.Icon, right.Icon)));
        }
        ResolveCategoryNames(categoriesById, preferredCategories);

        var otherResources = other.Resources.ToDictionary(r => r.Key);
        var oldResources = old.Resources.ToDictionary(r => r.Key);
        var resources = new Dictionary<string, SyncResource>();
        foreach (var key in preferredResources.Keys.Union(otherResources.Keys))
        {
            var prior = oldResources.GetValueOrDefault(key);
            var left = preferredResources.GetValueOrDefault(key);
            var right = otherResources.GetValueOrDefault(key);
            if (left is null || right is null)
            {
                var kept = (left ?? right)!;
                // Removed category links alone are not edits to the image.
                if (prior is null || left is not null && Edited(left, prior, preferredCategories))
                    resources.Add(key, kept with { Categories = kept.Categories.Where(categoriesById.ContainsKey).ToArray() });
                continue;
            }
            var priorLinks = prior?.Categories;
            if (priorLinks is not null && folders.Length != old.Categories.Length)
                priorLinks = Array.FindAll(priorLinks, oldCategories.ContainsKey);
            var categories = Set(priorLinks, left.Categories, right.Categories);
            if (restoreMembers.Count > 0)
                categories = categories.Union(left.Categories.Where(restoreMembers.Contains))
                    .OrderBy(id => id, StringComparer.Ordinal).ToArray();
            if (Array.Exists(categories, id => !categoriesById.ContainsKey(id)))
                categories = Array.FindAll(categories, categoriesById.ContainsKey);
            resources.Add(key, new(key, Set(prior?.Keywords, left.Keywords, right.Keywords),
                categories));
        }
        var catOrder = Order(folders.Select(c => c.Id), preferred.Categories.Select(c => c.Id),
            other.Categories.Select(c => c.Id), categoriesById.Keys);
        // During a partial round each endpoint keeps held items in its own
        // slots. Their positions are not a common baseline after recovery.
        var galleryOrder = Order(old.Resources.Select(r => r.Key).Where(key => previouslyHeld?.Contains(key) != true),
            preferred.Resources.Select(r => r.Key), other.Resources.Select(r => r.Key), resources.Keys);
        var target = new SyncLibrary(catOrder.Select(id => categoriesById[id]).ToArray(), galleryOrder.Select(key => resources[key]).ToArray());
        SyncLibrary.Validate(target);
        return new(target, Reverse(preferredIds), Reverse(otherIds));

        bool MembershipChanged(string id)
        {
            // Only needed when the other side deleted an existing folder.
            preferredMembers ??= Members(preferred);
            oldMembers ??= Members(old);
            return !preferredMembers[id].SetEquals(oldMembers[id].Where(preferredResources.ContainsKey));
        }

        Dictionary<string, string> Reverse(Dictionary<string, string> ids) => ids
            .Where(pair => categoriesById.ContainsKey(pair.Value)).ToDictionary(pair => pair.Value, pair => pair.Key);
    }

    private static SyncCategory[] WithoutUnsafeFolderDeletes(SyncLibrary baseline, SyncLibrary preferred, SyncLibrary other)
    {
        // Treat a folder still present on either side as retained, without
        // replacing its live metadata with the checkpoint's old version.
        var first = preferred.Categories.Select(c => c.Id).ToHashSet();
        var second = other.Categories.Select(c => c.Id).ToHashSet();
        return baseline.Categories.Where(c => first.Contains(c.Id) == second.Contains(c.Id)).ToArray();
    }

    private static SyncLibrary Remap(SyncLibrary library, Dictionary<string, string> ids) => new(
        library.Categories.Select(c => c with { Id = ids[c.Id] }).ToArray(),
        library.Resources.Select(r => r with { Categories = r.Categories.Select(id => ids[id]).ToArray() }).ToArray());

    private static Dictionary<string, HashSet<string>> Members(SyncLibrary library)
    {
        var result = library.Categories.ToDictionary(c => c.Id, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (var r in library.Resources)
            foreach (var id in r.Categories) result[id].Add(r.Key);
        return result;
    }

    // Take a one-sided edit; in a conflict the preferred value (including null) wins.
    private static T? ResolveField<T>(T? prior, T? left, T? right) where T : class =>
        Equals(left, prior) ? right : left;

    private static bool Edited(SyncResource current, SyncResource prior, Dictionary<string, SyncCategory> categories) =>
        !current.Keywords.ToHashSet().SetEquals(prior.Keywords) ||
        !current.Categories.ToHashSet().SetEquals(prior.Categories.Where(categories.ContainsKey));

    private static void ResolveCategoryNames(Dictionary<string, SyncCategory> merged, Dictionary<string, SyncCategory> preferred)
    {
        // Reserve every uncontested name first. Resolve duplicates without losing a folder or its links.
        var used = merged.Values.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var displaced = merged.Values.GroupBy(c => c.Name, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .SelectMany(g => g.OrderBy(c => preferred.GetValueOrDefault(c.Id)?.Name == c.Name ? 0 : 1)
                .ThenBy(c => preferred.ContainsKey(c.Id) ? 0 : 1).ThenBy(c => c.Id, StringComparer.Ordinal).Skip(1))
            .ToArray();
        var rename = new List<SyncCategory>();
        foreach (var folder in displaced)
        {
            if (preferred.TryGetValue(folder.Id, out var local) && used.Add(local.Name))
                merged[folder.Id] = folder with { Name = local.Name };
            else
                rename.Add(folder);
        }
        foreach (var folder in rename)
        {
            for (int i = 2; ; i++)
            {
                string suffix = " (" + i.ToString(CultureInfo.InvariantCulture) + ")";
                int length = Math.Min(folder.Name.Length, 256 - suffix.Length);
                if (char.IsHighSurrogate(folder.Name[length - 1])) length--;
                string name = folder.Name.Substring(0, length).TrimEnd() + suffix;
                if (!used.Add(name)) continue;
                merged[folder.Id] = folder with { Name = name };
                break;
            }
        }
    }

    private static string[] Set(string[]? prior, string[] left, string[] right)
    {
        // Validated inputs contain no duplicates. Preserve canonical order even
        // when a peer supplied an unsorted list.
        if (left.SequenceEqual(right))
        {
            for (int i = 1; i < left.Length; i++)
                if (string.CompareOrdinal(left[i - 1], left[i]) > 0)
                    return left.OrderBy(s => s, StringComparer.Ordinal).ToArray();
            return left;
        }
        var old = (prior ?? []).ToHashSet();
        var a = left.ToHashSet();
        var b = right.ToHashSet();
        return left.Union(right).Where(item => !old.Contains(item) || (a.Contains(item) && b.Contains(item)))
            .OrderBy(s => s, StringComparer.Ordinal).ToArray();
    }

    private static string[] Order(IEnumerable<string> prior, IEnumerable<string> left, IEnumerable<string> right,
        IEnumerable<string> keep)
    {
        var remaining = keep.ToHashSet();
        var a = left.Where(remaining.Contains).ToArray();
        var b = right.Where(remaining.Contains).ToArray();
        var common = a.Intersect(b).ToHashSet();
        var old = prior.Where(common.Contains).ToArray();
        var known = old.ToHashSet();
        var aa = a.Where(known.Contains).ToArray();
        var bb = b.Where(known.Contains).ToArray();
        bool movedA = !aa.SequenceEqual(old), movedB = !bb.SequenceEqual(old);
        var primary = movedB && !movedA ? b : a;
        var secondary = ReferenceEquals(primary, a) ? b : a;
        var primarySet = primary.ToHashSet();
        var order = new LinkedList<string>(primary);
        var anchors = new Dictionary<string, LinkedListNode<string>>();
        for (var node = order.First; node is not null; node = node.Next) anchors.Add(node.Value, node);
        // Keep new items adjacent to a surviving neighbor on their source device.
        LinkedListNode<string>? next = null;
        for (int i = secondary.Length - 1; i >= 0; i--)
        {
            var id = secondary[i];
            if (anchors.TryGetValue(id, out var match)) next = match;
            else if (next is not null) next = anchors[id] = order.AddBefore(next, id);
        }
        int tailStart = Array.FindLastIndex(secondary, id => primarySet.Contains(id));
        for (int i = tailStart + 1; i < secondary.Length; i++)
            if (!anchors.ContainsKey(secondary[i])) order.AddLast(secondary[i]);
        return order.ToArray();
    }
}
