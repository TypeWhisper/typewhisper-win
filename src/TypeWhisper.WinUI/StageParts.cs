using System.Numerics;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The keys of a shortcut, each with an outline.</summary>
internal sealed class StageKeys : UserControl
{
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly double _size;
    private string _shortcut = "", _brush = "OnStageBrush";

    internal StageKeys(double size)
    {
        _size = size;
        IsTabStop = false;
        Content = _row;
        Visibility = Visibility.Collapsed;
    }

    /// <summary>The keys as text, or empty when there is no shortcut.</summary>
    internal string Text { get; private set; } = "";

    internal void Show(string shortcut, string brush = "OnStageBrush")
    {
        if (_shortcut == shortcut && _brush == brush) return;
        _shortcut = shortcut; _brush = brush;
        Text = shortcut.Length == 0 ? "" : ShortcutKeys.Display(shortcut, ShortcutKeys.LayoutCharacter);
        AutomationProperties.SetName(this, Text);
        Visibility = Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _row.Children.Clear();
        foreach (var part in shortcut.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var key = Look.Text(ShortcutKeys.Label(part, ShortcutKeys.LayoutCharacter), _size, brush);
            key.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; key.TextWrapping = TextWrapping.NoWrap;
            AutomationProperties.SetAccessibilityView(key, AccessibilityView.Raw);
            // On a card they look like the buttons there. On the blue area and in a contrast theme the outline has the color of the text.
            var card = brush == "TextBrush" && !Look.HighContrast;
            _row.Children.Add(new Border { Child = key, Padding = new Thickness(7, 1, 7, 2), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Background = card ? Look.Brush("ControlFillBrush") : null,
                BorderBrush = card ? Look.Brush("ControlBorderBrush") : new SolidColorBrush(Look.Color(brush)) { Opacity = 0.6 } });
        }
    }
}

/// <summary>
/// Lets the bars show what dictation does: a download fills them, work runs through them as a wave, and a voice moves
/// them. The microphone is asked for its level only while it records and the page is on the screen.
/// </summary>
internal sealed class StageLevel
{
    private readonly FrameworkElement _owner;
    private readonly LogoBars _bars;
    private readonly Func<float> _level;
    private DispatcherQueueTimer? _timer;

    internal StageLevel(FrameworkElement owner, LogoBars bars, Func<float> level)
    {
        _owner = owner; _bars = bars; _level = level;
        // A view that moves is loaded at the new place before it is unloaded at the old one.
        owner.Loaded += (_, _) => Listen();
        owner.Unloaded += (_, _) => { if (!owner.IsLoaded) _timer?.Stop(); };
    }

    internal void Show(ReadinessView view)
    {
        _bars.Progress = view.State == DictationReadiness.Installing ? view.Progress : null;
        _bars.Working = view.State is DictationReadiness.Starting or DictationReadiness.Writing || view is { State: DictationReadiness.Installing, Progress: null };
        var recording = view.State == DictationReadiness.Recording;
        if (_bars.Listening == recording) return;
        _bars.Listening = recording;
        Listen();
    }

    private void Listen()
    {
        if (!_bars.Listening || !_owner.IsLoaded) { _timer?.Stop(); return; }
        if (_timer is null)
        {
            _timer = _owner.DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(30);
            _timer.OnTick(() => { if (_owner.XamlRoot?.IsHostVisible == true) _bars.Level(LogoBars.Loudness(_level())); });
        }
        _timer.Start();
    }
}

/// <summary>
/// The sound of the last seconds as bars that glide to the left and fade there. The compositor moves them, so they glide with
/// every frame of the display and whatever the app is doing. The app itself only adds a bar ten times a second.
/// </summary>
internal sealed class StageWave : UserControl
{
    private const float Thickness = 4, Step = 7, Tall = 44, Wide = 249;
    // As many as fit, and the ones that are just coming and going.
    private const int Bars = 39;
    private static readonly TimeSpan PerBar = TimeSpan.FromMilliseconds(100), Glide = TimeSpan.FromMinutes(10);
    private readonly (ShapeVisual Place, CompositionRoundedRectangleGeometry Shape)[] _bars = new (ShapeVisual, CompositionRoundedRectangleGeometry)[Bars];
    private readonly System.Diagnostics.Stopwatch _clock = new();
    private ContainerVisual? _strip;
    private TimeSpan _glidesUntil;
    // The bar whose sound is being heard, counted from the start of the recording, and how loud it has become.
    private long _current;
    private float _loudest;
    private bool _followsMotion;

