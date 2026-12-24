using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace SuzuEmojy.Windows;

internal static class LibraryResize
{
    internal static LibraryResult Run(string data, LibraryCommand command, CancellationToken token,
        IProgress<LibraryProgress>? progress)
    {
        if (command.Limit is < 1 or > ImportImageSize.MaxSide) throw new ArgumentOutOfRangeException(nameof(command.Limit));
        var root = RuntimePrimitives.ExistingPath(data);
        var folder = Path.Combine(root, "images");
        var paths = LibraryImagePaths.Validate(folder, command.Paths ?? [], token);
        var files = LibrarySnapshotReader.OrderedImages(root, token);
        var names = files.Select(f => f.Name).ToHashSet(LibraryImagePaths.Comparer);
        var renames = new Dictionary<string, string>(LibraryImagePaths.Comparer);
        var cleaned = new List<LibraryRefurbish.Cleaned>();
        var replacements = new List<(string Original, string Backup, string Destination)>();
        var warnings = new List<string>();
        bool committed = false;
        try
        {
            for (int i = 0; i < paths.Count; i++)
            {
                string path = paths[i];
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                var temp = Path.Combine(folder, $".resize-{Guid.NewGuid():N}.part");
                try
                {
                    var details = ImageDetails.Read(path, token);
                    if (Math.Max(details.Width, details.Height) <= command.Limit) continue;
                    var image = LocalImageImport.Prepare(path, temp, [], token, keepGif: true, limit: command.Limit)
                        ?? throw new InvalidDataException(UiLanguage.T("无法处理图片"));
                    var suffix = Path.GetExtension(image.Name);
                    string next = name;
                    if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        var stem = Path.GetFileNameWithoutExtension(name);
                        next = stem + suffix;
                        for (int n = 2; !names.Add(next); n++) next = $"{stem}_{n}{suffix}";
                        renames.Add(name, next);
                    }
                    string backup = temp + ".bak", destination = Path.Combine(folder, next);
                    token.ThrowIfCancellationRequested();
                    if (next == name) File.Replace(temp, path, backup);
                    else
                    {
                        File.Move(path, backup);
                        try { File.Move(temp, destination); }
                        catch { File.Move(backup, path); throw; }
                    }
                    replacements.Add((path, backup, destination));
                    var saved = new FileInfo(destination);
                    cleaned.Add(new(name, next, image.SyncKey, image.Md5, saved.Length,
                        checked((saved.LastWriteTimeUtc.Ticks - RuntimePrimitives.UnixEpoch.Ticks) * 100)));
                }
                catch (Exception error) when (error is InvalidDataException or FormatException or NotSupportedException)
                {
                    warnings.Add($"{name}: {error.Message}");
                }
                finally
                {
                    RuntimePrimitives.DiscardTemporaryFile(temp);
                    progress?.Report(new("resize", i + 1, paths.Count, null));
                }
            }
            if (cleaned.Count > 0) LibraryRefurbish.CommitCleaned(root, root, files, cleaned, renames, token);
            committed = true;
        }
        finally
        {
            foreach (var (original, backup, destination) in replacements)
            {
                if (committed) RuntimePrimitives.DiscardTemporaryFile(backup);
                else if (original == destination) File.Replace(backup, original, null);
                else { File.Move(backup, original); File.Delete(destination); }
            }
        }
        return new(cleaned.Count, paths.Count - cleaned.Count - warnings.Count, warnings.Count,
            null, warnings.ToArray(), null, null, LibraryChanged: cleaned.Count != 0);
    }
}
