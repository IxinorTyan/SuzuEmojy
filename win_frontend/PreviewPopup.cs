using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SuzuEmojy.Windows.Controls;
using Forms = System.Windows.Forms;

namespace SuzuEmojy.Windows;

internal sealed class PreviewPopup : IDisposable
{
    private const int ExtendedStyle = -20, TransparentStyle = 0x20;
    private readonly Window owner;
    private readonly DispatcherTimer delay;
    private readonly FilePreviewLoader media;
    private readonly Popup popup;
    private readonly StickerPreview content = new();
    private Sticker? candidate;
    private Button? target;
    private bool fadingOut;

    internal PreviewPopup(Window owner, LibrarySnapshot library, LibraryCommands? commands = null)
        : this(owner, commands) =>
        Refresh(library.Number("preview_size", 320, 80, 800), library.Number("preview_delay", 500, 0, 5000));

    internal PreviewPopup(Window owner, LibraryCommands? commands)
    {
        this.owner = owner;
        media = new(content.Picture, commands);
        delay = new DispatcherTimer();
        delay.Tick += Open;
        popup = new Popup {
            AllowsTransparency = true, Placement = PlacementMode.Custom, IsHitTestVisible = false,
            Focusable = false, StaysOpen = true, PopupAnimation = PopupAnimation.None,
            Child = content, PlacementTarget = owner,
        };
        popup.Opened += (_, _) =>
        {
            // IsHitTestVisible only applies to the WPF tree, not the layered popup HWND.
            var hwnd = ((HwndSource)PresentationSource.FromVisual(content)!).Handle;
            SetWindowLongW(hwnd, ExtendedStyle, GetWindowLongW(hwnd, ExtendedStyle) | TransparentStyle);
        };
        owner.LocationChanged += OwnerMoved;
        owner.StateChanged += OwnerMoved;
        owner.IsVisibleChanged += OwnerAvailabilityChanged;
        owner.IsEnabledChanged += OwnerAvailabilityChanged;
        owner.PreviewMouseWheel += ScrollPreview;
        FluentMotion.Observe(owner, () =>
        {
            if (!FluentMotion.Enabled(owner))
            {
                if (fadingOut) Hide();
                else if (popup.IsOpen) SetOpacity(1);
            }
        });
    }

    internal Popup Surface => popup;

    internal void Refresh(int size, int delayMilliseconds)
    {
        content.FontFamily = owner.FontFamily;
        var interval = TimeSpan.FromMilliseconds(delayMilliseconds);
        if (delay.Interval != interval) delay.Interval = interval;
        content.Configure(size, owner.Resources);
    }

    internal void Schedule(Sticker item, Button card)
    {
        HideHover();
        candidate = item;
        target = card;
        delay.Start();
    }

    internal void LeaveCard(Button card)
    {
        if (ReferenceEquals(target, card)) HideHover();
    }

    private async void Open(object? sender, EventArgs e)
    {
        delay.Stop();
        if (candidate is not Sticker item || target is not { } card || !CanShow(card))
        {
            HideHover();
            return;
        }
        int pixels = (int)Math.Ceiling(content.PictureSide * VisualTreeHelper.GetDpi(owner).PixelsPerDip);
        await media.Load(item.Path, pixels, source =>
        {
            if (!CanShow(card)) { HideHover(); return; }
            if (source is not null) Show(item, source);
        });
    }

    private void Show(Sticker item, ImageSource source)
    {
        if (popup.IsOpen && !fadingOut) return; // Animated frames keep the existing anchor.
        var cursor = Forms.Cursor.Position;
        var work = Forms.Screen.FromPoint(cursor).WorkingArea;
        ShowAt(item, source, new Point(cursor.X, cursor.Y), new Rect(work.X, work.Y, work.Width, work.Height));
    }

