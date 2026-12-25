using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The small round button in the title bar of the large window that starts and stops a dictation.</summary>
internal sealed class DictationButton : UserControl
{
    private readonly HandCursorButton _button = Look.Button("", "PrimaryButtonStyle");
    private readonly TypeWhisperGlyph _microphone = new() { Kind = "microphone", Width = 15, Height = 15, Foreground = Look.Brush("OnSelectionBrush") };
    private readonly Border _stop = new() { Width = 11, Height = 11, CornerRadius = new CornerRadius(2), Background = Look.Brush("RecordBrush") };
    // Says the state to a screen reader. It has no width, because the bar at the left and the dictation view show it.
    private readonly TextBlock _spoken = new() { Width = 0, Height = 0, IsHitTestVisible = false };
    private ReadinessView? _shown;

    /// <summary>Raised when the user presses the button; the state says what it stands for.</summary>
    internal event Action<DictationReadiness>? Requested;

    internal DictationButton()
    {
        IsTabStop = false; VerticalAlignment = VerticalAlignment.Center;
        var face = new Grid(); face.Children.Add(_microphone); face.Children.Add(_stop);
        _button.Content = face;
        _button.Width = _button.Height = 32; _button.MinWidth = _button.MinHeight = 32; _button.Padding = new Thickness(0); _button.CornerRadius = new CornerRadius(16);
        _button.Click += (_, _) => { if (_shown is { } view) Requested?.Invoke(view.State); };
        AutomationProperties.SetAutomationId(_button, "DictationButton");
        AutomationProperties.SetLiveSetting(_spoken, AutomationLiveSetting.Polite);
        var shell = new Grid(); shell.Children.Add(_spoken); shell.Children.Add(_button);
        Content = shell;
        Show(new(DictationReadiness.Starting));
    }

    internal void Show(ReadinessView view)
    {
        if (view == _shown) return;
        var moved = _shown is not null && _shown.State != view.State;
        _shown = view;
        var recording = view.State == DictationReadiness.Recording;
        _microphone.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        _stop.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        _button.Background = Look.Brush(recording ? "ControlFillBrush" : "SelectionFillBrush");
        _button.BorderBrush = recording ? Look.Brush("ControlBorderBrush") : null;
        // When nothing can start, the tooltip says why. A disabled button would give the focus away.
        _button.Opacity = view.State is DictationReadiness.Ready or DictationReadiness.Recording ? 1 : 0.55;
        var name = recording ? Loc.T("Stop") : Loc.T("Start dictation");
        var shortcut = view.Shortcut.Length == 0 ? "" : ShortcutKeys.Display(view.Shortcut, ShortcutKeys.LayoutCharacter);
        var detail = view.State is DictationReadiness.Ready or DictationReadiness.Recording ? shortcut : ReadinessTexts.Title(view.State);
        AutomationProperties.SetName(_button, name);
        AutomationProperties.SetHelpText(_button, detail);
        ToolTipService.SetToolTip(_button, detail.Length == 0 ? name : name + "\n" + detail);
        _spoken.Text = ReadinessTexts.Title(view.State);
        if (moved && IsLoaded) Look.Announce(_spoken);
    }
}

/// <summary>One flat line above the history. It shows only while something keeps the user from dictating.</summary>
internal sealed class ReadinessLine : UserControl
{
    private readonly TextBlock _title = Look.Text("", 14);
    private readonly TextBlock _detail = Look.Text("", 13, "MutedBrush");
    private readonly HandCursorButton _step = Look.Button("", "PrimaryButtonStyle");
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Width = 140, VerticalAlignment = VerticalAlignment.Center };
    private DictationReadiness _state;

    /// <summary>Raised when the user presses the button for the step that is missing.</summary>
    internal event Action<DictationReadiness>? Requested;

    internal ReadinessLine()
    {
        IsTabStop = false; HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        _step.MinHeight = 32; _step.Padding = new Thickness(12, 5, 12, 6); _step.VerticalAlignment = VerticalAlignment.Center;
        _step.Click += (_, _) => Requested?.Invoke(_state);
        AutomationProperties.SetAutomationId(_step, "ReadinessStep");
        AutomationProperties.SetName(_progress, Loc.T("Setting up speech recognition"));
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(_title); copy.Children.Add(_detail);
        var line = new Grid { ColumnSpacing = 16, MinHeight = 32 };
        line.ColumnDefinitions.Add(new()); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_step, 1); Grid.SetColumn(_progress, 1);
        line.Children.Add(copy); line.Children.Add(_step); line.Children.Add(_progress);
        Content = new Border { Child = line, Padding = new Thickness(24, 9, 24, 9), Background = Look.Brush("SurfaceBrush"), BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(0, 1, 0, 0) };
        Visibility = Visibility.Collapsed;
    }

    internal void Show(ReadinessView view)
    {
        _state = view.State;
        var step = ReadinessTexts.Action(view.State);
        var installing = view.State == DictationReadiness.Installing;
        // The button goes away with what it was for, and the focus must not jump to another one.
        if (step is null && Look.HasFocus(_step)) Microsoft.UI.Xaml.Input.FocusManager.TryMoveFocus(Microsoft.UI.Xaml.Input.FocusNavigationDirection.Next, new() { SearchRoot = XamlRoot.Content });
        Visibility = step is not null || installing ? Visibility.Visible : Visibility.Collapsed;
        _title.Text = ReadinessTexts.Title(view.State);
        _detail.Text = view.Detail; _detail.Visibility = view.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _step.Content = step ?? ""; _step.Visibility = step is null ? Visibility.Collapsed : Visibility.Visible;
        _progress.Visibility = installing ? Visibility.Visible : Visibility.Collapsed;
        _progress.IsIndeterminate = installing && view.Progress is null;
        _progress.Value = view.Progress ?? 0;
    }
}
