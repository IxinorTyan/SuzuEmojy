using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SuzuEmojy.Windows.Controls;

// Inherited from each window. System reduced-motion preferences still apply.
internal static class FluentMotion
{
    private static readonly SineEase SurfaceEasing = new() { EasingMode = EasingMode.EaseInOut };
    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, DoubleAnimation>> Transitions = new();

    static FluentMotion() => SurfaceEasing.Freeze();

    internal static readonly DependencyProperty DisabledProperty = DependencyProperty.RegisterAttached(
        "Disabled", typeof(bool), typeof(FluentMotion), new FrameworkPropertyMetadata(false,
            FrameworkPropertyMetadataOptions.Inherits, (sender, _) => (sender.GetValue(MotionChangedProperty) as Action)?.Invoke()));
    internal static readonly DependencyProperty SurfaceDurationProperty = DependencyProperty.RegisterAttached(
        "SurfaceDuration", typeof(int), typeof(FluentMotion), new FrameworkPropertyMetadata(
            LibrarySnapshot.DefaultSurfaceDuration, FrameworkPropertyMetadataOptions.Inherits));
    private static readonly DependencyProperty MotionChangedProperty = DependencyProperty.RegisterAttached(
        "MotionChanged", typeof(Action), typeof(FluentMotion), new PropertyMetadata(null));

    internal static void Observe(DependencyObject host, Action action) =>
        host.SetValue(MotionChangedProperty, (host.GetValue(MotionChangedProperty) as Action) + action);

    internal static bool Enabled(DependencyObject host) => !(bool)host.GetValue(DisabledProperty) && SystemParameters.ClientAreaAnimation;
    internal static bool VisibleMotion(FrameworkElement host) => host.IsLoaded && host.IsVisible && Enabled(host);
    internal static int SurfaceDuration(DependencyObject host) => (int)host.GetValue(SurfaceDurationProperty);

    internal static DoubleAnimation Ease(double from, double to, int ms, EasingMode easing = EasingMode.EaseOut) => new(from, to, TimeSpan.FromMilliseconds(ms))
    {
        FillBehavior = FillBehavior.Stop, EasingFunction = new CubicEase { EasingMode = easing }
    };

    internal static void Fade(UIElement element, double to, int ms, bool animate, Action? finished = null) =>
        Transition(element, UIElement.OpacityProperty, element.BeginAnimation, to, ms, animate, finished);

    internal static void Animate(Animatable target, DependencyProperty property, double to, int ms, bool animate) =>
        Transition(target, property, target.BeginAnimation, to, ms, animate, null);

    internal static void Slide(TranslateTransform offset, Vector to, int ms, bool animate)
    {
        Animate(offset, TranslateTransform.XProperty, to.X, ms, animate);
        Animate(offset, TranslateTransform.YProperty, to.Y, ms, animate);
    }

    private static void Transition(DependencyObject target, DependencyProperty property,
        Action<DependencyProperty, AnimationTimeline?> begin, double to, int ms, bool animate, Action? finished)
    {
        double from = (double)target.GetValue(property);
        if (!animate || ms == 0 || from == to)
        {
            if (Transitions.TryGetValue(target, out var previous)) previous.Remove(property);
            Commit(to);
            finished?.Invoke();
            return;
        }

        // Keep the current frame as the base value until the clock commits its
        // end frame. A reversal consequently starts at the value on screen.
        var active = Transitions.GetOrCreateValue(target);
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
            { FillBehavior = FillBehavior.HoldEnd, EasingFunction = SurfaceEasing };
        active[property] = animation;
        Commit(from);
        animation.Completed += (_, _) =>
        {
            if (!active.TryGetValue(property, out var current) || current != animation) return;
            active.Remove(property);
            Commit(to);
            finished?.Invoke();
        };
        begin(property, animation);

        void Commit(double value)
        {
            // These channels are owned by motion, not data-bound. Set a local
            // base so clearing a WPF clock cannot restore a coerced style value.
            target.SetValue(property, value);
            begin(property, null);
        }
    }

    private static readonly DependencyProperty PressedProperty = DependencyProperty.RegisterAttached(
        "Pressed", typeof(bool), typeof(FluentMotion), new PropertyMetadata(false, (sender, _) =>
        {
            if (sender is FrameworkElement visual) UpdatePress(visual, VisibleMotion(visual));
        }));

