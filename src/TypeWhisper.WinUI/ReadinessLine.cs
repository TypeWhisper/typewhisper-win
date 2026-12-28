using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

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
