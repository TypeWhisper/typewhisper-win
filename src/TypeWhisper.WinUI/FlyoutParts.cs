using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The blue stage of the small window: how dictation stands, and one round button that starts or stops it.</summary>
internal sealed class FlyoutStage : UserControl
{
    private readonly LogoBars _bars = new(38, Look.Color("OnStageBrush")) { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = Look.Text("", 17, "OnStageBrush");
    private readonly TextBlock _detail = Look.Text("", 13, "OnStageBrush");
    private readonly StageKeys _keys = new(12);
    private readonly HandCursorButton _round = Look.Button("", "StageButtonStyle");
    private readonly HandCursorButton _missing = Look.Button("", "StageButtonStyle");
    private readonly TypeWhisperGlyph _microphone = new() { Kind = "microphone", Width = 21, Height = 21, Foreground = Look.Brush("OnStageButtonBrush") };
    private readonly Border _stop = new() { Width = 15, Height = 15, CornerRadius = new CornerRadius(2), Background = Look.Brush("RecordBrush") };
    private readonly StageLevel _level;
    private ReadinessView? _shown;

    /// <summary>Raised when the user presses the button; the state says what it stands for.</summary>
    internal event Action<DictationReadiness>? Requested;

    internal FlyoutStage(Func<float> level)
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _level = new StageLevel(this, _bars, level);
        _title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        AutomationProperties.SetLiveSetting(_title, AutomationLiveSetting.Polite);
        var copy = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(_title); copy.Children.Add(_detail); copy.Children.Add(_keys);
        var face = new Grid(); face.Children.Add(_microphone); face.Children.Add(_stop);
        _round.Content = face; _round.Width = _round.Height = 48; _round.MinHeight = 48; _round.Padding = new Thickness(0); _round.CornerRadius = new CornerRadius(24);
        _round.VerticalAlignment = VerticalAlignment.Center;
        _missing.FontSize = 13; _missing.MinHeight = 34; _missing.Padding = new Thickness(12, 6, 12, 6); _missing.CornerRadius = Look.ControlRadius;
        _missing.HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(_round, "FlyoutAction"); AutomationProperties.SetAutomationId(_missing, "FlyoutMissing");
        _round.Click += (_, _) => { if (_shown is { } view) Requested?.Invoke(view.State); };
        _missing.Click += (_, _) => { if (_shown is { } view) Requested?.Invoke(view.State); };
        var shell = new Grid { ColumnSpacing = 16, RowSpacing = 12 };
        shell.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); shell.ColumnDefinitions.Add(new()); shell.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        shell.RowDefinitions.Add(new() { MinHeight = 48 }); shell.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(copy, 1); Grid.SetColumn(_round, 2); Grid.SetRow(_missing, 1); Grid.SetColumnSpan(_missing, 3);
        shell.Children.Add(_bars); shell.Children.Add(copy); shell.Children.Add(_round); shell.Children.Add(_missing);
        // A contrast theme draws the stage in the window color, so it gets an outline.
        Content = new Border { Child = shell, Padding = new Thickness(16, 13, 16, 13), CornerRadius = new CornerRadius(9), Background = Look.Brush("StageBrush"),
            BorderBrush = Look.Brush("OnStageBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) };
        Show(new(DictationReadiness.Starting));
    }

    internal void Show(ReadinessView view)
    {
        if (view == _shown) return;
        var moved = _shown is not null && _shown.State != view.State;
        _shown = view;
        var ready = view.State == DictationReadiness.Ready;
        var recording = view.State == DictationReadiness.Recording;
        _title.Text = ready ? Loc.T("Just start talking") : ReadinessTexts.Title(view.State);
        _detail.Text = view.Detail; _detail.Visibility = view.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _keys.Show(ready ? view.Shortcut : "");
        var missing = ReadinessTexts.Action(view.State);
        _missing.Content = missing ?? ""; _missing.Visibility = missing is null ? Visibility.Collapsed : Visibility.Visible;
        _round.Visibility = missing is null ? Visibility.Visible : Visibility.Collapsed;
        _microphone.Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
        _stop.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        // For a moment nothing can start, and the title says why. A disabled button would give the focus away.
        _round.Opacity = ready || recording ? 1 : 0.55;
        var name = recording ? Loc.T("Finish dictation") : Loc.T("Start dictation");
        AutomationProperties.SetName(_round, name);
        AutomationProperties.SetHelpText(_round, _keys.Text.Length > 0 ? _keys.Text : _title.Text);
        ToolTipService.SetToolTip(_round, name);
        _level.Show(view);
        if (moved && IsLoaded) Look.Announce(_title);
    }

    /// <summary>Stops everything that moves, for a window that is hidden.</summary>
    internal void Rest()
    {
        _shown = null;
        _level.Show(new(DictationReadiness.Ready));
    }
}

/// <summary>One line of the small window: a dictation that unfolds when it is selected, or a command, a setting or a choice for one.</summary>
internal sealed class FlyoutRow : UserControl
{
    private readonly Border _surface;
    private readonly TextBlock _title, _where;
    private readonly StackPanel _body = new() { Spacing = 10 };
    private readonly string _text, _context;
    private readonly Action? _copy;
    private Grid? _actions;
    private HandCursorButton? _copyButton;
    private bool _selected, _problem;
    // Whether the line is a choice, and whether that is the one the setting stands at.
    private readonly bool? _current;

