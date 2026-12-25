using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What the card says and offers.</summary>
/// <param name="Shortcut">The shortcut that starts a dictation, shown while everything is ready.</param>
/// <param name="Detail">How far a download is, or what is missing, in a few words.</param>
/// <param name="Progress">How much of a download is done, from 0 to 1.</param>
internal sealed record ReadinessView(DictationReadiness State, string Shortcut = "", string Detail = "", double? Progress = null);

/// <summary>
/// The blue card at the top of the settings window: ready to dictate, or the one step that is missing with a button
/// that takes it. While a dictation runs, the bars show the voice. Next to the blue stage of Home it is a plain card
/// that only says how things stand, because the stage has the bars and the button.
/// </summary>
internal sealed class ReadinessCard : UserControl
{
    private readonly LogoBars _bars = new(40, Look.Color("OnStageBrush")) { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = Look.Text("", 15, "OnStageBrush");
    private readonly TextBlock _detail = Look.Caption("", "OnStageBrush");
    private readonly StageKeys _keys = new(Look.CaptionSize) { Margin = new Thickness(0, 2, 0, 0) };
    private readonly HandCursorButton _action = Look.Button("", "StageButtonStyle");
    private readonly Border _surface;
    private readonly StageLevel _level;
    private ReadinessView? _shown;
    private bool _plain;

    /// <summary>Raised when the user presses the button; the state says which step it stands for.</summary>
    internal event Action<DictationReadiness>? Requested;

    /// <param name="level">How loud the microphone is while a dictation records.</param>
    internal ReadinessCard(Func<float> level)
    {
        _level = new StageLevel(this, _bars, level);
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
        Content = _surface = new Border { Child = body, Padding = new Thickness(16, 12, 16, 12), CornerRadius = Look.CardRadius, Background = Look.Brush("StageBrush"),
            BorderBrush = Look.Brush("OnStageBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) };
        AutomationProperties.SetAutomationId(this, "Readiness");
        Show(new(DictationReadiness.Starting));
    }

    /// <summary>Whether the page beside the card has the blue stage.</summary>
    internal bool Plain
    {
        set
        {
            if (_plain == value) return;
            _plain = value;
            _surface.Background = Look.Brush(value ? "SurfaceBrush" : "StageBrush");
            _title.Foreground = Look.Brush(value ? "TextBrush" : "OnStageBrush");
            _detail.Foreground = Look.Brush(value ? "MutedBrush" : "OnStageBrush");
            _bars.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            Fill();
        }
    }

    internal void Show(ReadinessView view)
    {
        if (view == _shown) return;
        _shown = view;
        Fill();
    }

    private void Fill()
    {
        if (_shown is not { } view) return;
        _title.Text = Title(view.State);
        _detail.Text = view.Detail;
        _detail.Visibility = view.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _keys.Show(view.State == DictationReadiness.Ready ? view.Shortcut : "", _plain ? "TextBrush" : "OnStageBrush");
        var action = _plain ? null : Action(view.State);
        _action.Content = action ?? "";
        _action.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetName(this, string.Join(", ", new[] { _title.Text, view.Detail, _keys.Text }.Where(part => part.Length > 0)));
        // Bars nobody sees move nothing.
        _level.Show(_plain ? new(DictationReadiness.Ready) : view);
    }

    internal static string Title(DictationReadiness state) => state switch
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

    internal static string? Action(DictationReadiness state) => state switch
    {
        DictationReadiness.MicrophoneBlocked => Loc.T("Allow microphone"),
        DictationReadiness.NoMicrophone => Loc.T("Choose a microphone"),
        DictationReadiness.NoSpeechRecognition => Loc.T("Set up now"),
        DictationReadiness.NoShortcut => Loc.T("Choose a shortcut"),
        DictationReadiness.Paused => Loc.T("Turn on again"),
        _ => null
    };
}
