using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

// The recordings and files by day, and the open one with its text.
public sealed partial class RecorderView
{
    private RecorderFolders? _folders;
    private CancellationTokenSource? _libraryCancellation;
    private int _libraryGeneration;
    private bool _libraryClosing;
    private Task _libraryPending = Task.CompletedTask;
    private Task _libraryMutation = Task.CompletedTask;
    private ContentDialog? _confirmation;
    private IReadOnlyList<RecorderLibraryEntry> _entries = [];
    private bool _entriesRead;
    private string? _entriesError;
    private IReadOnlyList<RecordingItem> _items = [];
    private string _query = "";
    // The entry that is open, and the one to go to once the list has it.
    private string? _openedPath, _showPath;
    private bool _wholeText;
    private bool _listQueued;
    private RowList _list = null!;
    private ScrollViewer _listScroll = null!;
    private StackPanel _empty = null!;
    private TextBlock _emptyTitle = null!, _emptyText = null!, _notice = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer _noticeTimer = null!;
    private readonly Dictionary<string, int> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RecordingRow> _rows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The page emptied its search, or there is something to search now.</summary>
    internal event Action? SearchChanged;

    /// <summary>What the search field does on this page. An empty list has nothing to find.</summary>
    internal PageSearch? Search => _items.Count == 0 && _query.Length == 0 ? null
        : new(Loc.T("Search recordings…"), () => _query, query => { _query = query; RefreshList(); }, move => { if (move >= 0) FocusRow(0); });

