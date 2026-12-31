using System;
using System.IO;
using System.Threading;

namespace SuzuEmojy.Windows;

// Native operations own their storage and cancellation rules.
internal static class WindowsLibraryRuntime
{
    internal readonly record struct Outcome(LibraryResult? Result, bool CanReload = false);

    internal static Outcome TryRun(string data, LibraryCommand command, CancellationToken token, IProgress<LibraryProgress>? progress)
    {
        if (LibraryEdits.Handles(command)) return new(LibraryEdits.Run(data, command, token), CanReload: true);
        switch (command)
        {
            case IdentityWarmup:
                var warmup = LibraryIndexWarmup.Run(data, token);
                return new(new(warmup.Count, 0, 0, null, null, null, null));
            case ImportIndexWarmup importIndex:
                var temp = importIndex.Startup ? Path.GetTempPath() : null;
                return new(new(LibraryImportIndex.Warm(data, token, temp), 0, 0, null, null, null, null));
            case SimilarityScan scan:
                return new(LibrarySimilarity.Run(data, scan, token, progress));
            case ManualMaintenance or StartupMaintenance:
                var repaired = command is StartupMaintenance ? NativeLibraryMaintenance.RunOnce(data, token) :
                    NativeLibraryMaintenance.TryRun(data, token, progress);
                return new(repaired, CanReload: repaired is { LibraryChanged: true });
            case ImageResize resize:
                return new(LibraryResize.Run(data, resize, token, progress), CanReload: true);
            case ImageDeletion deletion:
                return new(LibraryDeletion.TryRun(data, deletion, token, progress), CanReload: true);
            case PackageExport export:
                return new(ExchangeV1Export.TryRun(data, export.Archive, export.Selection, token, progress));
            case CategoryPackageExport separate:
                return new(ExchangeV1Export.ExportSeparately(data, separate.Folder, separate.Selection, token, progress));
            case PackageSplit split:
                return new(ExchangeV1Split.TryRun(data, split.Archive, split.Folder, token, progress));
            case PackageImport import:
                return new(ExchangeV1Import.TryRun(data, import.Archive, token, progress), CanReload: true);
            case AnimationPreview preview:
                var images = RuntimePrimitives.ExistingPath(Path.GetFullPath(Path.Combine(data, "images")));
                var path = LibraryImagePaths.Validate(images, [preview.ImagePath], token)[0];
                if (NativeWebp.Available)
                {
                    using var original = QqCacheScanner.Open(path);
                    if (NativeWebp.IsWebp(original))
                    {
                        var frames = NativeWebp.Preview(NativeWebp.Read(original, token), preview.Pixels, token);
                        return new(new(0, 0, 0, null, null, null, null,
                            Animation: frames is null ? null : new(null, 0, frames)));
                    }
                }
                return ApngDecoder.TryPreview(path, preview.Pixels, token, out var animation)
                    ? new(new(0, 0, 0, null, null, null, null, Animation: animation))
                    : default;
            case CacheCommand { Source: CacheSource.Qq } cache:
                if (cache.Operation is CacheOperation.Discover or CacheOperation.Scan)
                    return new(QqCacheScanner.TryRun(cache, token, progress));
                var qq = QqStickerOperations.Run(data, cache, token, progress);
                return new(qq, CanReload: cache.Operation == CacheOperation.Import && qq is { Error: null });
            case WallpaperChange change:
                var wallpaper = ManagedWallpaper.TryRun(data, change.Source, token);
                return new(wallpaper, CanReload: wallpaper is { Error: null });
            default:
                return default;
        }
    }
}
