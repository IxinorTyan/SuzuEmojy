using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SuzuEmojy.Windows;

internal sealed record SyncIcon(string Type, string Value);
internal sealed record SyncCategory(string Id, string Name, SyncIcon? Icon);
internal sealed record SyncResource(string Key, string[] Keywords, string[] Categories);
// Array order is the order of the sidebar and the All gallery respectively.
internal sealed record SyncLibrary(SyncCategory[] Categories, SyncResource[] Resources)
{
    internal static readonly SyncLibrary Empty = new([], []);
    private static readonly Regex Id = new("\\A[a-f0-9]{32}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex Key = new("\\A[pf]:[a-f0-9]{32}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex IconAsset = new("\\Aicons/[a-f0-9]{64}\\.(png|gif|jpg|jpeg|webp|bmp)\\z", RegexOptions.CultureInvariant);
    internal static bool IsId(string? value) => value is not null && Id.IsMatch(value);
    internal static bool IsKey(string? value) => value is not null && Key.IsMatch(value);

    internal static void Validate(SyncLibrary? library, ISet<string>? recoveryKeys = null)
    {
        void Require(bool condition) { if (!condition) throw new InvalidDataException("同步清单无效。"); }
        if (library?.Categories is null || library.Resources is null) throw new InvalidDataException("同步清单无效。");
        Require(library.Categories.Length <= 10_000);
        if (library.Resources.Length > 35_000)
            Require(recoveryKeys is not null && library.Resources.Count(r => r is null || !recoveryKeys.Contains(r.Key)) <= 35_000);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in library.Categories)
        {
            Require(c is not null && IsId(c.Id) && ids.Add(c.Id) && ValidName(c.Name) && names.Add(c.Name));
            if (c?.Icon is { } icon)
                Require(icon.Value is { Length: > 0 } && (icon.Type switch
                {
                    "text" => icon.Value.Length <= 256 && !string.IsNullOrWhiteSpace(icon.Value) && !icon.Value.Any(char.IsControl)
                        && !LibrarySnapshotReader.IsIconImage(icon.Value),
                    "image" => IconAsset.IsMatch(icon.Value),
                    _ => false
                }));
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in library.Resources)
        {
            if (r?.Keywords is null || r.Categories is null) throw new InvalidDataException("同步清单无效。");
            Require(IsKey(r.Key) && keys.Add(r.Key) && r.Keywords.Length <= 1024);
            seen.Clear();
            foreach (var word in r.Keywords)
                Require(word is { Length: > 0 and <= 1024 } && seen.Add(word)
                    && !word.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)));
            seen.Clear();
            foreach (var id in r.Categories)
                Require(ids.Contains(id) && seen.Add(id));
        }
    }

    internal SyncLibrary Without(HashSet<string> held) => held.Count == 0 ? this :
        this with { Resources = Resources.Where(r => !held.Contains(r.Key)).ToArray() };

    private static bool ValidName(string? name) => name is { Length: > 0 and <= 256 } && name.Trim() == name
        && !LibrarySnapshotReader.Reserved(name) && !name.Any(char.IsControl);
    internal static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToArray();
}

internal sealed record SyncAssets(string[] Keys, string[] Icons)
{
    internal bool Any => Keys.Length + Icons.Length != 0;
    internal static SyncAssets Needed(SyncLibrary have, SyncLibrary want)
    {
        static IEnumerable<string> IconsIn(SyncLibrary library) => library.Categories.Select(c => c.Icon)
            .OfType<SyncIcon>().Where(i => i.Type == "image").Select(i => i.Value).Distinct(StringComparer.Ordinal);
        return new(want.Resources.Select(r => r.Key).Except(have.Resources.Select(r => r.Key)).ToArray(),
            IconsIn(want).Except(IconsIn(have)).ToArray());
    }
}