    private void BuildList(Grid page)
    {
        _listScroll = new ScrollViewer
        {
            Margin = new Thickness(0, 6, -20, 0), Padding = (Thickness)Application.Current.Resources["VerticalScrollGutter"], IsTabStop = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        _listScroll.Content = _list = new RowList(_listScroll);
        FollowScrolling();
        _emptyTitle = Look.Text("", 16); _emptyTitle.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; _emptyTitle.TextAlignment = TextAlignment.Center;
        _emptyText = Look.Text("", 13, "MutedBrush"); _emptyText.TextAlignment = TextAlignment.Center;
        _empty = new StackPanel { Spacing = 8, MaxWidth = 420, Margin = new Thickness(0, 56, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed, Children = { _emptyTitle, _emptyText } };
        _notice = Look.Text("", 13, "MutedBrush"); _notice.Margin = new Thickness(4, 8, 4, 4); _notice.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(8); _noticeTimer.IsRepeating = false;
        _noticeTimer.OnTick(() => Notify(""));
        Grid.SetRow(_listScroll, 1); Grid.SetRow(_empty, 1); Grid.SetRow(_notice, 2);
        page.Children.Add(_listScroll); page.Children.Add(_empty); page.Children.Add(_notice);
    }

    /// <summary>Says how something the user did turned out.</summary>
    private void Notify(string text)
    {
        if (!_built) return;
        _noticeTimer.Stop();
        _notice.Text = text;
        _notice.Visibility = Visible(text.Length > 0);
        if (text.Length == 0) return;
        _noticeTimer.Start();
        _notice.UpdateLayout();
        Look.Announce(_notice);
    }

    private void BeginLibraryRefresh()
    {
        if (_libraryClosing || _folders is null) return;
        _libraryCancellation?.Cancel();
        _libraryCancellation?.Dispose();
        _libraryCancellation = new();
        _libraryPending = RefreshLibraryAsync(++_libraryGeneration, _libraryCancellation.Token);
    }

    private async Task RefreshLibraryAsync(int generation, CancellationToken cancellationToken)
    {
        try
        {
            var library = await _folders!.ReadAsync(cancellationToken);
            if (_libraryClosing || generation != _libraryGeneration) return;
            ShowLibrary(library);
            if (library.Rest is null) return;
            // A folder that is slow to answer, for example on a drive in the network, adds its recordings later.
            library = await library.Rest.WaitAsync(cancellationToken);
            if (_libraryClosing || generation != _libraryGeneration) return;
            ShowLibrary(library);
            // A recording in such a folder can still wait for the answer about its service.
            _ = AskAboutServiceAsync();
            return;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_libraryClosing || generation != _libraryGeneration) return;
            AppDiagnostics.WriteFailure("recorder.library.read-failed", ex);
            (_entriesRead, _entriesError) = (true, Loc.T("Could not load recordings: {0}", ex.Message));
        }
        RefreshList();
    }

    private void ShowLibrary(RecorderLibrary library)
    {
        (_entries, _entriesRead, _entriesError, _folderAway) = (library.Entries, true, null, library.Unavailable);
        ShowFolder();
        RefreshList();
    }

    private RecordingItem ItemOf(RecorderLibraryEntry entry)
    {
        var item = RecordingList.Of(entry, _texts?.Of(entry.FilePath), CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture);
        // A file has the model until it is finished, and a recording that has not begun waits for it.
        return item.State == RecordingState.Transcribing && _texts is { Progress: not > 0 } && _queue.Jobs.Any(job => job.Status == FileTranscriptionStatus.Processing)
            ? item with { State = RecordingState.Waiting } : item;
    }
    private RecordingItem FileOf(FileTranscriptionJob job)
    {
        var item = RecordingList.Of(job);
        // The other way round, a file waits while a recording is being transcribed.
        if (item.State == RecordingState.Transcribing && job.Progress is not > 0 && _texts is { Current: not null, Progress: > 0 }) item = item with { State = RecordingState.Waiting };
        return _entries.FirstOrDefault(entry => Same(entry.FilePath, job.Path)) is not { } entry ? item
            : item with { Title = RecordingList.Of(entry, null, CultureInfo.CurrentUICulture, CultureInfo.CurrentCulture).Title };
    }
    private RecordingItem? Find(string path) => _items.FirstOrDefault(item => Same(item.Path, path));
    private static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    // Several things can change in the same moment, and the list is then drawn once.
    private void QueueList()
    {
        if (_listQueued || !_built || _libraryClosing) return;
        _listQueued = true;
        DispatcherQueue.Enqueue(() => { _listQueued = false; RefreshList(); });
    }

    private void RefreshList()
    {
        if (!_built || _libraryClosing || !_entriesRead) return;
        var (searchable, opened) = (Search is not null, ShowsText);
        // A recording that was added as a file by an earlier version is one entry. It shows the text of that file until it has its own.
        var files = _queue.Jobs.Where(job => _texts?.Of(job.Path) is null || !_entries.Any(entry => Same(entry.FilePath, job.Path))).Select(FileOf).ToList();
        // A file the user added is there with that text. Of a file that was changed only the last text counts.
        var watched = _watcher?.Files.GroupBy(file => file.Path, StringComparer.OrdinalIgnoreCase).Where(file => !files.Any(added => Same(added.Path, file.Key))).Select(file => RecordingList.Of(file.Last(), _watcher.Awaits(file.Last()))) ?? [];
        var recordings = _entries.Where(entry => !files.Any(file => Same(file.Path, entry.FilePath))).Select(ItemOf);
        _onlyWatched &= Watch is not null;
        _items = _onlyWatched ? [.. watched] : [.. recordings, .. files, .. watched.ToArray()];
        if (_showPath is { } show && Find(show) is not null) { (_openedPath, _showPath, _wholeText) = (show, null, false); _query = ""; }
        else show = null;
        if (_openedPath is not null && Find(_openedPath) is null) { StopAudioPlayback(); _openedPath = null; }
        var days = RecordingList.Days(_items, _query);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var rows = new List<LongListRow>();
        var focused = _rows.FirstOrDefault(row => Look.HasFocus(row.Value)).Key;
        var at = focused is not null ? _index.GetValueOrDefault(focused, -1) : -1;
        // Whoever reads an entry stays where they are, whatever is drawn again.
        var reading = show is null && _openedPath is { } read && Same(read, _drawnOpen) && TopOf(read) is { } top1 && top1 < _listScroll.ViewportHeight ? top1 : (double?)null;
        _drawnOpen = _openedPath;
        _index.Clear();
        foreach (var day in days)
        {
            var name = day.Day == DateOnly.FromDateTime(DateTimeOffset.MinValue.LocalDateTime) ? Loc.T("Date unavailable") : HistoryTexts.DayName(day.Day, today, CultureInfo.CurrentUICulture);
            var top = rows.Count > 0;
            rows.Add(new([name, top], (_, _) => DayHeading(name, top)) { Height = top ? 48 : 40 });
            for (var index = 0; index < day.Items.Count; index++)
            {
                var item = day.Items[index];
                var open = Same(item.Path, _openedPath);
                // The open one is a card of its own, and the ones around it end or begin a card there.
                var first = open || index == 0 || Same(day.Items[index - 1].Path, _openedPath);
                var last = open || index == day.Items.Count - 1 || Same(day.Items[index + 1].Path, _openedPath);
                _index[item.Path] = rows.Count;
                rows.Add(new([item, first, last, open, open && _wholeText, open && _savedRecords.ContainsKey(item.Path), open ? SpeakerLook(item) : null], (_, _) => RowFor(item, first, last, open, index > 0)) { Key = item.Path.ToUpperInvariant() });
            }
        }
        var kept = _list.Show(rows);
        if (reading is { } before)
        {
            // A list that starts over builds only what is visible. The entry being read may lie elsewhere now.
            if (!kept && _index.TryGetValue(_openedPath!, out var place)) _list.Row(place);
            StayAt(_openedPath!, before);
        }
        else if (!kept) _listScroll.ChangeView(null, 0, null, true);
        ShowEmpty(days.Count == 0);
        // The head shows the search and where a step back leads, and an entry can open or vanish without a click on it.
        if (searchable != Search is not null || opened != ShowsText) SearchChanged?.Invoke();
        if (show is not null) BringIntoView(show, focus: _presented);
        // The row the user was on was drawn again or is gone. The next one takes its place.
        else if (at >= 0) DispatcherQueue.Enqueue(() =>
        {
            if (_rows.TryGetValue(focused!, out var kept) && Look.HasFocus(kept)) return;
            if (FocusManager.GetFocusedElement(XamlRoot) is Control { IsLoaded: true } elsewhere && Look.HasFocus(this) && !Look.HasFocus(_listScroll) && elsewhere != _record) return;
            // It was drawn again where the user is, so nothing has to scroll.
            if (reading is not null && Same(focused, _openedPath) && _rows.GetValueOrDefault(focused!) is { } again) FocusInPlace(again);
            else if (_index.TryGetValue(focused!, out var now)) FocusRow(now, exact: true);
            else if (rows.Count > 0) FocusRow(Math.Min(at, rows.Count - 1));
        });
        ShowProgress();
    }

    // The entry that was open when the list was drawn the last time.
    private string? _drawnOpen;

    // Where an entry begins, from the top of what is visible, or null when it is out of sight.
    private double? TopOf(string path)
    {
        if (_rows.GetValueOrDefault(path) is not { IsLoaded: true } row) return null;
        var top = row.TransformToVisual(_listScroll).TransformPoint(default).Y;
        return top + row.ActualHeight > 0 ? top : null;
    }

    private void StayAt(string path, double top)
    {
        _listScroll.UpdateLayout();
        if (_rows.GetValueOrDefault(path) is not { } row || !row.IsLoaded && row.ActualHeight == 0) return;
        var moved = row.TransformToVisual(_listScroll).TransformPoint(default).Y - top;
        if (Math.Abs(moved) > 0.5) _listScroll.ChangeView(null, Math.Max(0, _listScroll.VerticalOffset + moved), null, true);
    }

    // The page follows the focus. Here the focus follows what was drawn, and the page stays.
    private void FocusInPlace(RecordingRow row)
    {
        if (!row.IsLoaded) { row.Loaded += Loaded; return; }
        _listScroll.BringIntoViewOnFocusChange = false;
        row.Face.Focus(FocusState.Programmatic);
        DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _listScroll.BringIntoViewOnFocusChange = true);

        void Loaded(object sender, RoutedEventArgs e)
        {
            row.Loaded -= Loaded;
            // The user can have gone on in the meantime.
            if (!Look.HasFocus(this) || Look.HasFocus(_list)) FocusInPlace(row);
        }
    }

