using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using global::Windows.UI;

namespace TypeWhisper.WinUI;

/// <summary>What the user sees while a dictation records: the style as pictures, live text, and everything else folded away.</summary>
internal sealed class DisplayPage : UserControl
{
    private static readonly (string Label, int Milliseconds)[] Durations =
    [(Loc.Mark("Immediately"), 0), (Loc.Mark("0.5 seconds"), 500), (Loc.Mark("1 second"), 1000), (Loc.Mark("1.5 seconds"), 1500), (Loc.Mark("2 seconds"), 2000), (Loc.Mark("3 seconds"), 3000), (Loc.Mark("5 seconds"), 5000)];

    private sealed record Tile(OverlayMode Mode, HandCursorButton Button, TextBlock Name);

    private readonly Action<OverlayPreferences> _publish;
    private readonly List<Tile> _tiles = [];
    private readonly Grid _tileGrid = new() { ColumnSpacing = 10, RowSpacing = 10 };
    private readonly SettingsRow _previewRow = new("OverlayPreview"), _previewRuns = new() { Visibility = Visibility.Collapsed }, _more = new();
    private readonly SettingsRow _liveText = new("LiveTextToggle"), _position = new("OverlayAnchor"), _screen = new("OverlayScreen"), _left = new("OverlayLeft"), _right = new("OverlayRight"),
        _size = new("LiveTranscriptionFontSize"), _duration = new("PreviewBubbleAutoHideMilliseconds"), _floating = new("LiveTextPlacement"), _details = new("DetailsToggle"), _reset = new("OverlayReset");
    private readonly ToggleSwitch _liveTextSwitch = AppToggleSwitch.Create(false), _floatingSwitch = AppToggleSwitch.Create(false), _detailsSwitch = AppToggleSwitch.Create(false);
    private readonly ChoicePicker _positions = new(), _screens = new(), _leftWidgets = new(), _rightWidgets = new(), _sizes = new(), _durations = new();
    private readonly NumberBox _width = Number(420, 280), _height = Number(220, 140);
    private readonly StackPanel _windowSize = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBlock _windowHint = Look.Caption("");
    private readonly HandCursorButton _preview, _pause;
    private OverlayPreferences _preferences = OverlayPreferences.Default;
    private LiveTextPreviewFrame? _frame;
    private bool _liveAvailable = true, _updating, _previewVisible, _moreOpen;

    /// <summary>The user starts or stops the preview, or holds it.</summary>
    internal event Action? PreviewRequested, PauseRequested;
    /// <summary>The user gives the window with the live text another size.</summary>
    internal event Action<double, double>? SizeRequested;
    /// <summary>The choices of the rows, so that Esc closes an open one first.</summary>
    internal IReadOnlyList<ChoicePicker> Pickers { get; }

