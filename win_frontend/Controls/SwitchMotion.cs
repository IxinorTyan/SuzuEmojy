using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SuzuEmojy.Windows.Controls;

// The switch keeps the same rail and hit target while its knob slides.
public static class SwitchMotion
{
    // 41 DIP rail minus two border pixels, a 12 DIP knob and two 4 DIP margins.
    private const double Travel = 19;
    public static readonly DependencyProperty CheckedProperty = DependencyProperty.RegisterAttached(
        "Checked", typeof(bool), typeof(SwitchMotion), new PropertyMetadata(false, OnCheckedChanged));

    public static bool GetChecked(DependencyObject target) => (bool)target.GetValue(CheckedProperty);
    public static void SetChecked(DependencyObject target, bool value) => target.SetValue(CheckedProperty, value);

    private static void OnCheckedChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not FrameworkElement knob) return;
        if (knob.RenderTransform is not TranslateTransform offset)
        {
            offset = new TranslateTransform();
            knob.RenderTransform = offset;
            FluentMotion.Observe(knob, Snap);
            knob.IsVisibleChanged += (_, _) => Snap();
        }

        // IsChecked places the knob at its final edge in the template. Animate only
        // the difference from the current visual position back to that fixed edge.
        double from = offset.X + ((bool)args.NewValue ? -Travel : Travel);
        Snap();
        if (!FluentMotion.VisibleMotion(knob) || Math.Abs(from) < .001) return;
        var clock = FluentMotion.Ease(from, 0, 120).CreateClock();
        offset.ApplyAnimationClock(TranslateTransform.XProperty, clock);
        clock.Controller!.SeekAlignedToLastTick(TimeSpan.Zero, TimeSeekOrigin.BeginTime);

        void Snap() => offset.BeginAnimation(TranslateTransform.XProperty, null);
    }
}
