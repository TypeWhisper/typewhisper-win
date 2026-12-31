using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>
/// The first page: everything the user said, and beside it the chosen entry in full.
/// </summary>
public sealed partial class HistoryView : UserControl
{
    private readonly HistoryReader _reader;
    private readonly HistoryActions _actions;
    private readonly IHistoryAudioService? _audio;
    private readonly DictationPageOutput _dictated;
    private readonly ReadinessLine _readiness = new();
    private readonly LongList _list = new(card: false) { TabFocusNavigation = KeyboardNavigationMode.Once };
    private readonly ScrollViewer _listScroll;
    private readonly Border _listEmpty = new() { VerticalAlignment = VerticalAlignment.Top };
    private readonly ColumnDefinition _listColumn = new() { Width = new GridLength(360) };
    private readonly Border _listSurface;
    private readonly Border _detailHost = new();
    private readonly TextBlock _notice = Text("", 13, muted: true);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _noticeTimer;
    private IReadOnlyList<TranscriptionRecord> _records = [];
    private IReadOnlyList<TranscriptionRecord> _visible = [];
    private IReadOnlyList<HistoryLine> _lines = [];
    // Where each entry and each day stands in the list, and the rows built so far.
    private readonly Dictionary<string, int> _index = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HistoryRow> _rows = new(StringComparer.Ordinal);
    private readonly HashSet<DateOnly> _collapsed = [];
    private readonly List<string> _selection = [];
    private string? _anchor;
    // Whether the page chose the entry itself. Then the newest one takes its place as soon as there is one.
    private bool _follow = true;
    // The entry that was open before a search, so that the list goes back there.
    private string? _beforeSearch;
    private (string Id, double? AtSeconds)? _pendingReveal;
    private string _query = "";
    private int _filter;
    private bool _loading = true, _refreshing, _refreshAgain;
    private string? _loadError;
    private bool _dialogOpen;
    // What to do with a row once the list is in the window again.
    private Action? _waiting;

    internal Func<bool>? CanPlayAudio { get; set; }
    internal Func<Task>? PrepareAudioPlayback { get; set; }
    // History sync identity of this PC and the devices found in the sync folder.
    internal Func<string?> LocalDeviceId { get; set; } = () => null;
    internal Func<IReadOnlyDictionary<string, TypeWhisper.Core.Services.Sync.HistorySyncDevice>> Devices { get; set; } =
        () => new Dictionary<string, TypeWhisper.Core.Services.Sync.HistorySyncDevice>();
    /// <summary>The workflows a text can be given to.</summary>
    internal Func<IReadOnlyList<WorkflowPaletteItem>> Workflows { get; set; } = () => [];
    /// <summary>Runs a workflow with a text and shows its result.</summary>
    internal Action<Workflow, string>? RunWorkflow { get; set; }
    /// <summary>The user wants to take the step that is missing before a dictation can start.</summary>
    internal event Action<DictationReadiness>? ActionRequested;
    /// <summary>Raised when the page emptied its search by itself.</summary>
    internal event Action? SearchCleared;
    /// <summary>The text of an entry was opened for changes or closed, so a step back leads somewhere else.</summary>
    internal event Action? StepChanged;
    /// <summary>Asks to look for the text in the settings instead.</summary>
    internal event Action<string>? SettingsSearchRequested;

    /// <param name="dictated">The dictation that was spoken on this page.</param>
    internal HistoryView(HistoryReader reader, HistoryActions actions, IHistoryAudioService? audio, DictationPageOutput dictated)
    {
        _reader = reader; _actions = actions; _audio = audio; _dictated = dictated;
        _rowMenu = BuildRowMenu();
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch; VerticalContentAlignment = VerticalAlignment.Stretch;
        _readiness.Requested += state => ActionRequested?.Invoke(state);

        _listScroll = new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };
        _listScroll.GettingFocus += EnterList;
        _listScroll.PreviewKeyDown += List_PreviewKeyDown;
        var listColumn = new Grid();
        listColumn.RowDefinitions.Add(new() { Height = GridLength.Auto }); listColumn.RowDefinitions.Add(new());
        Grid.SetRow(_listScroll, 1); Grid.SetRow(_listEmpty, 1);
        listColumn.Children.Add(BuildListHeader()); listColumn.Children.Add(_listScroll); listColumn.Children.Add(_listEmpty);
        _listSurface = new Border { Child = listColumn, BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(0, 1, 1, 0) };