    /// <param name="publish">Saves the choices and shows them everywhere.</param>
    internal DisplayPage(Action<OverlayPreferences> publish)
    {
        _publish = publish;
        IsTabStop = false; HorizontalContentAlignment = HorizontalAlignment.Stretch;

        var style = new SettingsCard(Loc.T("Style"));
        // The names are what the search and --page use.
        AddTile(OverlayMode.Stage, "StageChoice", Loc.T("Dictation view"), Loc.T("Blue, beside the tray icon, with your words and a stop button"));
        AddTile(OverlayMode.Standard, "StandardChoice", Loc.T("Standard"), Loc.T("Waveform, status and time"));
        AddTile(OverlayMode.Compact, "CompactChoice", Loc.T("Compact"), Loc.T("A slim waveform with time"));
        AddTile(OverlayMode.Minimal, "MinimalChoice", Loc.T("Minimal"), Loc.T("Just an indicator at the edge"));
        _tileGrid.Margin = new Thickness(0, 0, 0, 16);
        _tileGrid.SizeChanged += (_, e) => ArrangeTiles(e.NewSize.Width);
        ArrangeTiles(double.MaxValue);
        style.Children.Add(_tileGrid);

        Spoken(_liveTextSwitch, Loc.T("Live text"));
        _liveTextSwitch.Toggled += (_, _) => { if (!_updating) _publish(_preferences with { LiveText = _liveTextSwitch.IsOn }); };
        _liveText.Set(Loc.T("Live text"), control: _liveTextSwitch).Icon("text");
        var live = new SettingsCard();
        live.Add(_liveText);

        Choices(_position, _positions, Loc.T("Position"), "desktop", value => _preferences with { Anchor = Enum.Parse<OverlayAnchor>(value) });
        Choices(_screen, _screens, Loc.T("Screen"), "desktop", value => _preferences with { Screen = Enum.Parse<OverlayScreen>(value) });
        Choices(_left, _leftWidgets, Loc.T("Left side"), "layout", value => _preferences.SelectWidget(true, Enum.Parse<OverlayWidget>(value)));
        Choices(_right, _rightWidgets, Loc.T("Right side"), "layout", value => _preferences.SelectWidget(false, Enum.Parse<OverlayWidget>(value)));
        Choices(_size, _sizes, Loc.T("Text size"), "text", value => _preferences with { LiveTranscriptionFontSize = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture) });
        Choices(_duration, _durations, Loc.T("Result preview duration"), "history", value => _preferences with { PreviewBubbleAutoHideMilliseconds = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture) },
            Loc.T("After successful paste. Review windows stay open; errors remain visible for five seconds."));
        Spoken(_floatingSwitch, Loc.T("Live text in its own window"));
        _floatingSwitch.Toggled += (_, _) => { if (!_updating) _publish(_preferences with { FloatingLiveText = _floatingSwitch.IsOn }); };
        _width.Header = Loc.T("Width"); AutomationProperties.SetName(_width, Loc.T("Floating live-text width"));
        _height.Header = Loc.T("Height"); AutomationProperties.SetName(_height, Loc.T("Floating live-text height"));
        _width.ValueChanged += SizeChangedByUser; _height.ValueChanged += SizeChangedByUser;
        var sizes = new Grid { ColumnSpacing = 10 };
        sizes.ColumnDefinitions.Add(new()); sizes.ColumnDefinitions.Add(new());
        Grid.SetColumn(_height, 1); sizes.Children.Add(_width); sizes.Children.Add(_height);
        AutomationProperties.SetLiveSetting(_windowHint, AutomationLiveSetting.Polite);
        _windowSize.Children.Add(_windowHint); _windowSize.Children.Add(sizes);
        _floating.Set(Loc.T("Live text in its own window"), "", Loc.T("Show live text in a floating window. Drag its header to move it or its edges to resize it. Longer text scrolls."), _floatingSwitch).Below(_windowSize);
        Spoken(_detailsSwitch, Loc.T("Technical details"));
        _detailsSwitch.Toggled += (_, _) => { if (!_updating) _publish(_preferences with { TechnicalDetails = _detailsSwitch.IsOn }); };
        _details.Set(Loc.T("Technical details"), "", Loc.T("Show the audio level in dBFS and measured render frequency. Off by default."), _detailsSwitch);
        var reset = Look.Button(Loc.T("Reset"), "SecondaryButtonStyle", () => _publish(_preferences with
        {
            Screen = OverlayPreferences.Default.Screen, Anchor = OverlayPreferences.Default.Anchor, Left = OverlayPreferences.Default.Left, Right = OverlayPreferences.Default.Right
        }));
        AutomationProperties.SetName(reset, Loc.T("Reset layout"));
        _reset.Set(Loc.T("Reset layout"), Loc.T("Position, screen and both sides"), reset);
        _preview = Look.Button(Loc.T("Start"), "SecondaryButtonStyle", () => PreviewRequested?.Invoke());
        _pause = Look.Button(Loc.T("Pause"), "QuietButtonStyle", () => PauseRequested?.Invoke());
        _pause.Visibility = Visibility.Collapsed;
        _previewRow.Set(Loc.T("Preview"), "", Loc.T("Preview uses your microphone level when available, otherwise a simulated signal. Transcript text is a sample; no audio is saved."),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _pause, _preview } });
        var rows = new SettingsRows();
        foreach (var row in new[] { _previewRow, _position, _screen, _left, _right, _size, _duration, _floating, _details, _reset }) rows.Add(row);
        var more = new SettingsCard();
        more.Add(_more.Fold(Loc.T("More settings"), "", rows, open => { _moreOpen = open; ShowPreviewRuns(); }));
        // The preview can be stopped without opening the settings again.
        var stop = Look.Button(Loc.T("Stop"), "SecondaryButtonStyle", () =>
        {
            PreviewRequested?.Invoke();
            // This row is gone now, and with it the focus.
            if (FocusManager.FindFirstFocusableElement(_more) is Control next) next.Focus(FocusState.Programmatic);
        });
        Spoken(stop, Loc.T("Stop preview"));
        _previewRuns.Set(Loc.T("The preview is running"), control: stop);
        more.Add(_previewRuns);

        Pickers = [_positions, _screens, _leftWidgets, _rightWidgets, _sizes, _durations];
        var page = new StackPanel { MaxWidth = SettingsWindow.DisplayWidth, Spacing = 12, Margin = new Thickness(32, 0, 32, 28), Children = { style, live, more } };
        // A scroll viewer places content with a maximum width beside the middle after a resize, a grid does not.
        Content = new Grid { Children = { page } };
    }

    private static NumberBox Number(double value, double minimum) => new()
    {
        Value = value, Minimum = minimum, Maximum = 8192, SmallChange = 10, LargeChange = 50, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
    };

    private static void Spoken(FrameworkElement control, string name) => AutomationProperties.SetName(control, name);

    private void Choices(SettingsRow row, ChoicePicker picker, string title, string icon, Func<string, OverlayPreferences> next, string help = "")
    {
        picker.Configure(title, icon, title);
        picker.SelectionChanged += value => { if (!_updating) _publish(next(value)); };
        row.Set(title, "", help, picker);
    }

    // Style ------------------------------------------------------------------------------------

    private void AddTile(OverlayMode mode, string key, string name, string description)
    {
        var caption = Look.Text(name, "MutedBrush"); caption.HorizontalAlignment = HorizontalAlignment.Center; caption.TextAlignment = TextAlignment.Center;
        var button = new HandCursorButton
        {
            Name = key, Content = new StackPanel { Spacing = 8, Children = { Picture(mode), caption } }, Style = Look.Style("SecondaryButtonStyle"),
            Padding = new Thickness(8, 8, 8, 9), CornerRadius = Look.CardRadius, BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, name); AutomationProperties.SetHelpText(button, description);
        ToolTipService.SetToolTip(button, description);
        button.Click += (_, _) => _publish(_preferences with { Mode = mode });
        _tiles.Add(new(mode, button, caption)); _tileGrid.Children.Add(button);
    }

    // Four side by side, or two and two when the names need the room.
    private void ArrangeTiles(double width)
    {
        var columns = SettingsWindow.TextRoom(width) < 520 ? 2 : 4;
        if (_tileGrid.ColumnDefinitions.Count == columns) return;
        _tileGrid.ColumnDefinitions.Clear(); _tileGrid.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) _tileGrid.ColumnDefinitions.Add(new());
        for (var i = 0; i < _tiles.Count / columns; i++) _tileGrid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var i = 0; i < _tiles.Count; i++) { Grid.SetColumn(_tiles[i].Button, i % columns); Grid.SetRow(_tiles[i].Button, i / columns); }
    }

    // A small desktop with what the style shows on it. A picture, so its colors do not follow the theme.
    private static Border Picture(OverlayMode mode)
    {
        var white = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        StackPanel Bars(double height)
        {
            var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = height / 6, VerticalAlignment = VerticalAlignment.Center };
            foreach (var part in new[] { 0.4, 0.75, 1, 0.75, 0.4 })
                bars.Children.Add(new Rectangle { Width = height / 5, Height = height * part, RadiusX = height / 10, RadiusY = height / 10, Fill = white });
            return bars;
        }
        TextBlock Time() => new() { Text = "1:23", FontSize = 10, IsTextScaleFactorEnabled = false, Foreground = white, VerticalAlignment = VerticalAlignment.Center };
        Border Pill(double padding, params UIElement[] parts)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            foreach (var part in parts) row.Children.Add(part);
            return new() { Child = row, Background = new SolidColorBrush(Color.FromArgb(255, 9, 12, 17)), CornerRadius = new CornerRadius(12), Padding = new Thickness(padding, padding / 2, padding, padding / 2),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 8) };
        }
        Rectangle Line(double width) => new() { Width = width, Height = 3, RadiusX = 1.5, RadiusY = 1.5, Fill = white, Opacity = 0.85, HorizontalAlignment = HorizontalAlignment.Left };
        FrameworkElement shown = mode switch
        {
            OverlayMode.Stage => new Border
            {
                Background = Look.HighContrast ? new SolidColorBrush(Color.FromArgb(255, 10, 47, 92)) : Look.Brush("StageBrush"), CornerRadius = new CornerRadius(4), Width = 66, Height = 40, Padding = new Thickness(7),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 7, 7),
                Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { Bars(15), new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { Line(26), Line(18) } } } }
            },
            OverlayMode.Standard => Pill(10, new Ellipse { Width = 6, Height = 6, Fill = Look.Brush("RecordBrush"), VerticalAlignment = VerticalAlignment.Center }, Bars(13), Time()),
            OverlayMode.Compact => Pill(8, Bars(9), Time()),
            _ => new Rectangle { Width = 34, Height = 4, RadiusX = 2, RadiusY = 2, Fill = white, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5) }
        };
        var desktop = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, 1), GradientStops = { new() { Color = Color.FromArgb(255, 28, 58, 96), Offset = 0.2 }, new() { Color = Color.FromArgb(255, 58, 128, 196), Offset = 1 } } };
        var picture = new Border { Background = desktop, CornerRadius = new CornerRadius(5), Height = 64, Child = shown, FlowDirection = FlowDirection.LeftToRight };
        AutomationProperties.SetAccessibilityView(picture, AccessibilityView.Raw);
        return picture;
    }

    // State ------------------------------------------------------------------------------------

    /// <param name="liveAvailable">Whether the chosen model can show words while the user speaks.</param>
    internal void Show(OverlayPreferences preferences, bool liveAvailable)
    {
        _updating = true;
        _preferences = preferences; _liveAvailable = liveAvailable;
        foreach (var (mode, button, name) in _tiles)
        {
            var selected = mode == preferences.Mode;
            button.BorderBrush = Look.Brush(selected ? "AccentBrush" : "HairlineBrush");
            name.Foreground = Look.Brush(selected ? "TextBrush" : "MutedBrush");
            name.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            AutomationProperties.SetItemStatus(button, selected ? Loc.T("Selected") : Loc.T("Not selected"));
        }
        var stage = preferences.Mode == OverlayMode.Stage;
        var minimal = preferences.Mode == OverlayMode.Minimal;
        var widgets = !stage && !minimal;

        _liveTextSwitch.IsOn = liveAvailable && preferences.LiveText;
        _liveTextSwitch.IsEnabled = liveAvailable && !minimal;
        _liveText.State(!liveAvailable ? Loc.T("Your model gives the text after the recording.") : minimal ? Loc.T("Not shown in Minimal") : Loc.T("Your words appear while you speak"));

        _positions.SetOptions([new(nameof(OverlayAnchor.TopLeft), Loc.T("Top left"), ""), new(nameof(OverlayAnchor.TopCenter), Loc.T("Top center"), ""), new(nameof(OverlayAnchor.TopRight), Loc.T("Top right"), ""),
            new(nameof(OverlayAnchor.BottomLeft), Loc.T("Bottom left"), ""), new(nameof(OverlayAnchor.BottomCenter), Loc.T("Bottom center"), ""), new(nameof(OverlayAnchor.BottomRight), Loc.T("Bottom right"), "")], preferences.Anchor.ToString());
        _positions.IsEnabled = !stage;
        // A choice that the style does not use is kept for the others, and says so.
        _position.State(stage ? Loc.T("The dictation view is beside the tray icon") : "");
        _screens.SetOptions([new(nameof(OverlayScreen.ActiveScreen), Loc.T("Active screen"), Loc.T("Follow the screen containing the active window")),
            new(nameof(OverlayScreen.PrimaryScreen), Loc.T("Primary screen"), Loc.T("Always use your main Windows display"))], preferences.Screen.ToString());
        Choice[] sides = [.. Enum.GetValues<OverlayWidget>().Select(widget => new Choice(widget.ToString(), Label(widget), ""))];
        _leftWidgets.SetOptions(sides, preferences.Left.ToString()); _rightWidgets.SetOptions(sides, preferences.Right.ToString());
        _leftWidgets.IsEnabled = _rightWidgets.IsEnabled = widgets;
        var onlyWidgets = widgets ? "" : Loc.T("Only in Standard and Compact");
        _left.State(onlyWidgets); _right.State(onlyWidgets);

        var size = preferences.LiveTranscriptionFontSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _sizes.SetOptions([.. Enumerable.Range(10, 9).Select(n => new Choice(n.ToString(System.Globalization.CultureInfo.InvariantCulture), n.ToString(System.Globalization.CultureInfo.InvariantCulture), ""))], size, size);
        _durations.SetOptions([.. Durations.Select(duration => new Choice(duration.Milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture), Loc.T(duration.Label), ""))],
            preferences.PreviewBubbleAutoHideMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture), Loc.T("{0} milliseconds", preferences.PreviewBubbleAutoHideMilliseconds));

        _floatingSwitch.IsOn = preferences.FloatingLiveText; _floatingSwitch.IsEnabled = widgets;
        _floating.State(onlyWidgets);
        _detailsSwitch.IsOn = preferences.TechnicalDetails; _detailsSwitch.IsEnabled = preferences.Mode == OverlayMode.Standard;
        _details.State(preferences.Mode == OverlayMode.Standard ? "" : Loc.T("Only in Standard"));
        ShowWindowSize();
        _updating = false;
    }

    private static string Label(OverlayWidget widget) => widget switch
    {
        OverlayWidget.HotkeyMode => Loc.T("Hotkey mode"),
        OverlayWidget.AppName => Loc.T("App name"),
        OverlayWidget.AppIcon => Loc.T("App icon"),
        OverlayWidget.None => Loc.T("None"),
        OverlayWidget.Indicator => Loc.T("Indicator"),
        OverlayWidget.Waveform => Loc.T("Waveform"),
        OverlayWidget.Timer => Loc.T("Timer"),
        OverlayWidget.Clock => Loc.T("Clock"),
        OverlayWidget.Profile => Loc.T("Profile"),
        _ => widget.ToString()
    };

    // Preview and the window with the live text --------------------------------------------------

    internal void ShowPreview(bool visible, bool paused)
    {
        if (visible && !_previewVisible) ReadWindowSize();
        _previewVisible = visible;
        _preview.Content = visible ? Loc.T("Stop") : Loc.T("Start");
        Spoken(_preview, visible ? Loc.T("Stop preview") : Loc.T("Start preview"));
        _pause.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _pause.Content = paused ? Loc.T("Resume") : Loc.T("Pause");
        Spoken(_pause, paused ? Loc.T("Resume preview") : Loc.T("Pause preview"));
        ShowPreviewRuns();
        ShowWindowSize();
    }

    private void ShowPreviewRuns() => _previewRuns.Visibility = _previewVisible && !_moreOpen ? Visibility.Visible : Visibility.Collapsed;

    internal void ShowPlacement(LiveTextPreviewFrame? frame)
    {
        _frame = frame;
        if (frame is not null) SetWindowSize(frame.Width, frame.Height);
        ShowWindowSize();
    }

    internal void ReadWindowSize()
    {
        var saved = LiveTextPlacement.Read(WinUIProfile.DataPath("live-text-position.json"));
        SetWindowSize(_frame?.Width ?? saved?.Width ?? 420, _frame?.Height ?? saved?.Height ?? 220);
    }

    private void ShowWindowSize()
    {
        _windowSize.Visibility = _preferences.FloatingLiveText && _preferences.Mode is OverlayMode.Standard or OverlayMode.Compact ? Visibility.Visible : Visibility.Collapsed;
        _width.IsEnabled = _height.IsEnabled = _previewVisible && _liveAvailable && _preferences.LiveText;
        _windowHint.Text = !_width.IsEnabled ? Loc.T("Start the preview to change the size.")
            : _frame is { } frame ? Loc.T("Live text · {0:0}% from left · {1:0}% from top", 100d * (frame.Window.X - frame.WorkArea.X) / Math.Max(1, frame.WorkArea.Width),
                100d * (frame.Window.Y - frame.WorkArea.Y) / Math.Max(1, frame.WorkArea.Height)) : "";
        _windowHint.Visibility = _windowHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetWindowSize(double width, double height)
    {
        var updating = _updating;
        _updating = true;
        _width.Value = Math.Round(width); _height.Value = Math.Round(height);
        _updating = updating;
    }

    private void SizeChangedByUser(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updating || !_width.IsEnabled || !double.IsFinite(args.NewValue)) return;
        // Keeps the other side if the window was resized with the pointer since this page opened.
        var saved = LiveTextPlacement.Read(WinUIProfile.DataPath("live-text-position.json"));
        var width = ReferenceEquals(sender, _width) ? args.NewValue : _frame?.Width ?? saved?.Width ?? _width.Value;
        var height = ReferenceEquals(sender, _height) ? args.NewValue : _frame?.Height ?? saved?.Height ?? _height.Value;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;
        SizeRequested?.Invoke(width, height);
        ReadWindowSize();
    }
}
