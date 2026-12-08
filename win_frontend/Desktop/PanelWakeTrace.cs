using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

namespace SuzuEmojy.Windows.Desktop;

// Opt-in wake audit: buffer this application's events, never capture the screen or clipboard.
internal sealed class PanelWakeTrace(string directory)
{
    internal static PanelWakeTrace? Current { get; set; }
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Queue<string> rows = new();

    internal Action<string> Watch(Window panel, FrameworkElement surface, Func<Task> ready, Func<string> phase)
    {
        TimeSpan until = default;
        bool sampling = false, closed = false;
        panel.Activated += (_, _) => Mark("Activated");
        panel.Deactivated += (_, _) => Mark("Deactivated");
        panel.IsVisibleChanged += (_, _) => Mark("IsVisibleChanged");
        panel.StateChanged += (_, _) => Mark("StateChanged");
        panel.SizeChanged += (_, _) => Mark("SizeChanged");
        panel.LocationChanged += (_, _) => Mark("LocationChanged");
        panel.Closed += (_, _) => { closed = true; StopFrames(); };
        return Mark;

        void Mark(string name)
        {
            if (closed) return;
            Write(name);
            until = clock.Elapsed + TimeSpan.FromMilliseconds(800);
            if (sampling) return;
            sampling = true;
            CompositionTarget.Rendering += Sample;
        }

        void Sample(object? sender, EventArgs e)
        {
            if (clock.Elapsed >= until) { StopFrames(); return; }
            Write("WpfFrame");
        }

        void StopFrames()
        {
            CompositionTarget.Rendering -= Sample;
            sampling = false;
        }

        void Write(string name)
        {
            var (wallpaper, cards) = panel switch
            {
                MainWindow main => (main.Wallpaper.HasImage, main.Gallery.LoadedThumbnails),
                QuickPanel quick => (quick.Wallpaper.HasImage, quick.Gallery.LoadedThumbnails),
                _ => (false, 0)
            };
            var dpi = VisualTreeHelper.GetDpi(surface).PixelsPerDip;
            rows.Enqueue(FormattableString.Invariant(
                $"{clock.Elapsed.TotalMilliseconds:F2}\t{panel.GetType().Name}\t{name}\t{phase()}\t{panel.IsVisible}\t{panel.IsActive}\t{panel.WindowState}\t{surface.Opacity:F4}\t{ready().IsCompleted}\t{wallpaper}\t{cards}\t{panel.ActualWidth:F1}x{panel.ActualHeight:F1}\t{dpi:F2}"));
            if (rows.Count > 4000) rows.Dequeue();
        }
    }

    internal void Save()
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"panel-wake-{stamp}.tsv");
        try
        {
            using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew));
            writer.WriteLine("ms\tpanel\tevent\tphase/revision\tvisible\tactive\tstate\talpha\twallpaperReady\twallpaperVisible\tloadedThumbnails\tsize\tdpiScale");
            foreach (var row in rows) writer.WriteLine(row);
        }
        catch (IOException error) { Trace.TraceWarning("Could not save the panel wake audit: {0}", error.Message); }
        catch (UnauthorizedAccessException error) { Trace.TraceWarning("Could not save the panel wake audit: {0}", error.Message); }
    }
}