    private void ShowEmpty(bool empty)
    {
        _empty.Visibility = Visible(empty);
        _listScroll.Visibility = Visible(!empty);
        if (!empty) return;
        (_emptyTitle.Text, _emptyText.Text) = _entriesError is { } error ? (Loc.T("Recordings unavailable"), error)
            : _onlyWatched && _query.Length == 0 ? (Loc.T("No files yet"), Loc.T("New audio and video files in it become text by themselves"))
            : _query.Length > 0 ? (Loc.T("No Results"), Loc.T("No recording has these words in its name or text."))
            : (Loc.T("No recordings yet"), Loc.T("Record a call or a video, or drop an audio or video file here. The text then appears in this list."));
    }

    private static TextBlock DayHeading(string name, bool space)
    {
        var heading = Look.Text(name); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        heading.Margin = new Thickness(2, space ? 20 : 12, 0, 8);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private RecordingRow RowFor(RecordingItem item, bool first, bool last, bool open, bool gap)
    {
        var row = new RecordingRow(item, first, last, open ? Opened(item) : null, gap && first, open && SpokenBy(item) is { Speakers.Count: var count and > 0 } ? count == 1 ? Loc.T("1 speaker") : Loc.T("{0} speakers", count) : null);
        row.Chosen += () => Open(open ? null : item.Path);
        row.MainRequested += () => RunMain(item.Path);
        row.PlayRequested += () => PlayFrom(item.Path);
        row.FillMenu = menu => FillMenu(menu, item.Path);
        _rows[item.Path] = row;
        row.Unloaded += (_, _) => { if (!row.IsLoaded && _rows.GetValueOrDefault(item.Path) == row) _rows.Remove(item.Path); };
        row.Loaded += (_, _) => { _rows[item.Path] = row; ShowProgress(item.Path); };
        return row;
    }

    // Only the bar of the entry moves; drawing the row again would take the focus and the menu from the user.
    private void ShowProgress(string? path = null)
    {
        if (_texts?.Current is { } current && (path is null || Same(path, current)) && _rows.GetValueOrDefault(current) is { } recording) recording.Progress(_texts.Progress);
        if (_queue.Jobs.FirstOrDefault(job => job.Status == FileTranscriptionStatus.Processing) is { } file && (path is null || Same(path, file.Path)) && _rows.GetValueOrDefault(file.Path) is { } row)
            row.Progress(file.Progress);
        if (_watcher is { Busy: true } watcher && watcher.Files.FirstOrDefault(file => file.Status == "Processing") is { } found && (path is null || Same(path, found.Path)))
            _rows.GetValueOrDefault(found.Path)?.Progress(watcher.Progress);
    }

    private void Open(string? path)
    {
        if (!Same(path, _playingPath)) StopAudioPlayback();
        var from = path ?? _openedPath;
        (_openedPath, _wholeText) = (path, false);
        RefreshList();
        // The step back in the window's head closes the entry first.
        SearchChanged?.Invoke();
        if (from is not null) BringIntoView(from, focus: true);
    }

    /// <summary>Whether an entry is open that a step back closes.</summary>
    internal bool ShowsText => _openedPath is not null;

    /// <summary>What a step back does on this page before it leaves it.</summary>
    internal bool GoBack()
    {
        if (_openedPath is null) return false;
        Open(null);
        return true;
    }

    /// <summary>Goes to an entry and opens it, also when it is still to come into the list.</summary>
    private void Reveal(string path)
    {
        _showPath = path;
        _query = "";
        SearchChanged?.Invoke();
        if (_items.Any(item => Same(item.Path, path))) { RefreshList(); return; }
        // The list may leave out everything but the files of the watched folder.
        if (_onlyWatched) { _onlyWatched = false; RefreshList(); }
        if (_showPath is not null) BeginLibraryRefresh();
    }

    private void BringIntoView(string path, bool focus) => DispatcherQueue.Enqueue(() =>
    {
        if (!_list.IsLoaded || _listScroll.Visibility == Visibility.Collapsed || !_index.TryGetValue(path, out var index)) return;
        var row = _list.Row(index);
        row.UpdateLayout();
        var top = row.TransformToVisual(_listScroll).TransformPoint(default).Y;
        if (top < 0 || top + Math.Min(row.ActualHeight, 160) > _listScroll.ViewportHeight)
            row.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });
        if (focus) _rows.GetValueOrDefault(path)?.Face.Focus(FocusState.Programmatic);
    });

    // The entry at this place of the list, or the next one when a heading stands there.
    private void FocusRow(int index, bool exact = false)
    {
        if (_index.Count == 0) return;
        var path = exact ? _index.FirstOrDefault(entry => entry.Value == index).Key
            : _index.Where(entry => entry.Value >= index).OrderBy(entry => entry.Value).Select(entry => entry.Key).FirstOrDefault() ?? _index.MaxBy(entry => entry.Value).Key;
        if (path is not null) BringIntoView(path, focus: true);
    }

    // The open entry ----------------------------------------------------------------------

    // A text of several hours is laid out as a whole, so the page shows its beginning until the user wants the rest.
    private const int LongText = 12_000;

    private StackPanel Opened(RecordingItem item)
    {
        var body = new StackPanel { Spacing = 14, Padding = new Thickness(0, 2, 0, 14) };
        if (item.State == RecordingState.Ready)
        {
            if ((SpeakerNotice(item) ?? SpeakerAction(item)) is { } above) body.Children.Add(above);
            if (VoiceQuestions(item) is { } questions) body.Children.Add(questions);
            bool cut;
            if (SpokenBy(item) is { Parts.Count: > 0 } spoken) body.Children.Add(SpokenParts(item, spoken, out cut));
            else
            {
                cut = !_wholeText && item.Text.Length > LongText + 2_000;
                var words = cut ? item.Text[..(item.Text.LastIndexOf(' ', LongText) is > 0 and var end ? end : LongText)] + " …" : item.Text;
                body.Children.Add(SpokenWords(item, words));
            }
            if (cut)
            {
                var more = Look.Button(Loc.T("Show the whole text"), "QuietButtonStyle", () => { _wholeText = true; RefreshList(); });
                more.Padding = new Thickness(0, 4, 0, 4);
                body.Children.Add(more);
            }
        }
        if (item.Problem is { Length: > 0 } problem) body.Children.Add(Strip("info", Look.Text(problem, 13), item.State != RecordingState.Ready));
        if (item.State != RecordingState.Damaged) body.Children.Add(BuildPlayer(item));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (item.State == RecordingState.Ready)
        {
            actions.Children.Add(Marked("copy", Loc.T("Copy text"), "PrimaryButtonStyle", () => CopyText(item.Path)));
            actions.Children.Add(Marked("export", Loc.T("Export…"), "SecondaryButtonStyle", () => _ = ExportAsync(item.Path)));
        }
        var delete = Marked("delete", item.IsRecording ? Loc.T("Delete") : Loc.T("Remove"), "SecondaryButtonStyle", () => Remove(item.Path));
        delete.IsEnabled = item.State != RecordingState.Transcribing || item.IsRecording;
        actions.Children.Add(delete);
        // Actions of modules work on the entry of the history that belongs to this text.
        if (_savedRecords.TryGetValue(item.Path, out var record) && ModuleActionMenu.For([record], Speakers?.Id) is { } modules) actions.Children.Add(modules);
        body.Children.Add(actions);
        return body;
    }

    // Actions -----------------------------------------------------------------------------

    private void RunMain(string path)
    {
        if (Find(path) is not { } item) return;
        switch (item.State)
        {
            case RecordingState.Ready: CopyText(path); break;
            case RecordingState.Waiting or RecordingState.Transcribing: Cancel(item); break;
            case RecordingState.Damaged: ShowInFolder(path); break;
            default: Transcribe(item); break;
        }
    }

    private IEnumerable<EntryActionMenu.Action> ActionsFor(string path)
    {
        if (Find(path) is not { } item) yield break;
        var ready = item.State == RecordingState.Ready;
        if (ready)
        {
            yield return new(Loc.T("Copy text · C"), () => CopyText(path));
            yield return new(Loc.T("Export…"), () => _ = ExportAsync(path));
            if (item.RecordId is { } id && SpeakersOf(id) is var speakers)
            {
                if (speakers.IsKnown) yield return new(Loc.T("Correct speakers…"), () => CorrectSpeakers(id));
                else if (CanTellApart(speakers, path)) yield return new(Loc.T("Tell speakers apart"), () => { TellApart(id, path); if (!Same(_openedPath, path)) Open(path); });
            }
        }
        if (item.State is RecordingState.Waiting or RecordingState.Transcribing) yield return new(Loc.T("Cancel"), () => Cancel(item));
        // A text that only has to be saved in its folder is not written a second time.
        else if (ready && item.Watched is { } saved) { if (saved.Status != "Completed" && _watcher?.Awaits(saved) == false) yield return new(Loc.T("Save in the folder again"), () => Transcribe(item)); }
        else if (item.State != RecordingState.Damaged)
        {
            yield return new(ready ? Loc.T("Transcribe again · T") : Loc.T("Transcribe · T"), () => Transcribe(item));
            if (item.Watched is null && ModelsFor(item) is { Count: > 0 } models) yield return new(ready ? Loc.T("Transcribe again with") : Loc.T("Transcribe with"), () => { }) { Choices = models };
        }
        yield return new(Loc.T("Show in folder · F"), () => ShowInFolder(path));
        yield return item.IsRecording ? new(Loc.T("Delete… · Del"), () => Remove(path)) : new(Loc.T("Remove from the list · Del"), () => Remove(path), item.State != RecordingState.Transcribing);
    }

    private void FillMenu(MenuFlyout menu, string path) => EntryActionMenu.Refill(menu, ActionsFor(path));

    private async void CopyText(string path)
    {
        if (Find(path) is not { State: RecordingState.Ready } item) return;
        Notify(await ClipboardText.TrySetAsync(await WordsOfAsync(item)) ? Loc.T("Transcript copied.") : Loc.T("Clipboard is unavailable. Try again."));
    }

    // The models that are ready, for this one text. The one it gets without a choice is marked.
    private IReadOnlyList<EntryActionMenu.Action> ModelsFor(RecordingItem item)
    {
        if (_session is not { } session || LocalDictationSession.TranscriptionSelectionLocked) return [];
        var used = item.IsRecording && OwnModel is { } own ? SpeechModels.Choice(session, own)?.Id : SpeechModels.Used(session);
        var ready = SpeechModels.Choices(session);
        if (ready.Length == 0) return [];
        return [.. ready.Select(choice => new EntryActionMenu.Action(choice.Label,
                () => { if (choice.Id.Split('\n', 3) is [_, var provider, var model] && Find(item.Path) is { } now) Transcribe(now, new(provider, model)); })
                { Hint = choice.Description, Chosen = choice.Id == used }),
            new(Loc.T("All models…"), () => ModelsRequested?.Invoke())];
    }

    private void Transcribe(RecordingItem item, RecordingModel? with = null)
    {
        if (_libraryClosing || !_libraryMutation.IsCompleted) return;
        // A text that only has to be saved no longer needs its file.
        if (item.Watched is { Result: not null } saved) { _ = RetryWatchedAsync(saved); return; }
        if (!System.IO.File.Exists(item.Path))
        {
            Notify(item.IsRecording ? Loc.T("The recording no longer exists.") : Loc.T("The selected media file no longer exists."));
            if (item.IsRecording) { _recorder?.ForgetDeletedFile(item.Path); BeginLibraryRefresh(); }
            return;
        }
        if (item.Watched is { } watched) _ = RetryWatchedAsync(watched);
        else if (item.File is { } job) _ = TranscribeFilesAsync([job], with);
        else _ = TranscribeAsync(item.Path, with);
    }

    private void Cancel(RecordingItem item)
    {
        if (item.Watched is { } watched) _watcher?.Cancel(watched);
        else if (item.File is { } job) _queue.Cancel(job);
        else if (_texts is { } texts) _ = texts.StopAsync(item.Path);
    }

    private void ShowInFolder(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path)) throw new System.IO.FileNotFoundException(Loc.T("The recording no longer exists."));
            FileExplorer.SelectFile(path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("Could not open recording: {0}", ex.Message)); }
    }

    private async void Remove(string path)
    {
        if (_libraryClosing || !_libraryMutation.IsCompleted || Find(path) is not { } item) return;
        if (item.Watched is { } watched)
        {
            if (Same(_playingPath, path)) StopAudioPlayback();
            if (_watcher?.Remove(watched) == true)
            {
                _savedRecords.TryRemove(path, out _);
                Notify(Loc.T("Removed from the list. The original file is unchanged."));
            }
            return;
        }
        if (item.File is { } job)
        {
            if (Same(_playingPath, path)) StopAudioPlayback();
            if (_queue.Remove(job))
            {
                _savedRecords.TryRemove(path, out _);
                Notify(Loc.T("Removed from the list. The original file is unchanged."));
            }
            return;
        }
        _libraryMutation = DeleteAsync(item);
        await _libraryMutation;
    }

    private async Task DeleteAsync(RecordingItem item)
    {
        try
        {
            var confirmation = _confirmation = Dialogs.Confirmation(Loc.T("Delete recording?"),
                Loc.T("Permanently delete {0}? This cannot be undone.", item.Title), Loc.T("Delete"), destructive: true);
            if (await Dialogs.ShowAsync(this, confirmation) != ContentDialogResult.Primary || _libraryClosing) return;
            if (Same(_playingPath, item.Path)) StopAudioPlayback();
            // Nothing may read the file any more. Its text goes with it, but only once the file is gone.
            if (_texts is not null) await _texts.StopAsync(item.Path);
            _folders!.Delete(item.Path);
            if (_texts is not null) await _texts.ForgetAsync(item.Path);
            _recorder?.ForgetDeletedFile(item.Path);
            Notify(Loc.T("Recording deleted"));
            BeginLibraryRefresh();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("Could not delete recording: {0}", ex.Message)); }
        finally { _confirmation = null; }
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || _libraryClosing || _confirmation is not null) return;
        foreach (var key in new[] { VirtualKey.Control, VirtualKey.Menu, VirtualKey.Shift, VirtualKey.LeftWindows, VirtualKey.RightWindows })
            if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        for (var node = e.OriginalSource as DependencyObject; node is not null && node != this; node = VisualTreeHelper.GetParent(node))
            if (node is TextBox or Slider) return;
        if (_rows.FirstOrDefault(row => Look.HasFocus(row.Value)).Key is not { } path) return;
        switch (e.Key)
        {
            case VirtualKey.Down or VirtualKey.Up when _rows[path].Face.FocusState != FocusState.Unfocused: Step(path, e.Key == VirtualKey.Down ? 1 : -1); break;
            case VirtualKey.C: CopyText(path); break;
            case VirtualKey.T when Find(path) is { State: not (RecordingState.Waiting or RecordingState.Transcribing or RecordingState.Damaged) } item: Transcribe(item); break;
            case VirtualKey.F: ShowInFolder(path); break;
            case VirtualKey.Delete: Remove(path); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Step(string path, int by)
    {
        var paths = _index.OrderBy(entry => entry.Value).Select(entry => entry.Key).ToList();
        var next = paths.FindIndex(entry => Same(entry, path)) + by;
        if (next >= 0 && next < paths.Count) BringIntoView(paths[next], focus: true);
        else if (next < 0) _record?.Focus(FocusState.Keyboard);
    }
}

