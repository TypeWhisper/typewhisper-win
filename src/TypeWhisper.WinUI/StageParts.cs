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

/// <summary>The voice of the last seconds as bars that move to the left and fade there.</summary>
internal sealed class StageWave : UserControl
{
    private const int Bars = 36;
    private const float Thickness = 4, Step = 7, Tall = 44;
    private readonly float[] _levels = new float[Bars];
    private readonly CompositionRoundedRectangleGeometry[] _bars = new CompositionRoundedRectangleGeometry[Bars];
    private readonly string _brush;
    private ShapeVisual? _visual;

    internal StageWave(string brush = "OnStageBrush")
    {
        _brush = brush;
        Width = Bars * Step - (Step - Thickness); Height = Tall; HorizontalAlignment = HorizontalAlignment.Left;
        IsHitTestVisible = false; IsTabStop = false;
        // Content of its own keeps the element in the tree with this size; the bars hang on its visual.
        Content = new Grid();
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) => Build();
    }

    /// <summary>Starting over forgets the voice of the last dictation.</summary>
    internal bool Running
    {
        set
        {
            if (field == value) return;
            field = value;
            Array.Clear(_levels);
            Draw();
        }
    }

    internal void Add(float level)
    {
        Array.Copy(_levels, 1, _levels, 0, Bars - 1);
        _levels[^1] = Math.Clamp(level, 0, 1);
        Draw();
    }

    private void Build()
    {
        if (_visual is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        _visual = compositor.CreateShapeVisual();
        _visual.Size = new Vector2((float)Width, Tall);
        var color = Look.Color(_brush);
        for (var i = 0; i < Bars; i++)
        {
            _bars[i] = compositor.CreateRoundedRectangleGeometry();
            _bars[i].CornerRadius = new Vector2(Thickness / 2);
            var shape = compositor.CreateSpriteShape(_bars[i]);
            shape.FillBrush = compositor.CreateColorBrush(color with { A = (byte)(90 + 165 * i / (Bars - 1)) });
            _visual.Shapes.Add(shape);
        }
        ElementCompositionPreview.SetElementChildVisual(this, _visual);
        Draw();
    }

    private void Draw()
    {
        if (_visual is null) return;
        for (var i = 0; i < Bars; i++)
        {
            var height = Math.Max(Thickness, Tall * _levels[i]);
            _bars[i].Size = new Vector2(Thickness, height);
            _bars[i].Offset = new Vector2(i * Step, (Tall - height) / 2);
        }
    }
}