    internal static void Press(System.Windows.Controls.Primitives.ButtonBase button, FrameworkElement visual)
    {
        visual.RenderTransformOrigin = new Point(.5, .5);
        visual.RenderTransform = new ScaleTransform(1, 1);
        System.Windows.Data.BindingOperations.SetBinding(visual, PressedProperty,
            new System.Windows.Data.Binding("IsPressed") { Source = button, Mode = System.Windows.Data.BindingMode.OneWay });
        Observe(visual, () => UpdatePress(visual, false));
        visual.IsVisibleChanged += (_, _) => UpdatePress(visual, false);
    }

    private static void UpdatePress(FrameworkElement visual, bool animate)
    {
        if (visual.RenderTransform is not ScaleTransform scale) return;
        double to = (bool)visual.GetValue(PressedProperty) ? .97 : 1;
        // Keep a static pressed state when motion is disabled, without shrinking the hit target.
        if (!Enabled(visual)) to = 1;
        foreach (var axis in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty })
        {
            double from = (double)scale.GetValue(axis);
            scale.BeginAnimation(axis, null);
            scale.SetCurrentValue(axis, to);
            if (animate && Math.Abs(from - to) > .001)
                scale.BeginAnimation(axis, Ease(from, to, 90));
        }
    }

    // Paint only a themed overlay; hit boxes and layout never move under the pointer.
    internal static void Hover(FrameworkElement hit, FrameworkElement overlay)
    {
        void Update(bool animate) => Fade(overlay,
            hit.IsEnabled && hit.IsMouseOver ? 1 : 0, 125,
            animate && VisibleMotion(hit));
        hit.MouseEnter += (_, _) => Update(true);
        hit.MouseLeave += (_, _) => Update(true);
        hit.IsEnabledChanged += (_, _) => Update(false);
        hit.IsVisibleChanged += (_, _) => Update(false);
        Observe(hit, () => Update(false));
        Update(false);
    }
}

// Expand/collapse a surface without changing its hit region mid-animation.
// Its owner decides when it should actually be attached/visible.
internal sealed class MotionReveal(FrameworkElement policy, FrameworkElement surface, Func<Vector>? hiddenOffset = null,
    int? enterMilliseconds = null, int? exitMilliseconds = null)
{
    private readonly TranslateTransform offset = new();
    private bool visible;
    private Action? finishHide;
    private Vector HiddenOffset => hiddenOffset?.Invoke() ?? new Vector(0, 5);

    internal void Show(Action show, bool restart = false)
    {
        if (visible && !restart) return;
        visible = true;
        surface.RenderTransform = offset;
        if (finishHide is null || restart)
        {
            FluentMotion.Fade(surface, 0, 0, false);
            FluentMotion.Slide(offset, HiddenOffset, 0, false);
        }
        finishHide = null;
        show();
        bool animated = FluentMotion.VisibleMotion(policy);
        int duration = enterMilliseconds ?? FluentMotion.SurfaceDuration(policy);
        FluentMotion.Slide(offset, default, duration, animated);
        FluentMotion.Fade(surface, 1, duration, animated);
    }

    internal void Hide(Action hide, bool immediate = false)
    {
        if (!visible && finishHide is null) { hide(); return; }
        if (!visible && !immediate) return;
        visible = false;
        finishHide = hide;
        bool animated = !immediate && FluentMotion.VisibleMotion(policy);
        int duration = exitMilliseconds ?? FluentMotion.SurfaceDuration(policy);
        FluentMotion.Slide(offset, HiddenOffset, duration, animated);
        FluentMotion.Fade(surface, 0, duration, animated, CompleteHide);
    }

    internal void Snap()
    {
        FluentMotion.Fade(surface, visible ? 1 : 0, 0, false);
        FluentMotion.Slide(offset, visible ? default : HiddenOffset, 0, false);
        CompleteHide();
    }

    private void CompleteHide()
    {
        if (visible) return;
        var complete = finishHide;
        finishHide = null;
        complete?.Invoke();
    }
}

// Fade only the incoming surface. Capturing and blending an outgoing page
// makes navigation wait for a full-window bitmap to render on the UI thread.
internal sealed class PageMotion
{
    private readonly FrameworkElement surface;

    internal PageMotion(FrameworkElement surface)
    {
        this.surface = surface;
        FluentMotion.Observe(surface, Reset);
        surface.Unloaded += (_, _) => Reset();
    }

    internal void Show(bool animate = true)
    {
        if (animate && FluentMotion.VisibleMotion(surface))
        {
            FluentMotion.Fade(surface, .86, 0, false);
            FluentMotion.Fade(surface, 1, FluentMotion.SurfaceDuration(surface), true);
        }
        else Reset();
    }

    internal void Reset() => FluentMotion.Fade(surface, 1, 0, false);
}
