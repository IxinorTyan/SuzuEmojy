using System.IO;

namespace SuzuEmojy.Windows;

internal sealed record MisplacedLibrary(string Source, string Target);

internal static class StartupLibraryMigration
{
    internal static MisplacedLibrary? FindMisplaced(WindowsInstall install, LibrarySnapshot library, bool autostart, bool customData)
    {
        if (autostart || customData || install.Launcher is null || HasContents(library)) return null;
        var source = Path.Combine(install.Root, PortableLayout.DataDirectory);
        return LibrarySnapshotReader.HasImages(source) ? new(source, install.Data) : null;
    }

    internal static bool ShouldReportMaintenance(string data, LibrarySnapshot library, bool refurbish) =>
        HasContents(library) && (refurbish || !NativeLibraryMaintenance.HasRun(data));

    private static bool HasContents(LibrarySnapshot library) => library.Images.Length != 0 || library.Categories.Length != 0;
}
