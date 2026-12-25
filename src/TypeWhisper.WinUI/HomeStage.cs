using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>
/// The blue top of Home: the bars, whether dictation is ready, and one button that starts a dictation or takes the step
/// that is missing.
/// </summary>
internal sealed class HomeStage : UserControl
{
    // In a low window the bars, the words and the button stand side by side, so the page below keeps its room.
    private const double LowBelowHeight = 600, BarsFromWidth = 600;
    private readonly LogoBars _bars = new(72, Look.Color("OnStageBrush")) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = Look.Title("", 24, "OnStageBrush");
    // The sentence around the keys, or what is missing.
    private readonly TextBlock _detail = Look.Text("", "OnStageBrush"), _after = Look.Text("", "OnStageBrush");
    private readonly StageKeys _keys = new(13);
    private readonly StackPanel _copy = new() { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _hint = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly HandCursorButton _action = Look.Button("", "StageButtonStyle");
    private readonly TypeWhisperGlyph _microphone = new() { Kind = "microphone", Width = 17, Height = 17, Foreground = Look.Brush("OnStageButtonBrush") };
    private readonly Border _stop = new() { Width = 13, Height = 13, CornerRadius = new CornerRadius(3), Background = Look.Brush("RecordBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _actionText = Look.Text("", 15, "OnStageButtonBrush");
    private readonly Grid _shell = new() { RowSpacing = 14, ColumnSpacing = 24 };
    private readonly StageLevel _level;
    private ReadinessView? _shown;
    private bool _low, _arranged;

    /// <summary>Raised when the user presses the button; the state says what it stands for.</summary>
    internal event Action<DictationReadiness>? Requested;

    /// <param name="level">How loud the microphone is while a dictation records.</param>
    internal HomeStage(Func<float> level)
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _level = new StageLevel(this, _bars, level);
        _title.TextWrapping = TextWrapping.WrapWholeWords;
        AutomationProperties.SetLiveSetting(_title, AutomationLiveSetting.Polite);
        _hint.Children.Add(_detail); _hint.Children.Add(_keys); _hint.Children.Add(_after);
        _copy.Children.Add(_title); _copy.Children.Add(_hint);
        _actionText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; _actionText.TextWrapping = TextWrapping.NoWrap;
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        content.Children.Add(_microphone); content.Children.Add(_stop); content.Children.Add(_actionText);
        _action.Content = content;
        _action.CornerRadius = new CornerRadius(23); _action.HorizontalAlignment = HorizontalAlignment.Center; _action.VerticalAlignment = VerticalAlignment.Center;
        _action.Click += (_, _) => { if (_shown is { } view) Requested?.Invoke(view.State); };
        AutomationProperties.SetAutomationId(_action, "HomeAction");
        for (var i = 0; i < 3; i++)
        {
            _shell.RowDefinitions.Add(new() { Height = GridLength.Auto });
            _shell.ColumnDefinitions.Add(new() { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        }
        _shell.Children.Add(_bars); _shell.Children.Add(_copy); _shell.Children.Add(_action);
        Content = _shell;
        Arrange(new(800, 800));
        Show(new(DictationReadiness.Starting));
    }

    /// <summary>Places the parts for a page of this size.</summary>
    internal void Arrange(global::Windows.Foundation.Size page)
    {
        var low = page.Height < LowBelowHeight;
        _bars.Visibility = low && page.Width < BarsFromWidth ? Visibility.Collapsed : Visibility.Visible;
        if (_low == low && _arranged) return;
        _low = low; _arranged = true;
        _shell.Padding = low ? new Thickness(32, 0, 32, 20) : new Thickness(32, 0, 32, 26);
        var parts = new FrameworkElement[] { _bars, _copy, _action };
        for (var i = 0; i < parts.Length; i++)
        {
            Grid.SetRow(parts[i], low ? 0 : i); Grid.SetColumn(parts[i], low ? i : 0);
            Grid.SetColumnSpan(parts[i], low ? 1 : 3);
        }
        _copy.HorizontalAlignment = _hint.HorizontalAlignment = low ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        _title.TextAlignment = low ? TextAlignment.Left : TextAlignment.Center;
        if (_shown is not null) ShowHint(_shown);
    }

    internal void Show(ReadinessView view)
    {
        if (view == _shown) return;
        var moved = _shown is not null && _shown.State != view.State;
        _shown = view;
        var title = ReadinessCard.Title(view.State);
        if (_title.Text != title) _title.Text = title;
        ShowHint(view);
        var stop = view.State == DictationReadiness.Recording;
        var missing = ReadinessCard.Action(view.State);
        _actionText.Text = stop ? Loc.T("Stop") : missing ?? Loc.T("Start dictation");
        _microphone.Visibility = missing is null && !stop ? Visibility.Visible : Visibility.Collapsed;
        _stop.Visibility = stop ? Visibility.Visible : Visibility.Collapsed;
        // For a moment nothing can start, and the title says why. A disabled button would give the focus away.
        _action.Opacity = missing is not null || stop || view.State == DictationReadiness.Ready ? 1 : 0.55;
        AutomationProperties.SetName(_action, _actionText.Text);
        AutomationProperties.SetHelpText(_action, title);
        _level.Show(view);
        // The focus stays on the button while its meaning changes.
        if (moved && IsLoaded) Look.Announce(_title);
    }

    private void ShowHint(ReadinessView view)
    {
        var ready = view.State == DictationReadiness.Ready;
        // A translation places the keys where its sentence needs them. In a low window the keys alone have to do.
        var parts = ready && !_low ? Loc.T("Press {0} in any app to begin.").Split("{0}") : [ready ? "" : view.Detail];
        Set(_detail, parts[0]);
        Set(_after, parts.Length > 1 ? parts[1] : "");
        _keys.Show(ready ? view.Shortcut : "");

        static void Set(TextBlock block, string text)
        {
            block.Text = text.Trim();
            block.Visibility = block.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
