using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows.Controls;

// Animate from the position currently on screen to the new layout, without relayout on each frame.
internal static class TileMotion
{
    private static readonly QuadraticEase Settle = new() { EasingMode = EasingMode.EaseOut };

    static TileMotion() => Settle.Freeze();

    internal static void Enter(UIElement tile) =>
        tile.BeginAnimation(UIElement.OpacityProperty, Ease(.24, 1, 220));

    internal static void Arrive(UIElement accent)
    {
        var pulse = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        pulse.KeyFrames.Add(new DiscreteDoubleKeyFrame(.10, TimeSpan.Zero));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(.26, TimeSpan.FromMilliseconds(80), Settle));
        pulse.KeyFrames.Add(new EasingDoubleKeyFrame(0, TimeSpan.FromMilliseconds(340), Settle));
        accent.BeginAnimation(UIElement.OpacityProperty, pulse);
    }

    internal static void Exit(FrameworkElement ghost, Action finished)
    {
        const int duration = 185;
        var scale = new ScaleTransform(.975, .975);
        ghost.RenderTransform = scale;
        var fade = Ease(ghost.Opacity, 0, duration);
        fade.Completed += (_, _) => finished();
        ghost.SetCurrentValue(UIElement.OpacityProperty, 0d);
        ghost.BeginAnimation(UIElement.OpacityProperty, fade);
        Move(scale, ScaleTransform.ScaleXProperty, 1, .975, duration);
        Move(scale, ScaleTransform.ScaleYProperty, 1, .975, duration);
    }

    internal static BitmapSource Capture(FrameworkElement tile)
    {
        var size = tile.RenderSize;
        var dpi = VisualTreeHelper.GetDpi(tile);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
            drawing.DrawRectangle(new VisualBrush(tile), null, new Rect(size));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi.DpiScaleX),
            (int)Math.Ceiling(size.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    internal static Rect LayoutBounds(UIElement tile)
    {
        if (tile.RenderSize.Width <= 0 || tile.RenderSize.Height <= 0) return Rect.Empty;
        var position = VisualTreeHelper.GetOffset(tile);
        return new Rect(new Point(position.X, position.Y), tile.RenderSize);
    }

    internal static Rect VisualBounds(UIElement tile, Rect layout)
    {
        if (layout.IsEmpty || tile.RenderTransform is not TransformGroup pose) return layout;
        var visual = pose.TransformBounds(new Rect(layout.Size));
        visual.Offset(layout.Location.X, layout.Location.Y);
        return visual;
    }

    internal static void Reflow(UIElement tile, Rect previous, Rect target, double offsetDelta, bool zoom = false)
    {
        if (previous.IsEmpty || target.IsEmpty || target.Width <= 0 || target.Height <= 0)
        {
            tile.RenderTransform = Transform.Identity;
            return;
        }
        previous.Offset(0, offsetDelta);
        if (previous == target)
        {
            tile.RenderTransform = Transform.Identity;
            return;
        }
        double dx = previous.X - target.X, dy = previous.Y - target.Y;
        double sx = previous.Width / target.Width, sy = previous.Height / target.Height;
        // Position the visual before the animation clock's first tick. The card
        // must never paint one frame at the destination and then jump backwards.
        var scale = new ScaleTransform(sx, sy);
        var translate = new TranslateTransform(dx, dy);
        var pose = new TransformGroup { Children = { scale, translate } };
        tile.RenderTransform = pose;
        int duration = zoom ? 145 : 250;
        bool completionAttached = false;
        Animate(translate, TranslateTransform.XProperty, dx, 0);
        Animate(translate, TranslateTransform.YProperty, dy, 0);
        Animate(scale, ScaleTransform.ScaleXProperty, sx, 1);
        Animate(scale, ScaleTransform.ScaleYProperty, sy, 1);
        if (!completionAttached) Snap();

        void Animate(Animatable transform, DependencyProperty property, double from, double to)
        {
            if (Math.Abs(from - to) < .0001) return;
            var animation = zoom ? FluentMotion.Ease(from, to, duration) : Ease(from, to, duration);
            animation.FillBehavior = FillBehavior.HoldEnd;
            if (!completionAttached)
            {
                animation.Completed += (_, _) => Snap();
                completionAttached = true;
            }
            transform.BeginAnimation(property, animation);
        }

        void Snap()
        {
            if (ReferenceEquals(tile.RenderTransform, pose)) tile.RenderTransform = Transform.Identity;
        }
    }

    private static void Move(Animatable target, DependencyProperty property, double from, double to, int ms) =>
        target.BeginAnimation(property, Ease(from, to, ms));

    private static DoubleAnimation Ease(double from, double to, int ms) => new(from, to, TimeSpan.FromMilliseconds(ms))
    { EasingFunction = Settle, FillBehavior = FillBehavior.Stop };

}

// Owns only temporary, detached visuals. Category switches may briefly keep them
// visible while the incoming thumbnails are cold; edits release them immediately.
internal sealed class TileExitLayer(Canvas surface)
{
    private readonly List<FrameworkElement> held = new();
    internal bool HasHeld => held.Count > 0;

    internal void Add(FrameworkElement ghost, Rect bounds, bool hold = false)
    {
        ghost.Width = bounds.Width;
        ghost.Height = bounds.Height;
        ghost.RenderTransformOrigin = new(.5, .5);
        Canvas.SetLeft(ghost, bounds.X);
        Canvas.SetTop(ghost, bounds.Y);
        surface.Children.Add(ghost);
        if (hold) held.Add(ghost);
        else Release(ghost);
    }

    internal void ReleaseHeld()
    {
        foreach (var ghost in held) Release(ghost);
        held.Clear();
    }

    private void Release(FrameworkElement ghost) => TileMotion.Exit(ghost, () => surface.Children.Remove(ghost));

    internal void Clear()
    {
        held.Clear();
        surface.Children.Clear();
    }
}