    internal StageWave()
    {
        Width = Wide; Height = Tall; HorizontalAlignment = HorizontalAlignment.Left;
        IsHitTestVisible = false; IsTabStop = false;
        // Content of its own keeps the element in the tree with this size; the bars hang on its visual.
        Content = new Grid();
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) =>
        {
            Build();
            if (!_followsMotion) { _followsMotion = true; Look.MotionChanged += FollowMotion; }
        };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            _followsMotion = false; Look.MotionChanged -= FollowMotion;
        };
    }

    // The bars begin or stop gliding with the animations of Windows.
    private void FollowMotion() => DispatcherQueue.Enqueue(() => { if (IsLoaded) Follow(); });

    /// <summary>Whether a recording goes on, also a paused one. The next one starts with an empty wave.</summary>
    internal bool Running
    {
        set
        {
            if (field == value) return;
            field = value;
            _clock.Reset(); _current = 0; _loudest = 0;
            foreach (var bar in _bars) bar.Place?.IsVisible = false;
            Follow();
        }
    }

    /// <summary>Whether the bars glide. They stand still during a pause and while nobody sees them.</summary>
    internal bool Moving
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (value) _clock.Start(); else _clock.Stop();
            Follow();
        }
    }

    /// <summary>Takes how loud it is now, from 0 to 1. It may be called at any pace.</summary>
    internal void Add(float level)
    {
        if (!Moving || _strip is null) return;
        _loudest = Math.Max(_loudest, Math.Clamp(level, 0, 1));
        var now = _clock.Elapsed.Ticks / PerBar.Ticks;
        if (now == _current) return;
        // After a hold-up the bars that nobody could hear are as high as the last one.
        for (var bar = Math.Max(_current, now - Bars); bar < now; bar++) Place(bar, _loudest);
        _current = now; _loudest = 0;
        if (!Look.Motion || _clock.Elapsed > _glidesUntil) Follow();
    }

    private void Build()
    {
        if (_strip is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        var root = compositor.CreateContainerVisual();
        root.Size = new Vector2(Wide, Tall); root.Clip = compositor.CreateInsetClip();
        _strip = compositor.CreateContainerVisual();
        var fill = compositor.CreateColorBrush(Look.Color("AccentBrush"));
        for (var i = 0; i < Bars; i++)
        {
            var geometry = compositor.CreateRoundedRectangleGeometry();
            geometry.CornerRadius = new Vector2(Thickness / 2);
            var shape = compositor.CreateSpriteShape(geometry); shape.FillBrush = fill;
            var place = compositor.CreateShapeVisual(); place.Size = new Vector2(Thickness, Tall); place.IsVisible = false;
            place.Shapes.Add(shape);
            _strip.Children.InsertAtTop(place);
            _bars[i] = (place, geometry);
        }
        // The card's own color over the older bars makes them fade without touching each of them.
        var ground = Look.Color("SurfaceBrush");
        var fade = compositor.CreateLinearGradientBrush();
        fade.ColorStops.Add(compositor.CreateColorGradientStop(0, ground with { A = 165 })); fade.ColorStops.Add(compositor.CreateColorGradientStop(1, ground with { A = 0 }));
        var veil = compositor.CreateSpriteVisual(); veil.Size = root.Size; veil.Brush = fade;
        root.Children.InsertAtTop(_strip); root.Children.InsertAtTop(veil);
        ElementCompositionPreview.SetElementChildVisual(this, root);
        Follow();
    }

    // A bar is finished half a step before it comes into view.
    private void Place(long bar, float level)
    {
        var (place, shape) = _bars[bar % Bars];
        var height = Math.Max(Thickness, Tall * level);
        shape.Size = new Vector2(Thickness, height); shape.Offset = new Vector2(0, (Tall - height) / 2);
        place.Offset = new Vector3(Wide + (bar + 1.5f) * Step, 0, 0); place.IsVisible = true;
    }

    // Lets the strip glide from where it has to be now.
    private void Follow()
    {
        if (_strip is null) return;
        float At(TimeSpan time) => -(float)(time / PerBar * Step);
        var now = _clock.Elapsed;
        _strip.StopAnimation("Offset.X");
        if (!Moving || !Look.Motion) { _strip.Offset = new Vector3(MathF.Round(At(now) / Step) * Step, 0, 0); return; }
        var compositor = _strip.Compositor;
        var glide = compositor.CreateScalarKeyFrameAnimation();
        glide.Duration = Glide;
        glide.InsertKeyFrame(0, At(now)); glide.InsertKeyFrame(1, At(now + Glide), compositor.CreateLinearEasingFunction());
        _strip.StartAnimation("Offset.X", glide);
        _glidesUntil = now + Glide - TimeSpan.FromSeconds(5);
    }
}