        var detail = new Grid();
        detail.RowDefinitions.Add(new()); detail.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _notice.Margin = new Thickness(40, 8, 40, 12); _notice.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        Grid.SetRow(_notice, 1);
        detail.Children.Add(_detailHost); detail.Children.Add(_notice);
        var detailSurface = new Border { Child = detail, BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(0, 1, 0, 0) };
        Grid.SetColumn(detailSurface, 1);

        var body = new Grid();
        body.ColumnDefinitions.Add(_listColumn); body.ColumnDefinitions.Add(new());
        body.Children.Add(_listSurface); body.Children.Add(detailSurface);
        Grid.SetRow(body, 1);
        var root = new Grid();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new());
        root.Children.Add(_readiness); root.Children.Add(body);
        Content = root;

        SizeChanged += (_, _) => SizeList();
        _list.Loaded += (_, _) => ListLoaded();
        KeyDown += Page_KeyDown;
        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(6);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.OnTick(() => Notify(""));
        // A view that moves is loaded at the new place before it is unloaded at the old one.
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            StopAudioPlayback();
            // A module's view ends what it runs when it is unloaded and is built again when the page comes back.
            if (_group is null) return;
            _groupView = null;
            _detailHost.Child = null;
        };
        _dictated.Changed += () => DispatcherQueue.Enqueue(ShowDictated);
        foreach (var group in SidebarGroups) group.Changed += GroupChanged;
        ShowHeader();
        ShowEmpty();
    }

    internal void ShowReadiness(ReadinessView view)
    {
        _readiness.Show(view);
        // An empty history says how to fill it.
        var hint = view.State == DictationReadiness.Ready && view.Shortcut.Length > 0
            ? Loc.T("Press {0} in any app to begin.", ShortcutKeys.Display(view.Shortcut, ShortcutKeys.LayoutCharacter)) + "\n" : "";
        if (hint == _startHint) return;
        _startHint = hint;
        if (_records.Count == 0) ShowDetail();
    }

    private string _startHint = "";

    /// <summary>The page comes into view with the newest entry, unless the user is still editing one.</summary>
    internal void Present()
    {
        if (!Editing && _pendingReveal is null) _follow = true;
        _waiting = null;
        _ = RefreshAsync();
    }

    internal async Task RefreshAsync()
    {
        if (_refreshing) { _refreshAgain = true; return; }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                try
                {
                    _records = await _reader.ReadAsync();
                    _loadError = null;
                    _dictated.ClearIfDeleted(_records);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    AppDiagnostics.WriteFailure("history.load.failed", ex);
                    _loadError = Loc.T("History could not be loaded. Your files were not changed.");
                }
                _loading = false;
                await RefilterAsync();
            } while (_refreshAgain);
        }
        finally { _refreshing = false; }
        if (_pendingReveal is not { } reveal) return;
        _pendingReveal = null;
        await RevealAsync(reveal.Id, reveal.AtSeconds);
    }

    private TranscriptionRecord? Unsaved => _dictated is { Latest: { } latest, Saved: false } ? latest : null;
    private TranscriptionRecord? Find(string id) => Unsaved is { } unsaved && unsaved.Id == id ? unsaved : _records.FirstOrDefault(record => record.Id == id);

    // A dictation spoken on this page. With the history switched off, this is the only place that has its text.
    private async void ShowDictated()
    {
        if (_dictated.Latest is not { } latest) { _follow = true; await RefilterAsync(); return; }
        if (Editing || _group is not null) { await RefilterAsync(); return; }
        if (_dictated.Saved) { Notify(""); Reveal(latest.Id); return; }
        _selection.Clear(); _selection.Add(latest.Id);
        _anchor = latest.Id; _follow = false; _detailMode = "final";
        await RefilterAsync();
        BringIntoView(latest.Id);
        Notify(Loc.T("Not saved to History."));
    }

    /// <summary>Opens one entry. With a time, the player of the entry is set to it.</summary>
    internal async void Reveal(string id, double? atSeconds = null)
    {
        if (_loading || Find(id) is null) { _pendingReveal = (id, atSeconds); await RefreshAsync(); return; }
        await RevealAsync(id, atSeconds);
    }

    private async Task RevealAsync(string id, double? atSeconds)
    {
        if (Find(id) is not { } record) return;
        if (_selection is not [var open] || open != id || _group is not null)
        {
            if (!await CanLeaveAsync()) return;
            LeaveGroup();
            StopAudioPlayback();
            _selection.Clear(); _selection.Add(id);
            _detailMode = "final"; Notify("");
        }
        _anchor = id; _follow = false;
        bool Shows(HistoryScope scope, string search, HistoryDateRange range, string? app) =>
            HistoryWorkspace.Query([record], scope, search, range, app, _sort, DateTimeOffset.Now, localDeviceId: LocalDeviceId()).Any();
        if (!Shows(_scope, _query, _range, _app))
        {
            // Clear search and filters first; leave the mailbox or device only if it hides the entry too.
            _range = HistoryDateRange.AllTime; _app = null;
            if (_query.Length > 0) { _query = ""; _beforeSearch = null; SearchCleared?.Invoke(); }
            if (!Shows(_scope, "", _range, _app)) _scope = HistoryScope.All;
        }
        _collapsed.Remove(HistoryTexts.Day(record.Timestamp));
        await RefilterAsync();
        BringIntoView(id);
        SeekAudio(id, atSeconds);
    }

    // Search ------------------------------------------------------------------------------

    /// <summary>What the search field in the title bar does while this page is shown.</summary>
    internal PageSearch Search => new(Loc.T("Search everything you said"), () => _query, SearchFor, move =>
    {
        if (_group is not null || move == 0) FocusList();
        else MoveSelection(move, focus: false);
    });

    private async void SearchFor(string query)
    {
        query = query.Trim();
        if (query == _query) return;
        if (_query.Length == 0) _beforeSearch = _selection is [var open] ? open : null;
        _query = query;
        var back = query.Length == 0 && _follow ? _beforeSearch : null;
        if (back is not null && !Editing && Find(back) is not null) { _selection.Clear(); _selection.Add(back); _follow = false; }
        await RefilterAsync();
        if (query.Length == 0 && _selection is [var id]) BringIntoView(id);
    }

    /// <summary>What Esc does before it closes the window. False when nothing is left to do here.</summary>
    internal bool GoBack()
    {
        if (Editing) { LeaveEdit(); return true; }
        if (_query.Length > 0) { SearchFor(""); SearchCleared?.Invoke(); return true; }
        if (_selection.Count < 2) return false;
        _selection.RemoveRange(0, _selection.Count - 1);
        SelectionChanged();
        return true;
    }

    // Filtering ---------------------------------------------------------------------------

    // Thousands of long texts take a moment to search, so that happens in the background and only the last one counts.
    private async Task RefilterAsync()
    {
        var turn = ++_filter;
        if (_group is { } group) { RefilterGroup(group); return; }
        var (records, scope, query, range, app, sort, device) = (_records, _scope, _query, _range, _app, _sort, LocalDeviceId());
        var (unsaved, collapsed, now) = (Unsaved, _collapsed.ToHashSet(), DateTimeOffset.Now);
        var (visible, lines) = await Task.Run(() =>
        {
            var found = HistoryWorkspace.Query(records, scope, query, range, app, sort, now, localDeviceId: device);
            return (found, HistoryTexts.Lines(unsaved is null ? found : [unsaved, .. found], sort is HistorySort.NewestFirst or HistorySort.OldestFirst, collapsed));
        });
        if (turn != _filter) return;
        _visible = visible; _lines = lines;
        if (_selection.Count > 0)
        {
            // Everything can be selected, so each entry is looked up instead of searched for.
            var existing = _records.Select(record => record.Id).ToHashSet();
            if (Unsaved is { } dictated) existing.Add(dictated.Id);
            // Another device can delete an entry while its text is edited here. The text stays until the user leaves it.
            if (Dirty && _editedId is { } edited) existing.Add(edited);
            _selection.RemoveAll(id => !existing.Contains(id));
            if (_editedId is { } gone && !existing.Contains(gone)) EndEditing();
        }
        if (!Editing && _selection.Count < 2) ChooseEntry();
        ShowHeader();
        ShowList();
        ShowDetail();
    }

    // What the detail shows without the user choosing: the newest entry, or the first one found.
    private void ChooseEntry()
    {
        var open = _selection.FirstOrDefault();
        if (HistoryTexts.StaysOpen(open, Unsaved?.Id, _visible, _follow, _playerId is not null)) return;
        _selection.Clear();
        // Also when nothing was found: without its entry, a recording could not be stopped any more.
        StopAudioPlayback();
        if (_visible.Count == 0) return;
        _selection.Add(_visible[0].Id);
        _anchor = _visible[0].Id;
        _follow = true;
        _detailMode = "final";
    }

    // List --------------------------------------------------------------------------------

    private void SizeList()
    {
        // Before the first dictation there is nothing to choose from, and the page says so in its middle.
        var show = _records.Count > 0 || _loading || _loadError is not null || Unsaved is not null || SidebarGroups.Any(IsShown);
        _listSurface.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        // A module's view needs more room than a text.
        _listColumn.Width = new GridLength(!show ? 0 : _group is not null ? 240 : Math.Clamp(ActualWidth * 0.36, 260, 392));
    }

    private void ShowList()
    {
        SizeList();
        var now = DateTimeOffset.Now;
        var byDay = _sort is HistorySort.NewestFirst or HistorySort.OldestFirst;
        var (region, language) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        var today = HistoryTexts.Day(now.UtcDateTime);
        _index.Clear();
        var rows = new List<LongListRow>(_lines.Count);
        foreach (var line in _lines)
        {
            if (line.Record is { } record)
            {
                _index[record.Id] = rows.Count;
                var time = byDay ? DateTime.SpecifyKind(record.Timestamp, DateTimeKind.Utc).ToLocalTime().ToString("t", region) : FlyoutContents.When(record.Timestamp, now, region, language);
                rows.Add(new([record, time, record.Id == Unsaved?.Id], (_, _) => BuildRow(record, time)));
                continue;
            }
            var name = HistoryTexts.DayName(line.Day, today, language);
            _index[DayKey(line.Day)] = rows.Count;
            rows.Add(new([line, name], (_, _) => BuildDay(line, name)));
        }
        Show(rows);
    }

    private static string DayKey(DateOnly day) => "day:" + day.DayNumber;

    private void Show(List<LongListRow> rows)
    {
        ShowEmpty(rows.Count == 0);
        // A list that started over stays empty until its page scrolls to the top.
        if (!_list.Show(rows))
        {
            _listScroll.ChangeView(null, 0, null, true);
            if (_query.Length == 0 && _selection is [var open]) BringIntoView(open);
        }
        PaintSelection();
    }

    private void ShowEmpty(bool empty = true)
    {
        _listScroll.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        _listEmpty.Child = empty && _records.Count > 0 || _loading || _loadError is not null ? EmptyList() : null;
    }

    private StackPanel EmptyList()
    {
        if (_loadError is not null)
        {
            var failed = EmptyState("info", Loc.T("History unavailable"), _loadError);
            failed.Children.Add(Centered(Loc.T("Retry"), () => _ = RefreshAsync()));
            return failed;
        }
        if (_loading) return EmptyState("history", Loc.T("Loading history…"), "");
        if (_query.Length > 0 || _range != HistoryDateRange.AllTime || _app is not null)
        {
            var empty = EmptyState("search", Loc.T("No Results"), Loc.T("No entries match your search or filters."));
            if (_range != HistoryDateRange.AllTime || _app is not null || _scope.Mailbox != HistoryMailbox.All) empty.Children.Add(Centered(Loc.T("Clear Filters"), ClearFilters));
            // The same field finds settings on other pages, so somebody may look for one here.
            if (_query is { Length: > 0 } query) empty.Children.Add(Centered(Loc.T("Search settings"), () => SettingsSearchRequested?.Invoke(query)));
            return empty;
        }
        return _scope.Mailbox switch
        {
            HistoryMailbox.Inbox => EmptyState("mail", Loc.T("Inbox is Empty"), Loc.T("Entries from your other devices appear here until you mark them complete.")),
            HistoryMailbox.Failed => EmptyState("check", Loc.T("No Failed Entries"), Loc.T("Entries whose processing failed appear here.")),
            HistoryMailbox.WithAudio => EmptyState("speaker", Loc.T("No Audio Saved"), Loc.T("Turn on Keep dictation audio under Privacy to listen to new dictations again.")),
            _ => EmptyState("history", Loc.T("No History Yet"), Loc.T("Your dictations appear here once they are saved."))
        };

        static HandCursorButton Centered(string text, Action click)
        {
            var button = Look.Button(text, "SecondaryButtonStyle", click);
            button.HorizontalAlignment = HorizontalAlignment.Center;
            return button;
        }
    }

    private HandCursorButton BuildDay(HistoryLine line, string name)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = Text(name, 15, bold: true); title.VerticalAlignment = VerticalAlignment.Center;
        var fold = new TypeWhisperGlyph { Kind = line.Collapsed ? "chevron-right" : "chevron-down", Width = 10, Height = 10, Foreground = Look.Brush("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var words = Text(line.Collapsed ? line.Entries == 1 ? Loc.T("1 entry") : Loc.T("{0:N0} entries", line.Entries) : line.Words == 1 ? Loc.T("1 word") : Loc.T("{0:N0} words", line.Words), 12, muted: true);
        words.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(fold, 1); Grid.SetColumn(words, 2);
        row.Children.Add(title); row.Children.Add(fold); row.Children.Add(words);
        var button = new HandCursorButton { Content = row, Style = Look.Style("MenuButtonStyle"), CornerRadius = new CornerRadius(0), Padding = new Thickness(24, 14, 16, 8), Tag = DayKey(line.Day),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(button, line.Collapsed ? Loc.T("Expand {0} section, {1} entries", name, line.Entries) : Loc.T("Collapse {0} section, {1} entries", name, line.Entries));
        AutomationProperties.SetHeadingLevel(button, AutomationHeadingLevel.Level2);
        button.Click += (_, _) => Fold(line.Day, !line.Collapsed);
        return button;
    }

    private async void Fold(DateOnly day, bool collapse)
    {
        if (!(collapse ? _collapsed.Add(day) : _collapsed.Remove(day))) return;
        await RefilterAsync();
        // The heading was drawn again and keeps the focus.
        if (_index.TryGetValue(DayKey(day), out var index)) FocusRow(index);
    }

    private HistoryRow BuildRow(TranscriptionRecord record, string time)
    {
        var icons = new List<(string, string)>();
        if (record.InboxState == HistoryWorkspace.InboxOpen) icons.Add(("mail", Loc.T("Inbox")));
        if (record.Status != TranscriptionRecordStatus.Succeeded) icons.Add(("warning", Loc.T("Processing failed")));
        if (!string.IsNullOrWhiteSpace(record.AudioFileName)) icons.Add(("speaker", Loc.T("Audio saved")));
        var text = FlyoutContents.Line(record.DisplayText);
        var from = HistoryWorkspace.IsLocal(record, LocalDeviceId()) ? null : OriginName(record);
        var where = string.Join(" · ", new[] { record.Id == Unsaved?.Id ? Loc.T("Not saved to History.") : HistoryWorkspace.AppOf(record) ?? SourceName(HistoryWorkspace.SourceOf(record)), from }.OfType<string>());
        return Keep(new HistoryRow(record.Id, time, text.Length == 0 ? Loc.T("Untitled transcript") : text, where, icons, () => SelectRecord(record.Id)) { ContextFlyout = _rowMenu });
    }

    private HistoryRow Keep(HistoryRow row)
    {
        _rows[row.Id] = row;
        row.Unloaded += (_, _) => { if (!row.IsLoaded && _rows.GetValueOrDefault(row.Id) == row) _rows.Remove(row.Id); };
        // The same rows come back when the user returns from another page.
        row.Loaded += (_, _) => { if (_rows.TryAdd(row.Id, row)) row.Selected = IsSelected(row.Id); };
        row.Selected = IsSelected(row.Id);
        return row;
    }

    private bool IsSelected(string id) => _group is null ? _selection.Contains(id) : id == _groupEntry;
    private void PaintSelection() { foreach (var row in _rows.Values) row.Selected = IsSelected(row.Id); }

    // The list builds rows only while it is in a window. Closing the window can take it out before the request runs, and a
    // page that opens is not in there yet. The last request then waits for the list.
    private void WithList(Action show) => DispatcherQueue.Enqueue(() =>
    {
        if (_list.IsLoaded) show(); else _waiting = show;
    });

    private void ListLoaded()
    {
        if (_waiting is not { } show) return;
        _waiting = null;
        WithList(show);
    }

    private void BringIntoView(string id, bool focus = false) => WithList(() =>
    {
        if (!_index.TryGetValue(id, out var index) || _listScroll.Visibility == Visibility.Collapsed) return;
        // A row created outside the viewport needs a layout pass before it has a position to scroll to.
        var row = _list.Row(index);
        row.UpdateLayout();
        var top = row.TransformToVisual(_listScroll).TransformPoint(default).Y;
        if (top < 0 || top + row.ActualHeight > _listScroll.ViewportHeight)
            row.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = focus ? double.NaN : 0.3, AnimationDesired = false });
        if (focus) _rows.GetValueOrDefault(id)?.Button.Focus(FocusState.Keyboard);
    });

    private void FocusRow(int index) => WithList(() =>
    {
        if (index >= _index.Count) return;
        var row = _list.Row(index);
        row.UpdateLayout();
        (FocusManager.FindFirstFocusableElement(row) as Control)?.Focus(FocusState.Keyboard);
    });

    private void FocusList()
    {
        var id = _group is not null ? _groupEntry : _selection.LastOrDefault();
        if (id is not null && _index.ContainsKey(id)) BringIntoView(id, focus: true);
        else if (_index.Count > 0) FocusRow(0);
    }

    // Tab reaches the list once, at the chosen entry.
    private void EnterList(UIElement sender, GettingFocusEventArgs e)
    {
        if (e.Direction is not (FocusNavigationDirection.Next or FocusNavigationDirection.Previous) || Within(e.OldFocusedElement, _listScroll)) return;
        var id = _group is not null ? _groupEntry : _selection.LastOrDefault();
        if (id is not null && _rows.GetValueOrDefault(id) is { } row && !ReferenceEquals(e.NewFocusedElement, row.Button)) e.TrySetNewFocusedElement(row.Button);

        static bool Within(DependencyObject? element, DependencyObject part)
        {
            for (; element is not null; element = VisualTreeHelper.GetParent(element)) if (ReferenceEquals(element, part)) return true;
            return false;
        }
    }

    // Selection ---------------------------------------------------------------------------

    private void SelectRecord(string id) => SelectRecord(id, IsDown(VirtualKey.Control), IsDown(VirtualKey.Shift));

    private async void SelectRecord(string id, bool toggle, bool extend, bool focus = false)
    {
        if (!toggle && !extend && _selection is [var only] && only == id) { _follow = false; return; }
        if (!await CanLeaveAsync()) return;
        var ids = _lines.Where(line => line.Record is not null).Select(line => line.Record!.Id).ToList();
        if (extend && _anchor is { } anchor && ids.IndexOf(anchor) is >= 0 and var from)
        {
            var to = ids.IndexOf(id);
            _selection.Clear();
            _selection.AddRange(ids.GetRange(Math.Min(from, to), Math.Abs(to - from) + 1));
            // The end the user moves is the last one, so that the next step goes on from there.
            if (to < from) _selection.Reverse();
        }
        else if (toggle)
        {
            if (!_selection.Remove(id)) _selection.Add(id);
            _anchor = id;
        }
        else
        {
            _selection.Clear(); _selection.Add(id);
            _anchor = id;
        }
        SelectionChanged();
        if (focus) BringIntoView(id, focus: true);
    }

    private async void SelectAll()
    {
        if (!await CanLeaveAsync()) return;
        _selection.Clear();
        if (Unsaved is { } unsaved) _selection.Add(unsaved.Id);
        _selection.AddRange(_visible.Select(record => record.Id));
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        _follow = false;
        StopAudioPlayback();
        _detailMode = "final";
        Notify("");
        PaintSelection();
        ShowDetail();
    }

    private void MoveSelection(int offset, bool focus, bool extend = false)
    {
        var ids = _lines.Where(line => line.Record is not null).Select(line => line.Record!.Id).ToList();
        if (ids.Count == 0) return;
        var at = _selection.Count == 0 ? -1 : ids.IndexOf(_selection[^1]);
        // From the heading of a day, the next entry is the one below or above it.
        if (focus && FocusManager.GetFocusedElement(XamlRoot) is FrameworkElement { Tag: string key } && key.StartsWith("day:", StringComparison.Ordinal) && _index.TryGetValue(key, out var heading))
            at = _lines.Take(heading).Count(line => line.Record is not null) - (offset > 0 ? 1 : 0);
        var to = at < 0 && offset < 0 ? 0 : Math.Clamp(at + offset, 0, ids.Count - 1);
        if (_selection is [var only] && only == ids[to]) { if (focus) BringIntoView(only, focus: true); return; }
        SelectRecord(ids[to], toggle: false, extend, focus);
        if (!focus) BringIntoView(ids[to]);
    }

    // Keyboard ----------------------------------------------------------------------------

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dialogOpen || e.Handled) return;
        // A module's view takes its own keys, the shortcuts of this page too.
        if (_group is not null && Look.HasFocus(_detailHost)) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        var ctrl = IsDown(VirtualKey.Control);
        if (ctrl && e.Key == VirtualKey.S) { _ = SaveAsync(); e.Handled = true; return; }
        if (focused is TextBox) return;
        var inList = Look.HasFocus(_listScroll);
        if (_group is { } group)
        {
            if (e.Key == VirtualKey.Delete && _groupEntryListed && _groupEntries.FirstOrDefault(entry => entry.Id == _groupEntry) is { } chosen)
            { _ = DeleteGroupEntryAsync(group, chosen); e.Handled = true; }
            return;
        }
        // A marked part of the text is copied by the text itself.
        if (ctrl && e.Key == VirtualKey.C && focused is not TextBlock { SelectedText.Length: > 0 }) { CopySelection(); e.Handled = true; }
        else if (ctrl && e.Key == VirtualKey.A && inList)
        { SelectAll(); e.Handled = true; }
        else if (e.Key == VirtualKey.Delete && _selection.Count > 0) { _ = DeleteSelectionAsync(); e.Handled = true; }
    }

    // The rows and their scroll viewer use these keys themselves: they move the focus or the page and leave the
    // selection where it was. So the list has to come first.
    private void List_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_dialogOpen || e.Handled) return;
        var offset = e.Key switch { VirtualKey.Down => 1, VirtualKey.Up => -1, VirtualKey.Home => -_lines.Count, VirtualKey.End => _lines.Count, _ => 0 };
        if (_group is { } group)
        {
            if (e.Key is not (VirtualKey.Down or VirtualKey.Up)) return;
            MoveGroupSelection(group, offset);
        }
        else if (offset != 0) MoveSelection(offset, focus: true, extend: IsDown(VirtualKey.Shift));
        // As in every tree, the arrows to the side fold the day of an entry.
        else if (e.Key is VirtualKey.Left or VirtualKey.Right && FocusedDay(FocusManager.GetFocusedElement(XamlRoot)) is { } day) Fold(day, e.Key == VirtualKey.Left);
        else return;
        e.Handled = true;
    }

    private DateOnly? FocusedDay(object? focused)
    {
        if (_sort is not (HistorySort.NewestFirst or HistorySort.OldestFirst) || focused is not FrameworkElement { Tag: string key } || !_index.TryGetValue(key, out var index)) return null;
        return _lines[index].Day;
    }

    // Helpers -----------------------------------------------------------------------------

    /// <summary>Says how something the user did turned out, where the entry is.</summary>
    private void Notify(string text)
    {
        _noticeTimer.Stop();
        _notice.Text = text;
        _notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (text.Length == 0) return;
        _noticeTimer.Start();
        _notice.UpdateLayout();
        Look.Announce(_notice);
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);

    private static string Duration(double seconds)
    {
        var span = TimeSpan.FromSeconds(double.IsFinite(seconds) ? Math.Clamp(seconds, 0, 1e9) : 0);
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}" : $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }

    private static StackPanel EmptyState(string icon, string title, string description)
    {
        var panel = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 56, 24, 24), MaxWidth = 360 };
        panel.Children.Add(new TypeWhisperGlyph { Kind = icon, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Look.Brush("AccentBrush") });
        var heading = Text(title, 17, bold: true); heading.TextAlignment = TextAlignment.Center;
        panel.Children.Add(heading);
        if (description.Length == 0) return panel;
        var body = Text(description, 13, muted: true); body.TextAlignment = TextAlignment.Center;
        panel.Children.Add(body);
        return panel;
    }

    private static TextBlock Text(string text, double size, bool muted = false, bool bold = false)
    {
        var block = Look.Text(text, size, muted ? "MutedBrush" : "TextBrush");
        if (bold) block.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        return block;
    }
}

