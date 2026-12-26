using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The keys of a shortcut, outlined in the color of the text around them.</summary>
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
            _row.Children.Add(new Border { Child = key, Padding = new Thickness(7, 1, 7, 2), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Look.Color(brush)) { Opacity = 0.6 } });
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
            _timer.Interval = TimeSpan.FromMilliseconds(60);
            _timer.Tick += (_, _) => { if (_owner.XamlRoot?.IsHostVisible == true) _bars.Level(LogoBars.Loudness(_level())); };
        }
        _timer.Start();
    }
}
