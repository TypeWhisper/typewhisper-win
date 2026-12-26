using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>
/// The start page: the blue stage where a dictation starts, and below it on a sheet the text spoken here, the latest
/// transcriptions and the totals.
/// </summary>
public sealed class HomeView : UserControl
{
    // macOS estimates saved time against typing at 45 words per minute.
    private const double TypingWordsPerMinute = 45;
    private const double NarrowBelowWidth = 560;
    private readonly HomeStage _stage;
    private readonly StackPanel _body = new() { Spacing = 24, MaxWidth = 880, Margin = new Thickness(32, 24, 32, 28) };
    private HistoryReader? _reader;
    private IReadOnlyList<TranscriptionRecord> _records = [];
    private bool _loading;
    private bool _refreshAgain;
    private DictationPageOutput? _dictated;
    private string? _announced;
    private string? _loadError;
    private bool _narrow;
    internal event Action<string>? NavigateRequested;
    // The button on the stage; the state says what it stands for.
    internal event Action<DictationReadiness>? ActionRequested;
    // Asks to open one transcription in History; carries its record id.
    internal event Action<string>? OpenRecordRequested;
    // Reports the outcome of copying from the recent list; kept across re-renders.
    private readonly TextBlock _notice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _noticeTimer;

    /// <param name="level">How loud the microphone is while a dictation records.</param>
    internal HomeView(Func<float> level)
    {
        _stage = new HomeStage(level);
        _stage.Requested += state => ActionRequested?.Invoke(state);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(_stage);
        // A scroll viewer places content with a maximum width beside the middle after a resize, a grid does not.
        var scroll = new ScrollViewer { Content = new Grid { Children = { _body } }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        // A contrast theme has no blue stage, so a line shows where the sheet begins.
        var sheet = new Border { Child = scroll, Background = Brush("InkBrush"), CornerRadius = Look.SheetRadius,
            BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(0, Look.HighContrast ? 1 : 0, 0, 0) };
        Grid.SetRow(sheet, 1);
        root.Children.Add(sheet);
        Content = root;
        SizeChanged += (_, e) =>
        {
            _stage.Arrange(e.NewSize);
            var narrow = e.NewSize.Width < NarrowBelowWidth;
            if (_narrow == narrow) return;
            _narrow = narrow;
            Render();
        };
        _notice.Foreground = Brush("MutedBrush");
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(4);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => ShowNotice("");
    }

    internal void Connect(HistoryReader reader, DictationPageOutput dictated)
    {
        _reader = reader;
        _dictated = dictated;
        dictated.Changed += () => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) Render(); });
    }

    internal void ShowReadiness(ReadinessView view) => _stage.Show(view);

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
        if (Recent() is { } recent) _body.Children.Add(Section(Loc.T("Recent transcriptions"), recent, Loc.T("View all history"), "History"));
        if (_records.Count > 0) _body.Children.Add(Section(Loc.T("Your activity"), Activity(), Loc.T("View all statistics"), "Statistics"));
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
    private StackPanel Dictated(TranscriptionRecord record, bool saved)
    {
        var panel = new StackPanel { Spacing = 14, Padding = new Thickness(0, 14, 0, 16) };
        var text = Text(record.DisplayText, 16);
        text.IsTextSelectionEnabled = true;
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        if (_announced != record.Id) { _announced = record.Id; text.Loaded += (_, _) => Look.Announce(text); }
        panel.Children.Add(text);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(Button(Loc.T("Copy"), () => Copy(record)));
        if (saved) actions.Children.Add(Button(Loc.T("Open in History"), () => OpenRecordRequested?.Invoke(record.Id)));
        else actions.Children.Add(Button(Loc.T("Remove"), () => _dictated?.Clear()));
        panel.Children.Add(actions);
        var card = new SettingsCard();
        card.Children.Add(panel);
        return Section(Loc.T("Your dictation"), card);
    }

    // The four totals in one card, two by two in a narrow window.
    private SettingsCard Activity()
    {
        var summary = new UsageData(_records).Summarize(UsagePeriod.AllTime);
        var wpm = summary.Minutes > 0 && summary.Words > 0 ? ((int)(summary.Words / summary.Minutes)).ToString() : "—";
        var saved = summary.Words / TypingWordsPerMinute - summary.Minutes;
        (string Label, string Value)[] totals =
        [
            (Loc.T("Words"), summary.Words.ToString("N0")), (Loc.T("Avg. WPM"), wpm), (Loc.T("Apps used"), summary.KnownApps.ToString()), (Loc.T("Time saved"), SavedTime(saved))
        ];
        var columns = _narrow ? 2 : 4;
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 14, Padding = new Thickness(0, 14, 0, 16) };
        for (var i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new());
        for (var i = 0; i < totals.Length; i++)
        {
            if (i % columns == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var total = new StackPanel { Spacing = 2 };
            var (value, label) = (Look.Title(totals[i].Value, 24), Text(totals[i].Label, 12, true));
            // Read as one: what is counted and the number, which is no heading.
            AutomationProperties.SetAccessibilityView(value, AccessibilityView.Raw);
            AutomationProperties.SetName(label, totals[i].Label + ": " + totals[i].Value);
            total.Children.Add(value); total.Children.Add(label);
            Grid.SetColumn(total, i % columns); Grid.SetRow(total, i / columns);
            grid.Children.Add(total);
        }
        var card = new SettingsCard();
        card.Children.Add(grid);
        return card;
    }

    private SettingsCard? Recent()
    {
        // The one spoken here is already on the page, in full.
        var above = _dictated is { Latest: { } latest, Saved: true } ? latest.Id : null;
        var recent = _records.Where(record => record.Id != above).Take(5).ToArray();
        if (recent.Length == 0 && _records.Count > 0) return null;
        var card = new SettingsCard();
        if (recent.Length == 0)
        {
            var empty = Text(_loading ? Loc.T("Loading local history…") : Loc.T("Your transcriptions appear here after your first dictation."), 13, true);
            empty.Margin = new Thickness(0, 16, 0, 18);
            card.Children.Add(empty);
            return card;
        }
        foreach (var record in recent)
        {
            var text = record.DisplayText.ReplaceLineEndings(" ");
            var row = new LinkRow(null, text) { TitleLines = 2, ContextFlyout = RecordMenu(record) };
            row.State(string.IsNullOrWhiteSpace(record.AppName) ? Relative(record.Timestamp) : Relative(record.Timestamp) + " · " + record.AppName);
            row.Click += (_, _) => OpenRecordRequested?.Invoke(record.Id);
            AutomationProperties.SetName(row, Loc.T("Open in History: {0}", text));
            card.Add(row);
        }
        return card;
    }

    // A heading above its card, with the way to the whole page at the end of the line.
    private StackPanel Section(string title, FrameworkElement card, string? link = null, string destination = "")
    {
        var header = new Grid { ColumnSpacing = 8, MinHeight = 30, Padding = new Thickness(18, 0, 10, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var heading = Text(title, 15); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; heading.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        header.Children.Add(heading);
        if (link is not null)
        {
            var open = Look.Button(link, "QuietButtonStyle", () => NavigateRequested?.Invoke(destination));
            open.FontSize = 13; open.MinHeight = 28; open.Padding = new Thickness(8, 3, 8, 4);
            Grid.SetColumn(open, 1); header.Children.Add(open);
        }
        return new StackPanel { Spacing = 6, Children = { header, card } };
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
