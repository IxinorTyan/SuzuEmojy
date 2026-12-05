using System.Windows;
using System.Windows.Media;

namespace SuzuEmojy.Windows.Controls;

// The switch keeps the same rail and hit target while its knob slides.
public static class SwitchMotion
{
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
            FluentMotion.Observe(knob, () => Update(knob, offset, false));
            knob.IsVisibleChanged += (_, _) => Update(knob, offset, false);
        }
        Update(knob, offset, FluentMotion.VisibleMotion(knob));
    }

    private static void Update(FrameworkElement knob, TranslateTransform offset, bool animate)
    {
        // 41 DIP rail minus two border pixels, 12 DIP knob and two 4 DIP margins.
        FluentMotion.Slide(offset, new Vector(GetChecked(knob) ? 19 : 0, 0), 120, animate);
    }
}