    internal void ShowAt(Sticker item, ImageSource source, Point cursor, Rect work)
    {
        var dpi = VisualTreeHelper.GetDpi(owner);
        content.MaxHeight = Math.Floor(work.Height / dpi.DpiScaleY);
        content.ShowSticker(item, source, media.Details);
        var placement = new HoverPreviewPlacement(cursor, work, Math.Ceiling(15 * dpi.DpiScaleX));
        content.LayoutTransform = Transform.Identity;
        content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var desired = new Size(Math.Ceiling(content.DesiredSize.Width * dpi.DpiScaleX),
            Math.Ceiling(content.DesiredSize.Height * dpi.DpiScaleY));
        var scale = placement.FitScale(desired);
        if (scale < 1) content.LayoutTransform = new ScaleTransform(scale, scale);
        // A fast move between cards can reopen the same HWND before WPF destroys it.
        content.UpdateLayout();

        // Keep one anchor for the lifetime of this hover, on the pointer's monitor.
        popup.CustomPopupPlacementCallback = (size, _, _) => [new(placement.Offset(size), PopupPrimaryAxis.None)];
        popup.PlacementRectangle = new Rect(owner.PointFromScreen(cursor), new Size(0, 0));
        fadingOut = false;
        int duration = FluentMotion.SurfaceDuration(owner);
        bool animate = duration != 0 && FluentMotion.VisibleMotion(owner);
        if (!popup.IsOpen) SetOpacity(animate ? 0 : 1);
        popup.IsOpen = true;
        FluentMotion.Fade(content, 1, duration, animate);
    }

    // The popup passes pointer events through, so scroll from the hovered card.
    private void ScrollPreview(object sender, MouseWheelEventArgs e)
    {
        if (!popup.IsOpen || target?.IsMouseOver != true || Keyboard.Modifiers != ModifierKeys.None ||
            content.Scroller.ScrollableHeight <= 0) return;
        content.Scroller.ScrollToVerticalOffset(content.Scroller.VerticalOffset - e.Delta * 0.4);
        e.Handled = true;
    }

    private bool CanShow(Button card) => CanOpen(owner.IsVisible && owner.IsEnabled, owner.WindowState,
        card is { IsMouseOver: true, IsVisible: true, IsEnabled: true },
        Mouse.LeftButton == MouseButtonState.Pressed || Mouse.RightButton == MouseButtonState.Pressed ||
        Mouse.MiddleButton == MouseButtonState.Pressed);

    // A background window can still be under the pointer. The passive popup never activates it.
    internal static bool CanOpen(bool ownerAvailable, WindowState state, bool cardHovered, bool mousePressed) =>
        ownerAvailable && state != WindowState.Minimized && cardHovered && !mousePressed;

    internal void HideHover()
    {
        StopCandidate();
        if (!popup.IsOpen || !FluentMotion.VisibleMotion(owner)) { CloseSurface(); return; }
        if (fadingOut) return;
        fadingOut = true;
        FluentMotion.Fade(content, 0, FluentMotion.SurfaceDuration(owner), true, CloseSurface);
    }

    internal void Hide()
    {
        StopCandidate();
        CloseSurface();
    }

    private void CloseSurface()
    {
        fadingOut = false;
        popup.IsOpen = false;
        SetOpacity(0);
        content.Picture.Source = null;
    }

    private void SetOpacity(double opacity) => FluentMotion.Fade(content, opacity, 0, false);

    private void StopCandidate()
    {
        delay.Stop();
        media.Stop(restoreStill: false);
        candidate = null;
        target = null;
    }

    private void OwnerMoved(object? sender, EventArgs e) => Hide();
    private void OwnerAvailabilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) Hide();
    }

    public void Dispose()
    {
        owner.LocationChanged -= OwnerMoved;
        owner.StateChanged -= OwnerMoved;
        owner.IsVisibleChanged -= OwnerAvailabilityChanged;
        owner.IsEnabledChanged -= OwnerAvailabilityChanged;
        owner.PreviewMouseWheel -= ScrollPreview;
        Hide();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint window, int index, int value);
}
