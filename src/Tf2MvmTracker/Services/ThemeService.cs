using System.Security;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Tf2MvmTracker.Views;
using ThemeMode = Tf2MvmTracker.Models.ThemeMode;

namespace Tf2MvmTracker.Services;

internal sealed class ThemeService : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private static readonly Duration TransitionDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly CubicEase TransitionEase = CreateEase();

    private readonly Application _application;
    private readonly ResourceDictionary _darkPalette;
    private readonly ResourceDictionary _lightPalette;
    private readonly Dictionary<Window, CrossfadeAdorner> _activeFades = [];
    private ResourceDictionary _currentPalette;

    internal sealed record Choice(ThemeMode Mode, string Name);

    public static IReadOnlyList<Choice> Choices { get; } =
        [new(ThemeMode.System, "跟随系统"), new(ThemeMode.Dark, "深色"), new(ThemeMode.Light, "浅色")];

    public ThemeMode Mode { get; private set; } = ThemeMode.System;
    public ThemeMode EffectiveTheme { get; private set; } = ThemeMode.Dark;
    public event Action? Changed;

    public ThemeService(Application application)
    {
        _application = application;
        var dictionaries = application.Resources.MergedDictionaries;
        _darkPalette = dictionaries.Single(dictionary =>
            dictionary.Source?.OriginalString.EndsWith("/DarkTheme.xaml", StringComparison.Ordinal) == true);
        _lightPalette = new ResourceDictionary
        {
            Source = new Uri("/Tf2MvmTracker;component/Themes/LightTheme.xaml", UriKind.Relative)
        };
        _currentPalette = _darkPalette;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    public static ThemeMode ResolveTheme(ThemeMode mode, bool systemUsesLightTheme) => mode switch
    {
        ThemeMode.Dark => ThemeMode.Dark,
        ThemeMode.Light => ThemeMode.Light,
        _ => systemUsesLightTheme ? ThemeMode.Light : ThemeMode.Dark
    };

    public void Apply(ThemeMode mode, bool animate = true)
    {
        var resolved = ResolveTheme(mode, mode == ThemeMode.System && ReadSystemUsesLightTheme());
        var changed = mode != Mode || resolved != EffectiveTheme;
        if (resolved != EffectiveTheme)
        {
            var overlays = animate ? CaptureCrossfades() : [];
            var targetPalette = resolved == ThemeMode.Dark ? _darkPalette : _lightPalette;
            var dictionaries = _application.Resources.MergedDictionaries;
            dictionaries[dictionaries.IndexOf(_currentPalette)] = targetPalette;
            _currentPalette = targetPalette;
            EffectiveTheme = resolved;
            WindowTheme.UpdateOpenWindows(_application, resolved == ThemeMode.Dark);

            if (overlays.Count > 0)
            {
                _application.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    foreach (var (window, adorner) in overlays)
                    {
                        if (_activeFades.TryGetValue(window, out var current) && ReferenceEquals(current, adorner))
                            adorner.BeginFadeOut(() => RemoveAdorner(window, adorner));
                    }
                }));
            }
        }

        Mode = mode;
        if (changed)
            Changed?.Invoke();
    }

    private List<(Window Window, CrossfadeAdorner Adorner)> CaptureCrossfades()
    {
        var captured = new List<(Window, CrossfadeAdorner)>();
        foreach (Window window in _application.Windows)
        {
            if (!window.IsVisible || window.WindowState == WindowState.Minimized ||
                window.Content is not FrameworkElement content)
                continue;

            var size = content.RenderSize;
            if (size.Width < 1 || size.Height < 1)
                continue;

            var layer = AdornerLayer.GetAdornerLayer(content);
            if (layer is null)
                continue;

            _activeFades.TryGetValue(window, out var previous);
            var snapshot = CaptureSnapshot(window, content, size, previous);
            if (previous is not null)
                RemoveAdorner(window, previous);

            if (snapshot is null)
                continue;

            var adorner = new CrossfadeAdorner(content, snapshot);
            layer.Add(adorner);
            _activeFades[window] = adorner;
            captured.Add((window, adorner));
        }

        return captured;
    }

    private void RemoveAdorner(Window window, CrossfadeAdorner adorner)
    {
        if (AdornerLayer.GetAdornerLayer(adorner.AdornedElement) is { } layer)
            layer.Remove(adorner);
        if (_activeFades.TryGetValue(window, out var current) && ReferenceEquals(current, adorner))
            _activeFades.Remove(window);
    }

    private static BitmapSource? CaptureSnapshot(Window window, FrameworkElement content, Size size, CrossfadeAdorner? previous)
    {
        var dpi = VisualTreeHelper.GetDpi(content);
        var pixelWidth = (int)Math.Ceiling(size.Width * dpi.DpiScaleX);
        var pixelHeight = (int)Math.Ceiling(size.Height * dpi.DpiScaleY);
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return null;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var bounds = new Rect(0, 0, size.Width, size.Height);
            if (window.Background is { } bg)
                dc.DrawRectangle(bg, null, bounds);
            dc.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, bounds);
            if (previous is not null && previous.Opacity > 0.01)
            {
                dc.PushOpacity(previous.Opacity);
                dc.DrawImage(previous.Snapshot, bounds);
                dc.Pop();
            }
        }

        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static CubicEase CreateEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static bool ReadSystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue("AppsUseLightTheme") is 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        _application.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (Mode == ThemeMode.System && !_application.Dispatcher.HasShutdownStarted)
                Apply(ThemeMode.System, animate: true);
        }));
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        foreach (var (window, adorner) in _activeFades.ToArray())
            RemoveAdorner(window, adorner);
    }

    private sealed class CrossfadeAdorner : Adorner
    {
        public BitmapSource Snapshot { get; }

        public CrossfadeAdorner(UIElement adornedElement, BitmapSource snapshot) : base(adornedElement)
        {
            Snapshot = snapshot;
            IsHitTestVisible = false;
            Opacity = 1.0;
        }

        public void BeginFadeOut(Action onCompleted)
        {
            var animation = new DoubleAnimation(1.0, 0.0, TransitionDuration)
            {
                EasingFunction = TransitionEase
            };
            animation.Completed += (_, _) => onCompleted();
            BeginAnimation(OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var size = AdornedElement.RenderSize;
            if (size.Width > 0 && size.Height > 0)
                drawingContext.DrawImage(Snapshot, new Rect(0, 0, size.Width, size.Height));
        }
    }
}
