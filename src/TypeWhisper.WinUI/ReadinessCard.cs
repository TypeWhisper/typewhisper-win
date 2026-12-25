using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What the card says and offers.</summary>
/// <param name="Shortcut">The shortcut that starts a dictation, shown while everything is ready.</param>
/// <param name="Detail">How far a download is, or what is missing, in a few words.</param>
/// <param name="Progress">How much of a download is done, from 0 to 1.</param>
internal sealed record ReadinessView(DictationReadiness State, string Shortcut = "", string Detail = "", double? Progress = null);

/// <summary>
/// The blue card at the top of the settings window: ready to dictate, or the one step that is missing with a button
/// that takes it. While a dictation runs, the bars show the voice.
/// </summary>
internal sealed class ReadinessCard : UserControl
{
    private readonly LogoBars _bars = new(40, Look.Color("OnStageBrush")) { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = Look.Text("", 15, "OnStageBrush");
    private readonly TextBlock _detail = Look.Caption("", "OnStageBrush");
    private readonly StackPanel _keys = new() { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 2, 0, 0) };
    private readonly HandCursorButton _action = Look.Button("", "StageButtonStyle");
    private readonly Func<float> _level;
    private ReadinessView? _shown;
    private DispatcherQueueTimer? _levelTimer;

    /// <summary>Raised when the user presses the button; the state says which step it stands for.</summary>
    internal event Action<DictationReadiness>? Requested;

    /// <param name="level">How loud the microphone is while a dictation records.</param>
    internal ReadinessCard(Func<float> level)
    {
        _level = level;
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var copy = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(_title); copy.Children.Add(_detail); copy.Children.Add(_keys);
        var head = new Grid { ColumnSpacing = 12, MinHeight = 48 };
        head.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_bars, 1); head.Children.Add(copy); head.Children.Add(_bars);
        _action.HorizontalAlignment = HorizontalAlignment.Stretch;
        _action.FontSize = 13; _action.MinHeight = 34; _action.Padding = new Thickness(10, 6, 10, 6); _action.CornerRadius = Look.ControlRadius;
        _action.Click += (_, _) => { if (_shown is { } view) Requested?.Invoke(view.State); };
        AutomationProperties.SetAutomationId(_action, "ReadinessAction");
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(head); body.Children.Add(_action);
        // A contrast theme draws the stage in the window color, so the card gets an outline.
        Content = new Border { Child = body, Padding = new Thickness(16, 12, 16, 12), CornerRadius = Look.CardRadius, Background = Look.Brush("StageBrush"),
            BorderBrush = Look.Brush("OnStageBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) };
        AutomationProperties.SetAutomationId(this, "Readiness");
        // A view that moves is loaded at the new place before it is unloaded at the old one.
        Loaded += (_, _) => Listen(_shown?.State == DictationReadiness.Recording);
        Unloaded += (_, _) => { if (!IsLoaded) _levelTimer?.Stop(); };
        Show(new(DictationReadiness.Starting));
    }

    internal void Show(ReadinessView view)
    {
        if (view == _shown) return;
        var moved = _shown?.State != view.State;
        _shown = view;
        _title.Text = Title(view.State);
        _detail.Text = view.Detail;
        _detail.Visibility = view.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowKeys(view.State == DictationReadiness.Ready ? view.Shortcut : "");
        var action = Action(view.State);
        _action.Content = action ?? "";
        _action.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, string.Join(", ", new[] { _title.Text, view.Detail, AutomationProperties.GetName(_keys) }.Where(part => part.Length > 0)));
        _bars.Progress = view.State == DictationReadiness.Installing ? view.Progress : null;
        _bars.Working = view.State is DictationReadiness.Starting or DictationReadiness.Writing || view is { State: DictationReadiness.Installing, Progress: null };
        if (moved) Listen(view.State == DictationReadiness.Recording);
    }

    private static string Title(DictationReadiness state) => state switch
    {
        DictationReadiness.Starting => Loc.T("Getting ready…"),
        DictationReadiness.Recording => Loc.T("Listening…"),
        DictationReadiness.Writing => Loc.T("Writing…"),
        DictationReadiness.Installing => Loc.T("Setting up speech recognition"),
        DictationReadiness.MicrophoneBlocked => Loc.T("Microphone blocked"),
        DictationReadiness.NoMicrophone => Loc.T("No microphone"),
        DictationReadiness.NoSpeechRecognition => Loc.T("Speech recognition missing"),
        DictationReadiness.NoShortcut => Loc.T("No shortcut yet"),
        DictationReadiness.Paused => Loc.T("Shortcut paused"),
        _ => Loc.T("Ready to dictate")
    };

    private static string? Action(DictationReadiness state) => state switch
    {
        DictationReadiness.MicrophoneBlocked => Loc.T("Allow microphone"),
        DictationReadiness.NoMicrophone => Loc.T("Choose a microphone"),
        DictationReadiness.NoSpeechRecognition => Loc.T("Set up now"),
        DictationReadiness.NoShortcut => Loc.T("Choose a shortcut"),
        DictationReadiness.Paused => Loc.T("Turn on again"),
        _ => null
    };

    private void ShowKeys(string shortcut)
    {
        var name = shortcut.Length == 0 ? "" : ShortcutKeys.Display(shortcut, ShortcutKeys.LayoutCharacter);
        if (AutomationProperties.GetName(_keys) == name && _keys.Children.Count > 0 == name.Length > 0) return;
        AutomationProperties.SetName(_keys, name);
        _keys.Children.Clear();
        _keys.Visibility = name.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var part in shortcut.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var key = Look.Caption(ShortcutKeys.Label(part, ShortcutKeys.LayoutCharacter), "OnStageBrush");
            key.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; key.TextWrapping = TextWrapping.NoWrap;
            AutomationProperties.SetAccessibilityView(key, AccessibilityView.Raw);
            _keys.Children.Add(new Border { Child = key, Padding = new Thickness(7, 1, 7, 2), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Look.Color("OnStageBrush")) { Opacity = 0.6 } });
        }
    }

    // The microphone reports its level only while it records, so nothing is asked for otherwise.
    private void Listen(bool recording)
    {
        _bars.Listening = recording;
        if (!recording) { _levelTimer?.Stop(); return; }
        if (_levelTimer is null)
        {
            _levelTimer = DispatcherQueue.CreateTimer();
            _levelTimer.Interval = TimeSpan.FromMilliseconds(60);
            _levelTimer.Tick += (_, _) => { if (XamlRoot?.IsHostVisible == true) _bars.Level(LogoBars.Loudness(_level())); };
        }
        _levelTimer.Start();
    }
}
