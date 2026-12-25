using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The settings start page, following the macOS dashboard: activity totals and recent transcriptions.
public sealed class HomeView : UserControl
{
    // macOS estimates saved time against typing at 45 words per minute.
    private const double TypingWordsPerMinute = 45;
    private readonly StackPanel _body = new() { Spacing = 20, Padding = new Thickness(12, 0, 12, 24) };
    private HistoryReader? _reader;
    private Func<string> _shortcut = () => "";
    private IReadOnlyList<TranscriptionRecord> _records = [];
    private bool _loading;
    private bool _refreshAgain;
    private DictationPageOutput? _dictated;
    private string? _announced;
    private string? _loadError;
    internal event Action<string>? NavigateRequested;
    // Asks to open one transcription in History; carries its record id.
    internal event Action<string>? OpenRecordRequested;
    // Reports the outcome of copying from the recent list; kept across re-renders.
    private readonly TextBlock _notice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _noticeTimer;

    public HomeView()
    {
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        var title = Look.Title(Loc.T("Home"));
        title.Margin = new Thickness(12, 0, 12, 16);
        root.Children.Add(title);
        var scroll = new ScrollViewer { Content = _body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;
        _notice.Foreground = Brush("MutedBrush");
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(4);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => ShowNotice("");
    }

    internal void Connect(HistoryReader reader, Func<string> dictationShortcut, DictationPageOutput dictated)
    {
        _reader = reader;
        _shortcut = dictationShortcut;
        _dictated = dictated;
        dictated.Changed += () => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) Render(); });
    }

    internal void Present()
    {
        // Without entries the refresh draws right away that it is loading.
        if (_records.Count > 0 || _reader is null) Render();
        _ = RefreshAsync();
    }

    internal async Task RefreshAsync()
    {
        if (_reader is null) return;
        if (_loading) { _refreshAgain = true; return; }
        _loading = true;
        // While the app starts, the read waits for history retention; show loading instead of the first-run card.
        var changed = _records.Count == 0 || _loadError is not null;
        if (_records.Count == 0) Render();
        try
        {
            do
            {
                _refreshAgain = false;
                var records = await _reader.ReadAsync();
                changed |= !records.SequenceEqual(_records);
                _records = records;
                _loadError = null;
                _dictated?.ClearIfDeleted(records);
            } while (_refreshAgain);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _loadError = Loc.T("Recent activity could not be loaded from local history."); changed = true; }
        // What is on the page stays while the history has nothing new.
        finally { _loading = false; if (changed) Render(); }
    }

    private void Render()
    {
        // Without its button Windows gives the focus to the search field, and with a text field in use nothing is
        // dictated on this page.
        var focused = Look.HasFocus(_body);
        Build();
        if (focused) (FocusManager.FindFirstFocusableElement(_body) as Control)?.Focus(FocusState.Programmatic);
    }

    private void Build()
    {
        _body.Children.Clear();
        if (_dictated?.Latest is { } dictated) _body.Children.Add(Dictated(dictated, _dictated.Saved));
        if (_loadError is not null)
        {
            _body.Children.Add(Text(_loadError, 13, true));
            _body.Children.Add(Button(Loc.T("Retry"), () => _ = RefreshAsync()));
            return;
        }
        _body.Children.Add(_records.Count == 0 && !_loading ? GettingStarted() : Activity());
        _body.Children.Add(Recent());
        if (_notice.Parent is Panel parent) parent.Children.Remove(_notice);
        _body.Children.Add(_notice);
    }

    private void ShowNotice(string text)
    {
        _noticeTimer.Stop();
        _notice.Text = text;
        _notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (text.Length == 0) return;
        _noticeTimer.Start();
        // LiveSetting alone does not make Narrator read the message.
        _notice.UpdateLayout();
        (FrameworkElementAutomationPeer.FromElement(_notice) ?? FrameworkElementAutomationPeer.CreatePeerForElement(_notice))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Copy(TranscriptionRecord record) =>
        ShowNotice(ClipboardText.TrySet(record.DisplayText) ? Loc.T("Copied to the clipboard.") : Loc.T("The clipboard is busy. Try copying again."));

    private MenuFlyout RecordMenu(TranscriptionRecord record)
    {
        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = Loc.T("Copy") };
        copy.Click += (_, _) => Copy(record);
        menu.Items.Add(copy);
        var open = new MenuFlyoutItem { Text = Loc.T("Open in History") };
        open.Click += (_, _) => OpenRecordRequested?.Invoke(record.Id);
        menu.Items.Add(open);
        return menu;
    }

    // The dictation that was spoken on this page, in full. History can be off, then this is the only place it is.
    private Border Dictated(TranscriptionRecord record, bool saved)
    {
        var panel = new StackPanel { Spacing = 12 };
        var heading = Text(Loc.T("Your dictation"), 15); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        panel.Children.Add(heading);
        var text = Text(record.DisplayText, 15);
        text.IsTextSelectionEnabled = true;
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        if (_announced != record.Id) { _announced = record.Id; text.Loaded += (_, _) => Look.Announce(text); }
        panel.Children.Add(text);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Button(Loc.T("Copy"), () => Copy(record)));
        if (saved) actions.Children.Add(Button(Loc.T("Open in History"), () => OpenRecordRequested?.Invoke(record.Id)));
        else actions.Children.Add(Button(Loc.T("Remove"), () => _dictated?.Clear()));
        panel.Children.Add(actions);
        return Card(panel);
    }

    private Border GettingStarted()
    {
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(8, 12, 8, 12), HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(new TypeWhisperGlyph { Kind = "microphone", Width = 36, Height = 36, HorizontalAlignment = HorizontalAlignment.Center });
        var heading = Text(Loc.T("Ready to start dictating?"), 16);
        heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; heading.TextAlignment = TextAlignment.Center;
        panel.Children.Add(heading);
        var shortcut = _shortcut();
        if (string.IsNullOrWhiteSpace(shortcut) || shortcut == "No shortcut assigned" || shortcut == Loc.T("No shortcut assigned"))
        {
            var hint = Text(Loc.T("Assign a dictation shortcut in Shortcuts to begin."), 13, true);
            hint.TextAlignment = TextAlignment.Center;
            panel.Children.Add(hint);
        }
        else
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
            // A translation places the shortcut wherever its sentence needs it.
            var parts = Loc.T("Press {0} in any app to begin.").Split("{0}");
            if (parts[0].Trim().Length > 0) line.Children.Add(Centered(Text(parts[0].Trim(), 13, true)));
            line.Children.Add(new Border { Child = Text(shortcut, 13), Padding = new Thickness(8, 3, 8, 3), CornerRadius = new CornerRadius(5),
                Background = Brush("ElevatedBrush") });
            if (parts.Length > 1 && parts[1].Trim().Length > 0) line.Children.Add(Centered(Text(parts[1].Trim(), 13, true)));
            panel.Children.Add(line);
        }
        var setup = Button(Loc.T("Open setup wizard"), () => NavigateRequested?.Invoke("Setup"));
        setup.HorizontalAlignment = HorizontalAlignment.Center;
        setup.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(setup);
        return Card(panel);
    }

    private Border Activity()
    {
        var summary = new UsageData(_records).Summarize(UsagePeriod.AllTime);
        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(Header("stats", Loc.T("Your activity"), Loc.T("View all statistics"), "Statistics"));
        var wpm = summary.Minutes > 0 && summary.Words > 0 ? ((int)(summary.Words / summary.Minutes)).ToString() : "—";
        var saved = summary.Words / TypingWordsPerMinute - summary.Minutes;
        (string Label, string Value, string Icon)[] metrics =
        [
            (Loc.T("Words"), summary.Words.ToString("N0"), "text"), (Loc.T("Avg. WPM"), wpm, "speed"),
            (Loc.T("Apps used"), summary.KnownApps.ToString(), "desktop"), (Loc.T("Time saved"), SavedTime(saved), "history")
        ];
        var grid = new Grid { ColumnSpacing = 12 };
        foreach (var (label, value, icon) in metrics)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var tile = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(4, 14, 4, 14) };
            tile.Children.Add(new TypeWhisperGlyph { Kind = icon, Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center });
            var number = Text(value, 26); number.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; number.TextAlignment = TextAlignment.Center;
            tile.Children.Add(number);
            var caption = Text(label, 12, true); caption.TextAlignment = TextAlignment.Center;
            tile.Children.Add(caption);
            var button = new HandCursorButton
            {
                Content = tile, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0), Background = Brush("InkBrush"), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Style = (Style)Application.Current.Resources["MenuButtonStyle"]
            };
            button.Click += (_, _) => NavigateRequested?.Invoke("Statistics");
            AutomationProperties.SetName(button, Loc.T("{0}: {1}. View statistics", label, value));
            Grid.SetColumn(button, grid.Children.Count);
            grid.Children.Add(button);
        }
        panel.Children.Add(grid);
        return Card(panel);
    }

    private Border Recent()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Header("history", Loc.T("Recent transcriptions"), Loc.T("View all history"), "History"));
        if (_records.Count == 0)
        {
            var shortcut = _shortcut();
            var empty = Text(_loading ? Loc.T("Loading local history…") : string.IsNullOrWhiteSpace(shortcut) || shortcut == "No shortcut assigned" || shortcut == Loc.T("No shortcut assigned")
                ? Loc.T("Your transcriptions appear here after your first dictation.") : Loc.T("Press {0} in any app to get started.", shortcut), 13, true);
            empty.TextAlignment = TextAlignment.Center;
            empty.Margin = new Thickness(0, 14, 0, 14);
            panel.Children.Add(empty);
            return Card(panel);
        }
        // Rows span the card from edge to edge, so their hover is as wide and as square as the card.
        var rows = new StackPanel { Margin = new Thickness(-18, 4, -18, -16) };
        var recent = _records.Take(5).ToArray();
        foreach (var record in recent)
        {
            rows.Children.Add(new Border { Height = 1, Background = Brush("HairlineBrush") });
            var content = new Grid { ColumnSpacing = 12 };
            content.ColumnDefinitions.Add(new ColumnDefinition());
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var copy = new StackPanel { Spacing = 3 };
            var text = Text(record.DisplayText.ReplaceLineEndings(" "), 14);
            text.TextWrapping = TextWrapping.NoWrap; text.TextTrimming = TextTrimming.CharacterEllipsis;
            copy.Children.Add(text);
            var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            meta.Children.Add(Text(Relative(record.Timestamp), 12, true));
            if (!string.IsNullOrWhiteSpace(record.AppName)) meta.Children.Add(Text("· " + record.AppName, 12, true));
            copy.Children.Add(meta);
            content.Children.Add(copy);
            var chevron = Centered(Text("›", 18, true));
            Grid.SetColumn(chevron, 1);
            content.Children.Add(chevron);
            var button = new HandCursorButton { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(18, 10, 18, 10),
                Style = (Style)Application.Current.Resources["MenuButtonStyle"] };
            // The last row follows the card's lower corners.
            var corner = ReferenceEquals(record, recent[^1]) ? 11 : 0;
            button.CornerRadius = new CornerRadius(0, 0, corner, corner);
            button.Click += (_, _) => OpenRecordRequested?.Invoke(record.Id);
            button.ContextFlyout = RecordMenu(record);
            AutomationProperties.SetName(button, Loc.T("Open in History: {0}", text.Text));
            rows.Children.Add(button);
        }
        panel.Children.Add(rows);
        return Card(panel);
    }

    private Grid Header(string icon, string title, string link, string destination)
    {
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TypeWhisperGlyph { Kind = icon, Width = 17, Height = 17, VerticalAlignment = VerticalAlignment.Center });
        var heading = Text(title, 15); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; heading.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        Grid.SetColumn(heading, 1); header.Children.Add(heading);
        var label = Text(link + "  ›", 12, true);
        var open = new HandCursorButton { Content = label, Padding = new Thickness(6, 4, 6, 4), Style = (Style)Application.Current.Resources["MenuButtonStyle"] };
        open.Click += (_, _) => NavigateRequested?.Invoke(destination);
        AutomationProperties.SetName(open, link);
        Grid.SetColumn(open, 2); header.Children.Add(open);
        return header;
    }

    private static string SavedTime(double minutes)
    {
        if (minutes <= 0) return "—";
        var total = (int)minutes;
        return total >= 60 ? Loc.T("{0}h {1}m", total / 60, total % 60) : Loc.T("{0}m", total);
    }

    private static string Relative(DateTime timestamp)
    {
        var local = DateTime.SpecifyKind(timestamp, DateTimeKind.Utc).ToLocalTime();
        var elapsed = DateTime.Now - local;
        if (elapsed < TimeSpan.FromMinutes(1)) return Loc.T("Just now");
        if (elapsed < TimeSpan.FromHours(1)) return Loc.T("{0} min ago", (int)elapsed.TotalMinutes);
        if (elapsed < TimeSpan.FromHours(24)) return (int)elapsed.TotalHours == 1 ? Loc.T("1 hour ago") : Loc.T("{0} hours ago", (int)elapsed.TotalHours);
        if (local.Date == DateTime.Today.AddDays(-1)) return Loc.T("Yesterday");
        return local.ToString("d");
    }

    private static FrameworkElement Centered(FrameworkElement element) { element.VerticalAlignment = VerticalAlignment.Center; return element; }
    private static Border Card(UIElement child) => new()
    {
        Child = child, Padding = new Thickness(18, 16, 18, 16), Background = Brush("SurfaceBrush"), BorderBrush = Brush("HairlineBrush"),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12)
    };
    private static HandCursorButton Button(string label, Action click)
    {
        var button = new HandCursorButton { Content = label, Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        button.Click += (_, _) => click();
        return button;
    }
    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static TextBlock Text(string text, double size, bool muted = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = Brush(muted ? "MutedBrush" : "TextBrush")
    };
}
