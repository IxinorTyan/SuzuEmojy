using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SuzuEmojy.Windows.Controls;
using Forms = System.Windows.Forms;

namespace SuzuEmojy.Windows;

internal sealed class PreviewPopup : IDisposable
{
    internal const int HoverExitMilliseconds = 165;
    private const int ExtendedStyle = -20, TransparentStyle = 0x20;
    private readonly Window owner;
    private readonly DispatcherTimer delay;
    private readonly GifPlayback playback;
    private readonly ThumbnailDecoder thumbnails = new(1);
    private readonly Popup popup;
    private readonly StickerPreview content = new();
    private Sticker? candidate;
    private Button? target;
    private CancellationTokenSource? stillRequest;
    private int motionRevision;
    private bool fadingOut;

    internal PreviewPopup(Window owner, LibrarySnapshot library, LibraryCommands? commands = null)
    {
        this.owner = owner;
        playback = new(commands);
        delay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(library.Number("preview_delay", 500, 0, 5000)) };
        delay.Tick += Open;
        content.FontFamily = owner.FontFamily;
        content.Configure(library, owner.Resources);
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

    internal void Refresh(LibrarySnapshot library)
    {
        content.FontFamily = owner.FontFamily;
        var interval = TimeSpan.FromMilliseconds(library.Number("preview_delay", 500, 0, 5000));
        if (delay.Interval != interval) delay.Interval = interval;
        content.Configure(library, owner.Resources);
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
        using var request = new CancellationTokenSource();
        stillRequest = request;
        try
        {
            var source = await thumbnails.LoadAsync(item.Path, pixels, request.Token);
            if (request.IsCancellationRequested) return;
            if (!CanShow(card)) { HideHover(); return; }
            if (source is not null) Show(item, source);
            playback.Play(content.Picture, item.Path, pixels, () =>
            {
                if (!ReferenceEquals(candidate, item) || !ReferenceEquals(target, card)) return;
                if (!CanShow(card)) { HideHover(); return; }
                if (content.Picture.Source is { } decoded) Show(item, decoded);
            });
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (ReferenceEquals(stillRequest, request)) stillRequest = null; }
    }

    private void Show(Sticker item, ImageSource source)
    {
        if (popup.IsOpen && !fadingOut) return; // Animated frames keep the existing anchor.
        if (fadingOut) CloseSurface();
        var cursor = Forms.Cursor.Position;
        var work = Forms.Screen.FromPoint(cursor).WorkingArea;
        ShowAt(item, source, new Point(cursor.X, cursor.Y), new Rect(work.X, work.Y, work.Width, work.Height));
    }

    internal void ShowAt(Sticker item, ImageSource source, Point cursor, Rect work)
    {
        content.ShowSticker(item, source);
        var dpi = VisualTreeHelper.GetDpi(owner);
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
        popup.PlacementRectangle = new Rect(owner.PointFromScreen(cursor), new Size(0, 0));
        popup.CustomPopupPlacementCallback = (size, _, _) => [new(placement.Offset(size), PopupPrimaryAxis.None)];
        ++motionRevision;
        fadingOut = false;
        bool animate = FluentMotion.VisibleMotion(owner);
        SetOpacity(1);
        if (animate) content.BeginAnimation(UIElement.OpacityProperty, FluentMotion.Ease(0, 1, 100));
        popup.IsOpen = true;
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
        int current = ++motionRevision;
        double opacity = content.Opacity;
        SetOpacity(0);
        if (opacity <= .001) { CloseSurface(); return; }
        var fade = FluentMotion.Ease(opacity, 0, HoverExitMilliseconds, EasingMode.EaseInOut);
        fade.Completed += (_, _) =>
        {
            if (current == motionRevision) CloseSurface();
        };
        content.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    internal void Hide()
    {
        StopCandidate();
        CloseSurface();
    }

    private void CloseSurface()
    {
        ++motionRevision;
        fadingOut = false;
        popup.IsOpen = false;
        SetOpacity(0);
        content.Picture.Source = null;
    }

    private void SetOpacity(double opacity)
    {
        content.BeginAnimation(UIElement.OpacityProperty, null);
        // The child is reparented to a separate HWND; keep the opacity base value local.
        content.Opacity = opacity;
    }

    private void StopCandidate()
    {
        delay.Stop();
        stillRequest?.Cancel();
        stillRequest = null;
        playback.Stop(restoreStill: false);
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
        Hide();
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int SetWindowLongW(nint window, int index, int value);
}
