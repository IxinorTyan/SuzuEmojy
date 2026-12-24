using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace SuzuEmojy.Windows.Controls;

public partial class WallpaperSurface : UserControl
{
    internal const string BlurKey = "wallpaper_blur";
    internal const string BrightnessKey = "wallpaper_brightness";
    internal const string OverlayOpacityKey = "wallpaper_overlay_opacity";
    internal const int MaxBlur = 40, MaxBrightness = 100, MaxOpacity = 100, DefaultOpacity = 20;
    private static readonly object loadGate = new();
    private static (WallpaperAsset Asset, WeakReference<Task<BitmapSource?>> Load)? sharedLoad;
    private WallpaperAsset? requested;
    private Task<BitmapSource?>? imageRequest;
    private int generation, displayedBlur, displayedBrightness, displayedOpacity;
    private bool released;
    private readonly BlurEffect blurEffect = new() { RenderingBias = RenderingBias.Performance };
    private readonly BitmapCache layerCache = new();
    private bool changingState;
    internal event Action<bool>? ImageVisibilityChanged;
    internal bool HasImage => Texture.Background is not null;
    internal Task ImageReady { get; private set; } = Task.CompletedTask;

    public static readonly DependencyProperty ClipRadiusProperty = DependencyProperty.Register(
        nameof(ClipRadius), typeof(double), typeof(WallpaperSurface),
        new PropertyMetadata(0d, (surface, _) => ((WallpaperSurface)surface).UpdateClip()));

    public double ClipRadius
    {
        get => (double)GetValue(ClipRadiusProperty);
        set => SetValue(ClipRadiusProperty, value);
    }

    public WallpaperSurface()
    {
        InitializeComponent();
        SizeChanged += (_, e) =>
        {
            UpdateClip();
            if (changingState) TransitionCrop(e.PreviousSize, e.NewSize);
            else StopTransition();
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) StopTransition(); };
        FluentMotion.Observe(this, StopTransition);
    }

    internal void OnWindowStateChanged(WindowState before, WindowState after)
    {
        changingState = before != WindowState.Minimized && after != WindowState.Minimized &&
            HasImage && FluentMotion.VisibleMotion(this) && SystemParameters.MinimizeAnimation;
        if (!changingState) StopTransition();
    }

    private void TransitionCrop(Size from, Size to)
    {
        var previous = Backdrop.RenderTransform as ScaleTransform;
        double x = previous?.ScaleX ?? 1, y = previous?.ScaleY ?? 1;
        StopTransition();
        if (Texture.Background is not ImageBrush brush || from.Width == 0 || from.Height == 0 ||
            to.Width == 0 || to.Height == 0) return;

        // UniformToFill fits the image to the texture including its blur overscan.
        double pad = 2 * displayedBlur;
        double Fit(Size size) => Math.Max((size.Width + pad) / brush.ImageSource.Width,
            (size.Height + pad) / brush.ImageSource.Height);
        double fit = Fit(to);
        double ratio = Fit(from) / fit;
        // Leave the blur kernel outside the visible crop even at the widest point.
        x = Math.Max(x * ratio * to.Width / from.Width, to.Width / (brush.ImageSource.Width * fit - pad));
        y = Math.Max(y * ratio * to.Height / from.Height, to.Height / (brush.ImageSource.Height * fit - pad));
        if (Math.Abs(x - 1) < .001 && Math.Abs(y - 1) < .001) return;

        // Cache the union of the two centered crops, including the blur, once.
        // Only the transform moves; the fixed brightness and tint layers stay on top.
        double dx = Math.Max(0, to.Width * (1 / x - 1) / 2);
        double dy = Math.Max(0, to.Height * (1 / y - 1) / 2);
        Backdrop.Margin = new Thickness(-dx, -dy, -dx, -dy);
        Backdrop.CacheMode = layerCache;
        var scale = new ScaleTransform(x, y);
        Backdrop.RenderTransform = scale;
        var duration = TimeSpan.FromMilliseconds(to.Width > from.Width ? 140 : 170);
        var clock = new DoubleAnimation(1, duration) { DecelerationRatio = .4 }.CreateClock();
        clock.Completed += (_, _) =>
        {
            if (Backdrop.RenderTransform == scale) StopTransition();
        };
        scale.ApplyAnimationClock(ScaleTransform.ScaleXProperty, clock);
        scale.ApplyAnimationClock(ScaleTransform.ScaleYProperty, clock);
    }

    private void StopTransition()
    {
        changingState = false;
        if (Backdrop.RenderTransform is not ScaleTransform) return;
        Backdrop.RenderTransform = Transform.Identity;
        if (displayedBlur == 0) Backdrop.CacheMode = null;
        Backdrop.Margin = default;
    }

    private void UpdateClip() => Clip = ClipRadius > 0
        ? new RectangleGeometry(new Rect(RenderSize), ClipRadius, ClipRadius)
        : null;

    internal void ShowImage(WallpaperAsset? asset)
    {
        if (released || requested == asset) return;
        requested = asset;
        int version = ++generation;
        imageRequest = asset is null ? null : GetImage(asset);
        if (imageRequest is null) SetImage(null);
        ImageReady = imageRequest is null ? Task.CompletedTask : FinishLoad(imageRequest, version);
    }

    // Keep a single decoded bitmap shared by the two surfaces, and let it go when neither uses it.
    private static Task<BitmapSource?> GetImage(WallpaperAsset asset)
    {
        lock (loadGate)
        {
            if (sharedLoad is { } cached && cached.Asset == asset && cached.Load.TryGetTarget(out var existing) &&
                !(existing.Status == TaskStatus.RanToCompletion && existing.Result is null)) return existing;
            var task = Task.Run(() => MediaThumbnail.Load(asset.Path, 2560));
            sharedLoad = (asset, new(task));
            return task;
        }
    }

    private async Task FinishLoad(Task<BitmapSource?> pending, int version)
    {
        var source = await pending;
        if (!released && version == generation) SetImage(source);
    }

    private void SetImage(ImageSource? source)
    {
        StopTransition();
        if (source is null) Texture.Background = null;
        else
        {
            var brush = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            Texture.Background = brush;
        }
        Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
        ImageVisibilityChanged?.Invoke(source is not null);
    }

    internal void ApplyTone(int blur, int brightness, int opacity)
    {
        blur = RuntimePrimitives.Clamp(blur, 0, MaxBlur);
        brightness = RuntimePrimitives.Clamp(brightness, -MaxBrightness, MaxBrightness);
        opacity = RuntimePrimitives.Clamp(opacity, 0, MaxOpacity);
        if (displayedBlur != blur)
        {
            StopTransition();
            displayedBlur = blur;
            blurEffect.Radius = blur;
            // Overscan just the wallpaper to keep the blur kernel off the visible edges.
            Texture.Margin = new Thickness(-blur);
            Texture.Effect = blur == 0 ? null : blurEffect;
            Backdrop.CacheMode = blur == 0 ? null : layerCache;
        }
        if (displayedBrightness != brightness)
        {
            displayedBrightness = brightness;
            BrightnessVeil.Background = brightness < 0 ? Brushes.Black : Brushes.White;
            BrightnessVeil.Opacity = Math.Abs(brightness) / (double)MaxBrightness;
            BrightnessVeil.Visibility = brightness == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        if (displayedOpacity != opacity)
        {
            displayedOpacity = opacity;
            Overlay.Opacity = opacity / (double)MaxOpacity;
            Overlay.Visibility = opacity == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    internal void Release()
    {
        released = true;
        imageRequest = null;
        SetImage(null);
    }
}
