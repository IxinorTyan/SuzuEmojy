using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SuzuEmojy.Windows.Controls;
using SuzuEmojy.Windows.Desktop;

internal static class PanelFrameTests
{
    // No wake trace: the frame gate must work without diagnostic sampling driving renders.
    internal static async Task Run()
    {
        var surface = new Border { Background = Brushes.Black };
        var window = new Window
        {
            Content = surface, Width = 120, Height = 100, Left = -10000, Top = -10000,
            AllowsTransparency = true, WindowStyle = WindowStyle.None,
            Background = Brushes.Transparent, ShowInTaskbar = false
        };
        surface.SetValue(FluentMotion.SurfaceDurationProperty, 0);
        var lifecycle = new PanelWindowLifecycle(window, surface, () => Task.CompletedTask);
        var frames = new HashSet<TimeSpan>();
        bool sampling = false;
        void Sample(object? sender, EventArgs e)
        {
            if (sampling) frames.Add(((RenderingEventArgs)e).RenderingTime);
        }
        // Register before the lifecycle gate so assertions see every pre-draw callback.
        CompositionTarget.Rendering += Sample;
        try
        {
            for (int trial = 0; trial < 5; trial++)
            {
                frames.Clear();
                sampling = true;
                await lifecycle.Show();
                Require(window.IsVisible && surface.Opacity == 1 && frames.Count >= 2,
                    "Reveal must cross two distinct pre-draw callbacks, not treat the first as a submitted frame.");
                frames.Clear();
                lifecycle.Dismiss();
                Require(window.IsVisible && surface.Opacity == 0,
                    "A snapped exit must leave the transparent HWND alive for rendering.");
                await Until(() => !window.IsVisible);
                Require(frames.Count >= 2, "Native hide must not cut off the first transparent render cycle.");
                sampling = false;
            }

            // Cancel a wake after its first frame; no late callback may reveal it.
            frames.Clear();
            sampling = true;
            var abandoned = lifecycle.Show();
            await Until(() => frames.Count >= 1);
            lifecycle.Dismiss();
            await abandoned;
            await Until(() => !window.IsVisible);
            Require(surface.Opacity == 0, "Cancelling frame preparation must not reveal a dismissed panel.");

            await lifecycle.Show();
            lifecycle.Dismiss();
            frames.Clear();
            await Until(() => frames.Count >= 1);
            await lifecycle.Show();
            await Task.Delay(100);
            Require(window.IsVisible && surface.Opacity == 1,
                "Reversing an exit between render cycles must cancel the previous native hide.");

            // Two replacements before rendering exercise superseded pending dispatcher callbacks.
            for (int trial = 0; trial < 5; trial++)
            {
                lifecycle.Dismiss();
                var first = lifecycle.Show();
                lifecycle.Dismiss();
                var last = lifecycle.Show();
                await Task.WhenAll(first, last);
                await Task.Delay(50);
                Require(window.IsVisible && surface.Opacity == 1,
                    "Only the latest wake may finish after rapid zero-duration toggles.");
            }

            window.WindowState = WindowState.Minimized;
            await lifecycle.Show();
            Require(window.WindowState == WindowState.Normal && window.IsVisible && surface.Opacity == 1,
                "Restoring a minimized panel must prepare its transparent frame before revealing it.");

            lifecycle.Dismiss();
            await Until(() => !window.IsVisible);
            surface.SetValue(FluentMotion.SurfaceDurationProperty, 100);
            surface.SetValue(FluentMotion.DisabledProperty, true);
            await lifecycle.Show();
            Require(window.IsVisible && surface.Opacity == 1 && !surface.HasAnimatedProperties,
                "Reduced motion must preserve the frame gate without introducing an animation clock.");
            lifecycle.Dismiss();
            await Until(() => !window.IsVisible);
            Console.WriteLine("Panel frame gate: repeated wake/exit and cancelled frame waits passed (WPF timing, not desktop pixels).");
        }
        finally
        {
            CompositionTarget.Rendering -= Sample;
            window.Close();
        }
    }

    private static async Task Until(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            Require(clock.Elapsed < TimeSpan.FromSeconds(3), "Timed out waiting for a panel frame.");
            await Task.Delay(1);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
