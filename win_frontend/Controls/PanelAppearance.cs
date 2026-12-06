using System.Windows;
using System.Windows.Media;

namespace SuzuEmojy.Windows.Controls;

// Only the main gallery supplies the pending tone from its live sliders.
internal sealed class PanelAppearance(Window window, WallpaperSurface wallpaper, PreviewPopup preview)
{
    private State? applied;
    private Tone? appliedTone;
    internal bool Dark => applied!.Dark;

    internal void Apply(LibrarySnapshot library, LibrarySnapshot? liveTone = null)
    {
        bool dark = library.Dark;
        var next = new State(dark, library.Theme(dark), FluentTheme.InterfaceFont(library),
            library.Flag("disable_animations", false), library.SurfaceDuration, library.Wallpaper,
            library.Number("preview_size", 320, 80, 800), library.Number("preview_delay", 500, 0, 5000));
        var previous = applied;
        applied = next;
        bool paletteChanged = previous is null || previous.Dark != next.Dark || previous.Palette != next.Palette;
        bool fontChanged = previous?.Font != next.Font;
        if (paletteChanged) FluentTheme.ApplyPalette(window, next.Dark, next.Palette);
        if (fontChanged) window.FontFamily = next.Font;
        if (previous?.SurfaceDuration != next.SurfaceDuration)
            window.SetValue(FluentMotion.SurfaceDurationProperty, next.SurfaceDuration);
        if (previous?.DisableAnimations != next.DisableAnimations)
            window.SetValue(FluentMotion.DisabledProperty, next.DisableAnimations);
        ApplyTone(liveTone ?? library);
        if (previous is null || previous.Wallpaper != next.Wallpaper) wallpaper.ShowImage(next.Wallpaper);
        if (paletteChanged || fontChanged || previous?.PreviewSize != next.PreviewSize || previous.PreviewDelay != next.PreviewDelay)
            preview.Refresh(next.PreviewSize, next.PreviewDelay);
    }

    internal void ApplyTone(LibrarySnapshot library)
    {
        var tone = new Tone(library.Number(WallpaperSurface.BlurKey, 0, 0, WallpaperSurface.MaxBlur),
            library.Number(WallpaperSurface.BrightnessKey, 0, -WallpaperSurface.MaxBrightness, WallpaperSurface.MaxBrightness),
            library.Number(WallpaperSurface.OverlayOpacityKey, WallpaperSurface.DefaultOpacity, 0, WallpaperSurface.MaxOpacity));
        if (appliedTone == tone) return;
        appliedTone = tone;
        wallpaper.ApplyTone(tone.Blur, tone.Brightness, tone.Opacity);
    }

    private sealed record State(bool Dark, Colors Palette, FontFamily Font, bool DisableAnimations, int SurfaceDuration,
        WallpaperAsset? Wallpaper, int PreviewSize, int PreviewDelay);
    private readonly record struct Tone(int Blur, int Brightness, int Opacity);
}