/// <summary>A recording or a file in the list: what it is, how its text begins, and what can be done with it.</summary>
internal sealed partial class RecordingRow : UserControl
{
    private readonly ProgressBar? _bar;
    private readonly TextBlock? _share;

    /// <summary>The part that opens and closes the entry.</summary>
    internal HandCursorButton Face { get; }
    internal event Action? Chosen, MainRequested, PlayRequested;
    /// <summary>Fills the menu of the entry each time it opens.</summary>
    internal Action<MenuFlyout>? FillMenu { get; set; }

    /// <param name="body">What stands below it while it is open.</param>
    /// <param name="gap">Whether it keeps a distance to the card above it.</param>
    /// <param name="about">What the open entry says after where its sound is from.</param>
    internal RecordingRow(RecordingItem item, bool first, bool last, FrameworkElement? body, bool gap, string? about = null)
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var open = body is not null;
        var line = new Grid { ColumnSpacing = 14 };
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new());
        var icon = item.Watched is null && item.Both ? IconTile.Quiet("desktop", "microphone", 36) : IconTile.Quiet(item.Watched is not null ? "folder" : item.Kind switch
        {
            RecordingKind.Computer => "desktop", RecordingKind.Microphone => "microphone", RecordingKind.Video => "video", RecordingKind.File => "file", _ => "tape"
        }, 36);
        if (Source(item) is { } source) ToolTipService.SetToolTip(icon, source);
        line.Children.Add(icon);
        var title = Look.Text(item.Title); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.TextWrapping = TextWrapping.NoWrap; title.TextTrimming = TextTrimming.CharacterEllipsis;
        var words = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Children = { title } };
        var known = Known(item, open, about);
        var transcribing = item.State == RecordingState.Transcribing;
        if (transcribing)
        {
            var progress = new Grid { ColumnSpacing = 12 };
            progress.ColumnDefinitions.Add(new() { MaxWidth = 280 }); progress.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _bar = new ProgressBar { Maximum = 1, IsIndeterminate = true, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(_bar, Loc.T("Transcribing…"));
            _share = Look.Text(Loc.T("Transcribing…"), 13, "MutedBrush"); _share.TextWrapping = TextWrapping.NoWrap;
            Grid.SetColumn(_share, 1);
            progress.Children.Add(_bar); progress.Children.Add(_share);
            words.Children.Add(progress);
        }
        else
        {
            var below = Look.Text(known, 13, !open && item.State is RecordingState.Failed or RecordingState.Damaged ? "DangerBrush" : "MutedBrush");
            below.TextWrapping = TextWrapping.NoWrap; below.TextTrimming = TextTrimming.CharacterEllipsis;
            words.Children.Add(below);
        }
        // The button would make everything in it bold.
        foreach (var text in words.Children.OfType<TextBlock>().Skip(1).Append(_share).OfType<TextBlock>()) text.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        Grid.SetColumn(words, 1); line.Children.Add(words);
        Face = new HandCursorButton
        {
            Content = line, Style = Look.Style("MenuButtonStyle"), Padding = new Thickness(8), Margin = new Thickness(-8, 6, 0, 6), CornerRadius = Look.ControlRadius,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        Face.Click += (_, _) => Chosen?.Invoke();
        AutomationProperties.SetName(Face, item.Title + ", " + (transcribing ? Loc.T("Transcribing…") : known));
        Look.SetStatus(Face, open ? Loc.T("Open") : "");

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (!open || item.State != RecordingState.Ready)
        {
            var main = Main(item.State);
            main.Margin = new Thickness(0, 0, 6, 0);
            main.Click += (_, _) => MainRequested?.Invoke();
            AutomationProperties.SetName(main, main.Tag + ", " + item.Title);
            actions.Children.Add(main);
        }
        if (!open && item.State != RecordingState.Damaged) actions.Children.Add(Icon("play", Loc.T("Play audio"), item.Title, () => PlayRequested?.Invoke()));
        var more = Icon("more", Loc.T("More actions"), item.Title, null);
        // A menu without any item never opens, so it starts with one.
        var menu = EntryActionMenu.Create([new("…", () => { })]);
        menu.Opening += (_, _) => FillMenu?.Invoke(menu);
        more.Flyout = menu;
        actions.Children.Add(more);

        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(actions, 1); row.Children.Add(Face); row.Children.Add(actions);
        var content = new StackPanel { Children = { row } };
        // In line with the words, not with the icon.
        if (body is not null) { body.Margin = new Thickness(50, 0, 0, 0); content.Children.Add(body); }
        if (!last) content.Children.Add(new Border { Height = 1, Margin = new Thickness(50, 0, 0, 0), Background = Look.Brush("HairlineBrush") });
        var (top, bottom) = (first ? Look.CardRadius.TopLeft : 0, last ? Look.CardRadius.BottomLeft : 0);
        Content = new Border
        {
            Child = content, Padding = new Thickness(16, 0, 10, 0), Margin = new Thickness(0, gap ? 8 : 0, 0, 0), Background = Look.Brush("SurfaceBrush"), CornerRadius = new CornerRadius(top, top, bottom, bottom),
            BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = Look.HighContrast ? new Thickness(1, first ? 1 : 0, 1, last ? 1 : 0) : default
        };
        var context = EntryActionMenu.Create([new("…", () => { })]);
        context.Opening += (_, _) => FillMenu?.Invoke(context);
        Face.ContextFlyout = context;
    }

    /// <summary>How much of the sound is transcribed, from 0 to 1, or null when nobody knows.</summary>
    internal void Progress(double? share)
    {
        if (_bar is null || _share is null) return;
        _bar.IsIndeterminate = share is not > 0;
        _bar.Value = share ?? 0;
        _share.Text = share is > 0 ? Loc.T("Transcribing, {0}%", (int)(share.Value * 100)) : Loc.T("Transcribing…");
        AutomationProperties.SetName(_bar, _share.Text);
    }

    private static string Known(RecordingItem item, bool open, string? about)
    {
        if (!open && item.State is RecordingState.Failed or RecordingState.Damaged && item.Problem is { Length: > 0 } problem) return problem.ReplaceLineEndings(" ");
        var parts = new List<string?> { item.At == DateTimeOffset.MinValue ? null : item.At.ToLocalTime().ToString("t", CultureInfo.CurrentCulture), item.Length is { } length ? RecordingList.Clock(length) : null };
        if (open)
        {
            parts.Add(Source(item));
            parts.Add(about);
            parts.Add(item.Model);
        }
        else parts.Add(item.State switch
        {
            RecordingState.Ready => RecordingList.Preview(item.Text), RecordingState.Waiting => Loc.T("Waiting to be transcribed"),
            RecordingState.Asking => Loc.T("Not transcribed yet · your answer is missing"), _ => null
        });
        return string.Join(" · ", parts.Where(part => !string.IsNullOrEmpty(part)));
    }

    private static string? Source(RecordingItem item) => item.Kind switch
    {
        RecordingKind.Computer when item.Both => Loc.T("Computer sound and microphone"), RecordingKind.Computer => Loc.T("Computer sound"), RecordingKind.Microphone => Loc.T("Microphone"), _ => null
    };

    private static HandCursorButton Main(RecordingState state)
    {
        var (icon, text) = state switch
        {
            RecordingState.Ready => ("copy", Loc.T("Copy")), RecordingState.Waiting or RecordingState.Transcribing => ("", Loc.T("Cancel")), RecordingState.Failed => ("", Loc.T("Try again")),
            RecordingState.Damaged => ("folder", Loc.T("Show in folder")), _ => ("text", Loc.T("Transcribe"))
        };
        var button = Look.Button("", "SecondaryButtonStyle"); button.Tag = text;
        var words = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        button.Content = icon.Length == 0 ? words : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TypeWhisperGlyph { Kind = icon, Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") }, words } };
        return button;
    }

    private static HandCursorButton Icon(string icon, string name, string title, Action? click)
    {
        var button = Look.Button("", "IconButtonStyle", click);
        button.Content = new TypeWhisperGlyph { Kind = icon, Width = 15, Height = 15, Foreground = Look.Brush("MutedBrush") };
        button.Padding = new Thickness(0); button.Width = 36; button.Height = 34;
        AutomationProperties.SetName(button, name + ", " + title);
        ToolTipService.SetToolTip(button, name);
        return button;
    }
}