/// <summary>One entry in the list of the history.</summary>
internal sealed class HistoryRow : UserControl
{
    private readonly Border _mark = new() { Width = 3, HorizontalAlignment = HorizontalAlignment.Left, Background = Look.Brush("AccentBrush"), Opacity = 0 };
    private readonly Border _surface;

    internal string Id { get; }
    internal NavigationButton Button { get; }

    internal HistoryRow(string id, string time, string text, string where, IReadOnlyList<(string Icon, string Name)> states, Action choose)
    {
        Id = id;
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var line = new Grid { Padding = new Thickness(24, 12, 16, 13) };
        line.ColumnDefinitions.Add(new() { Width = time.Length == 0 ? new GridLength(0) : new GridLength(SettingsWindow.TextColumn(52) + 14) }); line.ColumnDefinitions.Add(new());
        var when = Look.Text(time, 13, "MutedBrush"); when.TextWrapping = TextWrapping.NoWrap; when.Margin = new Thickness(0, 1, 0, 0);
        var words = new StackPanel { Spacing = 4 };
        var said = Look.Text(text); said.MaxLines = 2; said.TextTrimming = TextTrimming.CharacterEllipsis; said.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        words.Children.Add(said);
        var below = new Grid { ColumnSpacing = 8 };
        below.ColumnDefinitions.Add(new()); below.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var place = Look.Caption(where); place.TextWrapping = TextWrapping.NoWrap; place.TextTrimming = TextTrimming.CharacterEllipsis; place.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        below.Children.Add(place);
        var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (icon, _) in states)
            icons.Children.Add(new TypeWhisperGlyph { Kind = icon, Width = 13, Height = 13, Foreground = Look.Brush(icon == "mail" ? "AccentBrush" : "MutedBrush") });
        Grid.SetColumn(icons, 1); below.Children.Add(icons);
        if (where.Length > 0 || states.Count > 0) words.Children.Add(below);
        Grid.SetColumn(words, 1);
        when.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        line.Children.Add(when); line.Children.Add(words);
        Button = new NavigationButton { Content = line, Tag = id, Style = Look.Style("MenuButtonStyle"), CornerRadius = new CornerRadius(0), Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Button.Click += (_, _) => choose();
        Button.Chosen += choose;
        AutomationProperties.SetName(Button, string.Join(", ", new[] { time, text, where }.Concat(states.Select(state => state.Name)).Where(part => part.Length > 0)));
        var face = new Grid();
        face.Children.Add(Button); face.Children.Add(_mark);
        Content = _surface = new Border { Child = face, BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    internal bool Selected
    {
        set
        {
            Button.IsSelected = value;
            _mark.Opacity = value ? 1 : 0;
            _surface.Background = value ? Look.Brush("SurfaceBrush") : null;
            AutomationProperties.SetItemStatus(Button, value ? Loc.T("Selected") : "");
        }
    }
}