    internal TranscriptionRecord? Record { get; }
    internal HandCursorButton Head { get; } = new() { Style = Look.Style("MenuButtonStyle"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    /// <summary>What Enter does with this line.</summary>
    internal Action Run { get; }
    /// <summary>Opens the dictation in the large window.</summary>
    internal Action? Open { get; }
    /// <summary>What a screen reader says for this line.</summary>
    internal string Spoken { get; private set; }

    internal FlyoutRow(TranscriptionRecord record, string when, int? number, Action insert, Action copy, Action open) : this(record, insert, open,
        FlyoutContents.Line(record.DisplayText), record.AppName ?? "", string.Join(" · ", new[] { record.AppName, record.ProfileName }.Where(part => !string.IsNullOrWhiteSpace(part))))
    {
        _copy = copy;
        var time = Look.Text(when, 13, "MutedBrush"); time.TextWrapping = TextWrapping.NoWrap;
        var start = new StackPanel { Spacing = 5 };
        start.Children.Add(time); start.Children.Add(Bars(record));
        var line = Line(start, SettingsWindow.TextColumn(54) + 4);
        if (number is { } digit)
        {
            var key = $"{ShortcutKeys.Label("Ctrl", ShortcutKeys.LayoutCharacter)} {digit + 1}";
            var label = Look.Text(key, 12, "MutedBrush"); label.TextWrapping = TextWrapping.NoWrap; label.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var cap = new Border { Child = label, Padding = new Thickness(7, 1, 7, 2), CornerRadius = new CornerRadius(4), BorderBrush = Look.Brush("ControlBorderBrush"), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(cap, 2); line.Children.Add(cap);
            AutomationProperties.SetAcceleratorKey(Head, key);
        }
        Head.Content = line;
        Spoken = string.Join(", ", new[] { when, _text, _context }.Where(part => part.Length > 0));
        AutomationProperties.SetName(Head, Spoken);
    }

    /// <param name="opens">Whether the line leads somewhere, which an arrow at its end shows.</param>
    internal FlyoutRow(string icon, string title, string where, Action run, bool opens = false) : this(null, run, null, title, where, where)
    {
        var line = Line(Icon(icon), 26);
        if (opens) Ends(line, "chevron-right", 12);
        Head.Content = line;
        Describe();
    }

    /// <summary>A choice for a setting, with a check mark when the setting stands at it.</summary>
    internal FlyoutRow(FlyoutChoice choice, Action run) : this(null, run, null, choice.Title, choice.Detail, choice.Detail)
    {
        _current = choice.Current;
        var line = Line(choice.Icon.Length == 0 ? null : Icon(choice.Icon), 26);
        if (choice.Current) Ends(line, "check", 16);
        Head.Content = line;
        AutomationProperties.SetItemStatus(Head, choice.Current ? Loc.T("Selected") : "");
        Describe();
    }

    /// <summary>Another second line, such as the value a setting has now.</summary>
    /// <param name="problem">Whether it says what is wrong. That is in red and may take a second line.</param>
    internal void ShowWhere(string where, bool problem = false)
    {
        if (_where.Text == where && _problem == problem) return;
        _where.Text = where;
        if (_problem != problem)
        {
            _problem = problem;
            _where.Foreground = Look.Brush(problem ? "DangerBrush" : "MutedBrush");
            _where.TextWrapping = problem ? TextWrapping.Wrap : TextWrapping.NoWrap;
            _where.MaxLines = problem ? 3 : 0;
        }
        _where.Visibility = where.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Describe();
    }

    private void Describe()
    {
        Spoken = string.Join(", ", new[] { _text, _where.Text, _current == true ? Loc.T("Selected") : "" }.Where(part => part.Length > 0));
        AutomationProperties.SetName(Head, Spoken);
    }

    private static TypeWhisperGlyph Icon(string kind) => new() { Kind = kind, Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Left, Foreground = Look.Brush("AccentBrush") };

    private static void Ends(Grid line, string kind, double size)
    {
        var mark = new TypeWhisperGlyph { Kind = kind, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(mark, 2); line.Children.Add(mark);
    }

    private FlyoutRow(TranscriptionRecord? record, Action run, Action? open, string text, string where, string context)
    {
        Record = record; Run = run; Open = open; Spoken = "";
        (_text, _context) = (text, context);
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _title = Look.Text(text); _title.TextWrapping = TextWrapping.NoWrap; _title.TextTrimming = TextTrimming.CharacterEllipsis; _title.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        _where = Look.Text(where, 12, "MutedBrush"); _where.TextWrapping = TextWrapping.NoWrap; _where.TextTrimming = TextTrimming.CharacterEllipsis; _where.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        _where.Visibility = where.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Head.Padding = new Thickness(12, 8, 12, 8); Head.CornerRadius = new CornerRadius(7);
        _body.Children.Add(Head);
        Content = _surface = new Border { Child = _body, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1) };
    }

    private Grid Line(FrameworkElement? start, double width)
    {
        var line = new Grid { ColumnSpacing = start is null ? 0 : 10 };
        line.ColumnDefinitions.Add(new() { Width = new GridLength(start is null ? 0 : width) }); line.ColumnDefinitions.Add(new()); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (start is not null) line.Children.Add(start);
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(_title); words.Children.Add(_where);
        Grid.SetColumn(words, 1); line.Children.Add(words);
        return line;
    }

    internal bool Selected
    {
        set
        {
            if (_selected == value) return;
            _selected = value;
            _surface.Background = value ? Look.Brush("SelectionSurfaceBrush") : null;
            // A contrast theme has no second background, so the selected line gets an outline.
            _surface.BorderBrush = value && Look.HighContrast ? Look.Brush("AccentBrush") : null;
            // For a choice, being selected means that the setting stands at it.
            if (_current is null) AutomationProperties.SetItemStatus(Head, value ? Loc.T("Selected") : "");
            if (Record is null) return;
            _title.TextWrapping = value ? TextWrapping.Wrap : TextWrapping.NoWrap;
            _title.MaxLines = value ? 8 : 1;
            // Line breaks matter once the whole text shows.
            _title.Text = value ? Shortened(Record.DisplayText.Trim()) : _text;
            _where.Text = value ? _context : Record.AppName ?? "";
            _where.Visibility = _where.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (value && _actions is null) _body.Children.Add(_actions = BuildActions());
            if (_actions is not null) _actions.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static string Shortened(string text) => text.Length <= 1200 ? text : text[..1200];

    private Grid BuildActions()
    {
        var insert = Look.Button("", "PrimaryButtonStyle", Run);
        var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var name = Look.Text(Loc.T("Insert"), 13, "OnSelectionBrush"); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        var key = Look.Text(ShortcutKeys.Label("Enter", ShortcutKeys.LayoutCharacter), 13, "OnSelectionBrush"); key.Opacity = 0.75;
        words.Children.Add(name); words.Children.Add(key);
        insert.Content = words; insert.CornerRadius = new CornerRadius(5);
        AutomationProperties.SetName(insert, name.Text); AutomationProperties.SetAcceleratorKey(insert, key.Text);
        _copyButton = Look.Button(Loc.T("Copy"), "SecondaryButtonStyle", () => _copy?.Invoke()); _copyButton.CornerRadius = new CornerRadius(5);
        AutomationProperties.SetAcceleratorKey(_copyButton, ShortcutKeys.Display("Ctrl+C", ShortcutKeys.LayoutCharacter));
        var open = Look.Button("", "SecondaryButtonStyle", Open); open.CornerRadius = new CornerRadius(5);
        var large = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        large.Children.Add(new TypeWhisperGlyph { Kind = "expand", Width = 13, Height = 13, Foreground = Look.Brush("TextBrush") });
        large.Children.Add(Look.Text(Loc.T("Show in History"), 13));
        open.Content = large;
        AutomationProperties.SetName(open, Loc.T("Show in History"));
        AutomationProperties.SetAcceleratorKey(open, ShortcutKeys.Display("Ctrl+Enter", ShortcutKeys.LayoutCharacter));
        ToolTipService.SetToolTip(open, ShortcutKeys.Display("Ctrl+Enter", ShortcutKeys.LayoutCharacter));
        var line = new Grid { ColumnSpacing = 8, Margin = new Thickness(12, 0, 12, 10) };
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new()); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        line.RowDefinitions.Add(new() { Height = GridLength.Auto }); line.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetColumn(_copyButton, 1);
        line.Children.Add(insert); line.Children.Add(_copyButton); line.Children.Add(open);
        void Place(bool beside)
        {
            Grid.SetRow(open, beside ? 0 : 1); Grid.SetColumn(open, beside ? 3 : 0); Grid.SetColumnSpan(open, beside ? 1 : 4);
            open.Margin = new Thickness(0, beside ? 0 : 8, 0, 0);
        }
        Place(true);
        // Large text or a language with long words leaves the third button no room beside the others.
        line.SizeChanged += (_, _) => Place(insert.DesiredSize.Width + _copyButton.DesiredSize.Width + open.DesiredSize.Width + 3 * line.ColumnSpacing <= ActualWidth - 2 * line.Margin.Left - 2);
        return line;
    }

    internal void ShowCopied()
    {
        if (_copyButton is not null) _copyButton.Content = Loc.T("Copied");
    }

    // As many bars as the dictation took time, as high as its words are long, so each entry looks a little different.
    private static Microsoft.UI.Xaml.Shapes.Path Bars(TranscriptionRecord record)
    {
        const double step = 4, height = 10;
        var count = Math.Clamp((int)Math.Ceiling(record.DurationSeconds), 3, 13);
        var words = record.DisplayText[..Math.Min(record.DisplayText.Length, 200)].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var bars = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (var index = 0; index < count; index++)
        {
            var size = words.Length == 0 ? 3 : Math.Clamp(words[index % words.Length].Length, 2, 10);
            bars.Children.Add(new RectangleGeometry { Rect = new(index * step, (height - size) / 2, 2, size) });
        }
        var path = new Microsoft.UI.Xaml.Shapes.Path { Data = bars, Fill = Look.Brush("AccentBrush"), Width = count * step, Height = height, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAccessibilityView(path, AccessibilityView.Raw);
        return path;
    }
}
