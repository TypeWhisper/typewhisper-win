using TypeWhisper.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;

namespace TypeWhisper.WinUI;

public sealed partial class FileTranscriptionView : UserControl
{
    private readonly FileTranscriptionQueue _queue = new(new FileTranscriptionQueueStore(WinUIProfile.DataPath("file-queue.json")));
    private readonly StackPanel _body = new() { Spacing = 14 };
    private readonly HandCursorButton _headingHelp = SettingsHelp.Button(Loc.T("File transcription"), "");
    private readonly TextBlock _notice = Text("", 12, true);
    private readonly Breadcrumbs _crumbs = new();
    private readonly Border _primaryHost = new();
    private readonly Border _footer = new() { BorderThickness = new Thickness(0, 1, 0, 0) };
    private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private LocalDictationSession? _session;
    private readonly ScrollViewer _scroll;
    private FileTranscriptionJob? _result;
    private FileTranscriptionJob? _selectedJob;
    private ChoicePicker? _formatPicker;
    private string _format = "txt";
    private bool _picking;
    private ContentDialog? _recoveryDialog;
    private Task _recoveryOperation = Task.CompletedTask;
    private Task _exportOperation = Task.CompletedTask;
    // History records saved for results of this session, by job. Module record actions act on them. Results are
    // accepted on the queue's thread and shown on the UI thread.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TypeWhisper.ModuleKit.ModuleRecordInfo> _savedRecords = new();
    // Module option content, created once when the queue first shows it. Content that failed is left out.
    private List<UIElement>? _moduleOptions;
    internal event Action? ExitRequested;
    /// <summary>A result was opened or closed, so a step back leads somewhere else.</summary>
    internal event Action? StepChanged;
    /// <summary>Whether the text of a file is open. A step back leads to the list of files first.</summary>
    internal bool ShowsResult => (_watchTab ? (object?)_watchResult : _result) is not null;
    private bool _showedResult;

    public FileTranscriptionView()
    {
        var root = new Grid { Background = Brush("InkBrush"), RowSpacing = 10, Padding = new Thickness(12, 0, 12, 0) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new()); root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new StackPanel { Spacing = 14 };
        _tabs.SetItems([new("queue", Loc.T("Files")), new("watch", Loc.T("Watch folder"))], "queue");
        _tabs.SelectionChanged += id => { _watchTab = id == "watch"; _result = null; Render(); _tabs.SelectedControl.Focus(FocusState.Programmatic); };
        header.Children.Add(_crumbs);
        header.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _tabs, _headingHelp } }); root.Children.Add(header);
        _scroll = new ScrollViewer { Margin = new Thickness(0, 0, -20, 0), Padding = (Thickness)Application.Current.Resources["VerticalScrollGutter"], Content = _body, HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(_scroll, 1); root.Children.Add(_scroll);
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite); Grid.SetRow(_notice, 2); root.Children.Add(_notice);
        var footer = new Grid { MinHeight = 76, RowSpacing = 10 };
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var actionRow = new Grid { ColumnSpacing = 8 };
        actionRow.ColumnDefinitions.Add(new()); actionRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        actionRow.Children.Add(_actions); Grid.SetColumn(_primaryHost, 1); actionRow.Children.Add(_primaryHost);
        Grid.SetRow(actionRow, 1); footer.Children.Add(actionRow);
        _footer.Child = footer; _footer.BorderBrush = Brush("HairlineBrush");
        Grid.SetRow(_footer, 3); root.Children.Add(_footer);
        Content = root;
        OngoingWorkBar.KeepClear(_notice, _footer);
        _queue.Changed += () =>
        {
            // Background progress must not replace a transcript the user is selecting or reading.
            void UpdateQueue() { if (!_watchTab && _result is null) Render(); }
            if (DispatcherQueue.HasThreadAccess) UpdateQueue();
            else DispatcherQueue.Enqueue(UpdateQueue);
        };
        EntryActionMenu.Attach(this, () => EntryActionMenu.FromButtons(_actions));
        InitializeWatcher();
        Render();
    }
    internal void Connect(LocalDictationSession session)
    {
        _session = session;
        if (_watcher.Settings?.StartWithApp == true) _watcher.Start();
        session.Changed += () => DispatcherQueue.Enqueue(() => { if (IsLoaded && !_watchTab && !_queue.Running && !_picking && _result is null) Render(); });
    }
    internal void Present() { _notice.Text = Loc.T("Uses the model selected under All models. Cloud providers receive the selected audio when you choose Start."); Render(); }
    internal void Stop() { _queue.Cancel(); _recoveryDialog?.Hide(); }
    internal bool ContainsSource(string path) => _queue.Jobs.Any(job =>
        string.Equals(job.Path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
    internal async Task ShutdownAsync()
    {
        IsEnabled = false;
        var drain = _queue.ShutdownAsync();
        _recoveryDialog?.Hide();
        _watchTimer.Stop();
        await Task.WhenAll(_recoveryOperation, drain, _exportOperation, _watcher.ShutdownAsync());
    }
    internal void GoBack()
    {
        if (_picking) return;
        if (_formatPicker?.IsPopupOpen == true) { _formatPicker.ClosePopup(); return; }
        if (_watchTab && _watchResult is not null) { _watchResult = null; Render(); FocusPrimaryAction(); }
        else if (_result is not null) { _result = null; Render(); FocusPrimaryAction(); }
        else ExitRequested?.Invoke();
    }
    private void Render()
    {
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        var restoreFocus = false;
        for (var current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current == _body || current == _actions || current == _primaryHost || current == _crumbs) { restoreFocus = true; break; }
        var previousName = focused is FrameworkElement element ? AutomationProperties.GetName(element) : "";
        _primaryHost.Child = null;
        RenderContent();
        if (_showedResult != ShowsResult) { _showedResult = ShowsResult; StepChanged?.Invoke(); }
        // Without a file there is nothing to start yet, only something to choose.
        _footer.Visibility = _watchTab || _result is not null || _queue.Jobs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var primary = _actions.Children.OfType<HandCursorButton>().LastOrDefault(button =>
            button.Style == (Style)Application.Current.Resources["PrimaryButtonStyle"] || button.Content?.ToString() == Loc.T("Cancel run · Enter"));
        if (primary is not null) { _actions.Children.Remove(primary); _primaryHost.Child = primary; }
        if (!_watchTab && (_queue.Running || _picking))
            foreach (var action in _actions.Children.OfType<Control>()) action.IsEnabled = false;
        if (restoreFocus) DispatcherQueue.Enqueue(() =>
        {
            if (!IsLoaded || (_watchTab && _watchEditing)) return;
            UpdateLayout();
            var candidates = _body.Children.OfType<Control>().Concat(_actions.Children.OfType<Control>());
            var replacement = string.IsNullOrEmpty(previousName) ? null : candidates.FirstOrDefault(c => AutomationProperties.GetName(c) == previousName);
            var next = replacement ?? _primaryHost.Child as Control;
            if (next is { IsEnabled: true }) next.Focus(FocusState.Keyboard);
        });
    }

    private void FocusPrimaryAction()
    {
        DispatcherQueue.Enqueue(() =>
        {
            UpdateLayout();
            if (_primaryHost.Child is Control { IsEnabled: true } primary) primary.Focus(FocusState.Keyboard);
        });
    }
    private void RenderContent()
    {
        _body.Children.Clear(); _actions.Children.Clear(); _formatPicker = null; _primaryAction = null;
        SettingsHelp.Update(_headingHelp, _watchTab
            ? Loc.T("Watch a folder for audio and video files. Finished files are transcribed and exported automatically while TypeWhisper is running, using the model selected under All models.")
            : Loc.T("Choose audio or video files to transcribe using the model selected under All models. Up to 20 files, maximum 5 hours per file. Turn on queue recovery to keep results after closing the app."));
        if (_watchTab) { RenderWatcher(); return; }
        _crumbs.SetItems(new(Loc.T("Files"), _result is null ? null : () => { _result = null; Render(); }), new(_result is null ? Loc.T("Queue") : Loc.T("Result")));
        if (_result is not null) { RenderResult(_result); return; }
        var recovery = new CheckBox
        {
            Content = Loc.T("Remember this queue after restart"), IsChecked = _queue.RecoveryEnabled,
            IsEnabled = !_queue.Running && !_picking
        };
        AutomationProperties.SetName(recovery, Loc.T("Remember file queue after restart"));
        void ChangeRecovery()
        {
            var enabled = recovery.IsChecked == true;
            var saved = _queue.SetRecoveryEnabled(enabled);
            _notice.Text = saved ? enabled
                ? Loc.T("Queue recovery is on. Saved jobs require an explicit start or retry after restart.")
                : Loc.T("Queue recovery is off. Saved recovery data was removed; this session’s results remain available.")
                : _queue.RecoveryError ?? Loc.T("The recovery setting could not be changed.");
            Render();
        }
        recovery.Checked += (_, _) => ChangeRecovery();
        recovery.Unchecked += (_, _) => ChangeRecovery();
        var recoveryContent = new StackPanel { Spacing = 6 };
        var recoveryRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        recoveryRow.Children.Add(recovery);
        recoveryRow.Children.Add(SettingsHelp.Button(Loc.T("Queue recovery"), Loc.T("Recovery saves file paths and transcripts locally, including when History is off. Original media files are not copied. Turn recovery off to remove its saved data.")));
        recoveryContent.Children.Add(recoveryRow);
        _body.Children.Add(new Expander { Style = Look.Style("FoldOutStyle"), Header = _queue.RecoveryEnabled ? Loc.T("Queue recovery is on") : Loc.T("Queue recovery"), Content = recoveryContent, HorizontalAlignment = HorizontalAlignment.Stretch });
        foreach (var option in ModuleOptions()) _body.Children.Add(option);
        if (_queue.RecoveryError is { } recoveryError) _body.Children.Add(Text(recoveryError, 12, true));
        if (_queue.RecoveryError is not null)
        {
            var discardRecovery = Button(Loc.T("Discard saved queue data…"), () =>
            {
                if (_recoveryOperation.IsCompleted) _recoveryOperation = DiscardRecoveryAsync();
            }, destructive: true);
            discardRecovery.IsEnabled = !_queue.Running && !_picking;
            _body.Children.Add(discardRecovery);
        }
        var dropContent = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        dropContent.Children.Add(new TypeWhisperGlyph { Kind = "file", Width = 28, Height = 28, HorizontalAlignment = HorizontalAlignment.Center });
        dropContent.Children.Add(Text(Loc.T("Drop audio or video files here"), 15));
        var importActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        var browse = Button(Loc.T("Choose files…"), async () => await ChooseFiles()); browse.IsEnabled = !_queue.Running && !_picking; importActions.Children.Add(browse);
        dropContent.Children.Add(importActions);
        dropContent.Children.Add(Text(Loc.T("Audio & video · up to 20 files · maximum 5 hours per file"), 11, true));
        var drop = new Border { Child = dropContent, Background = Brush("SurfaceBrush"), BorderBrush = Brush("HairlineBrush"), BorderThickness = new Thickness(1), CornerRadius = Look.CardRadius, Padding = new Thickness(16, 40, 16, 40), AllowDrop = true };
        drop.DragOver += (_, e) => { e.AcceptedOperation = !_queue.Running && !_picking && e.DataView.Contains(StandardDataFormats.StorageItems) ? DataPackageOperation.Copy : DataPackageOperation.None; drop.BorderBrush = Brush(e.AcceptedOperation == DataPackageOperation.Copy ? "AccentBrush" : "HairlineBrush"); };
        drop.DragLeave += (_, _) => drop.BorderBrush = Brush("HairlineBrush");
        drop.Drop += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                if (_queue.Running || _picking || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
                var items = await e.DataView.GetStorageItemsAsync();
                AddPaths(items.OfType<StorageFile>().Select(file => file.Path));
                if (items.Any(item => item is not StorageFile)) _notice.Text += " " + Loc.T("Folders are not supported.");
            }
            catch (Exception) { _notice.Text = Loc.T("Could not accept this drop. Try Choose files instead."); }
            finally { drop.BorderBrush = Brush("HairlineBrush"); deferral.Complete(); }
        };
        if (_queue.Jobs.Count == 0) _body.Children.Insert(0, drop);
        else _actions.Children.Add(Button(Loc.T("Add files…"), async () => await ChooseFiles()));
        if (_session?.IsReady != true) _body.Children.Add(Text(Loc.T("Choose a ready model under All models before starting."), 12, true));
        else if (!_queue.Running && !_session.CanTranscribeFile) _body.Children.Add(Text(Loc.T("Finish the current recording or model operation before starting."), 12, true));
        if (_queue.Jobs.Count > 0)
        {
            _body.Children.Add(Text((_queue.Jobs.Count == 1 ? Loc.T("1 file") : Loc.T("{0} files", _queue.Jobs.Count)) + " · " + (_session?.ActiveModelName ?? Loc.T("No model selected")), 12, true));
            if (_selectedJob is null || !_queue.Jobs.Contains(_selectedJob)) _selectedJob = _queue.Jobs.FirstOrDefault();
            foreach (var job in _queue.Jobs) AddRow(job);
        }
        if (!_queue.Running && _selectedJob is { } selected)
        {
            var remove = Button(Loc.T("Remove · Del"), () => RemoveSelected(), destructive: true); remove.IsEnabled = !_picking;
            _actions.Children.Add(remove);
            if (selected.Status is FileTranscriptionStatus.Failed or FileTranscriptionStatus.Canceled)
                _actions.Children.Add(Button(Loc.T("Retry · R"), async () => { if (_queue.Retry(selected)) await RunQueue(selected); }));

        }
        if (!_queue.Running && _queue.Jobs.Count(j => j.Status == FileTranscriptionStatus.Ready) > 1)
            _actions.Children.Add(Button(Loc.T("Export all… · X"), async () => await ExportAllAsync()));
        if (_queue.Running)
        {
            _primaryAction = () => { Stop(); _notice.Text = Loc.T("Canceling… Completed results are kept."); Render(); };
            _actions.Children.Add(Button(Loc.T("Cancel run · Enter"), _primaryAction, destructive: true));
        }
        else
        {
            if (!_queue.Jobs.Any(job => job.Status == FileTranscriptionStatus.Queued) && _selectedJob?.Status == FileTranscriptionStatus.Ready)
            {
                _primaryAction = OpenSelectedResult;
                _actions.Children.Add(Button(Loc.T("View result · Enter"), _primaryAction, primary: true));
            }
            else
            {
                _primaryAction = async () => await RunQueue();
                var start = Button(Loc.T("Start transcription · Enter"), _primaryAction, primary: true);
                start.IsEnabled = _session?.CanTranscribeFile == true && !_picking && _queue.Jobs.Any(job => job.Status == FileTranscriptionStatus.Queued); _actions.Children.Add(start);
            }
        }
    }
    private async Task RunQueue(FileTranscriptionJob? onlyJob = null)
    {
        if (_session is null || !_session.CanTranscribeFile || _queue.Running) return;
        _notice.Text = Loc.T("Transcribing with the model selected under All models…");
        var jobs = onlyJob is null ? _queue.Jobs.Where(job => job.Status == FileTranscriptionStatus.Queued).ToArray() : [onlyJob];
        if (jobs.Length == 0) return;
        // Files that were started together are one operation for the bar.
        var work = _session.Ongoing.Begin(new(OngoingWorkKind.Files, "files", OngoingFiles.Running(jobs), ["File transcription"])
            { Stop = Stop, Retry = () => RunAgain(jobs), Open = () => ShowResult(jobs) });
        void Report() => work.Report(null, OngoingFiles.Running(jobs));
        _queue.Changed += Report;
        try { await _queue.RunAsync(_session.TranscribeFileAsync, AcceptResult, onlyJob); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _notice.Text = Loc.T("File processing failed: {0}", ex.Message); work.Fail(Loc.T("Transcription failed"), ex.Message); return; }
        finally { _queue.Changed -= Report; }
        OngoingFiles.Finish(work, jobs);
        _notice.Text = Loc.T("{0} completed · {1} failed · {2} canceled", _queue.Jobs.Count(j => j.Status == FileTranscriptionStatus.Ready), _queue.Jobs.Count(j => j.Status == FileTranscriptionStatus.Failed), _queue.Jobs.Count(j => j.Status == FileTranscriptionStatus.Canceled));
        if (onlyJob?.Status == FileTranscriptionStatus.Ready) { _selectedJob = onlyJob; _result = onlyJob; }
        if (!_watchTab && (_result is null || onlyJob?.Status == FileTranscriptionStatus.Ready)) Render();
        if (onlyJob?.Status == FileTranscriptionStatus.Ready && !_watchTab) FocusPrimaryAction();
    }
    // Says whether the files that failed are transcribed again.
    private bool RunAgain(IReadOnlyList<FileTranscriptionJob> jobs)
    {
        if (_session?.CanTranscribeFile != true || _queue.Running || _picking) return false;
        var again = jobs.Where(_queue.Retry).ToArray();
        if (again.Length == 0) return false;
        _ = RunQueue(jobs.Count == 1 ? again[0] : null);
        return true;
    }
    // One file leads to its text, several to the list.
    private void ShowResult(IReadOnlyList<FileTranscriptionJob> jobs)
    {
        // The page can still show the watched folder or the text of another file.
        _watchTab = false; _tabs.SetSelected("queue"); _result = null;
        _selectedJob = jobs.FirstOrDefault(job => job.Status == FileTranscriptionStatus.Failed) ?? jobs[0];
        if (jobs is [{ Status: FileTranscriptionStatus.Ready } job] && _queue.Jobs.Contains(job)) OpenSelectedResult();
        else Render();
    }
    // Commits the result like before, then tells module hooks about it once the queue has finished its bookkeeping.
    private string? AcceptResult(FileTranscriptionOutput result)
    {
        var warning = _session!.AcceptFileResult(result, out var recordId);
        // The queue sets the job's result before it accepts it.
        if (_queue.Jobs.FirstOrDefault(job => ReferenceEquals(job.Result, result)) is not { } job) return warning;
        // A retried job replaces the record of its earlier result.
        if (recordId is not null && result.PendingHistory is { } saved) _savedRecords[job.Id] = ModuleHistoryReading.ToRecordInfo(saved);
        else _savedRecords.TryRemove(job.Id, out _);
        var hooks = HostModules.ActiveCatalog.FileTranscriptionHooks;
        if (hooks.Count > 0)
        {
            var transcription = ModuleFileTranscriptions.Map(result, job.Path, recordId);
            DispatcherQueue.Enqueue(() => ModuleFileTranscriptions.Notify(hooks, transcription, AppDiagnostics.WriteFailure));
        }
        return warning;
    }

    private List<UIElement> ModuleOptions()
    {
        if (_moduleOptions is not null) return _moduleOptions;
        // An option whose content cannot be created is left out; ModuleCalls has reported it.
        _moduleOptions = HostModules.ActiveCatalog.FileTranscriptionOptions
            .Select(option => ModuleCalls.Get("file-transcription-option", option.Id, option.CreateContent, AppDiagnostics.WriteFailure))
            .OfType<UIElement>()
            .ToList();
        return _moduleOptions;
    }

    private async Task DiscardRecoveryAsync()
    {
        if (_queue.Running || _picking || _queue.IsShutdown) return;
        _picking = true;
        try
        {
            var dialog = _recoveryDialog = Dialogs.Confirmation(Loc.T("Discard saved queue data?"),
                Loc.T("Remove the saved recovery queue and turn recovery off? Original media files and this session’s results are kept."),
                Loc.T("Discard saved data"), destructive: true);
            if (await Dialogs.ShowAsync(this, dialog) == ContentDialogResult.Primary && !_queue.IsShutdown)
                _notice.Text = _queue.DiscardRecoveryData() ? Loc.T("Saved queue recovery data was removed.") : _queue.RecoveryError ?? Loc.T("Recovery data could not be removed.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (!_queue.IsShutdown) _notice.Text = Loc.T("Saved recovery data could not be discarded. Try again."); }
        finally
        {
            _recoveryDialog = null; _picking = false;
            if (!_queue.IsShutdown)
                try { Render(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { _notice.Text = Loc.T("The queue view could not be refreshed. Reopen Files to try again."); }
        }
    }
    private void AddRow(FileTranscriptionJob job)
    {
        var labels = new StackPanel { Spacing = 6 };
        var name = Text(job.Name, 13); name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = TextWrapping.NoWrap; ToolTipService.SetToolTip(name, job.Name); labels.Children.Add(name);
        labels.Children.Add(Text(job.Stage, 11, true));
        if (job.Status == FileTranscriptionStatus.Processing) labels.Children.Add(new ProgressBar { Height = 2, IsIndeterminate = true });
        var row = new HandCursorButton { Content = labels, Padding = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.Resources[_selectedJob == job ? "PrimaryButtonStyle" : "SecondaryButtonStyle"] };
        AutomationProperties.SetName(row, job.Name + ", " + job.Stage);
        AutomationProperties.SetItemStatus(row, _selectedJob == job ? Loc.T("Selected") : Loc.T("Not selected"));
        row.ContextFlyout = EntryActionMenu.Create([
            new(Loc.T("View result"), () => { _selectedJob = job; OpenSelectedResult(); }, job.Status == FileTranscriptionStatus.Ready),
            new(Loc.T("Transcribe"), () => { _selectedJob = job; _ = RunQueue(job); }, !_queue.Running && job.Status == FileTranscriptionStatus.Queued && _session?.CanTranscribeFile == true),
            new(Loc.T("Retry"), () => { _selectedJob = job; if (_queue.Retry(job)) _ = RunQueue(job); }, !_queue.Running && job.Status is FileTranscriptionStatus.Failed or FileTranscriptionStatus.Canceled),
            new(Loc.T("Remove · Del"), () => { _selectedJob = job; RemoveSelected(); }, !_queue.Running && !_picking)
        ]);
        row.Click += (_, _) => { _selectedJob = job; Render(); };
        row.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != global::Windows.System.VirtualKey.Enter) return;
            e.Handled = true; _selectedJob = job;
            if (job.Status == FileTranscriptionStatus.Ready) OpenSelectedResult();
            else if (job.Status == FileTranscriptionStatus.Queued) await RunQueue(job);
        };
        _body.Children.Add(row);
    }
    private void OpenSelectedResult()
    {
        if (_selectedJob?.Status != FileTranscriptionStatus.Ready) return;
        _result = _selectedJob; _scroll.ChangeView(null, 0, null, true); Render(); FocusPrimaryAction();
    }
    private void RemoveSelected()
    {
        if (_selectedJob is null || _picking || _queue.Running) return;
        _queue.Remove(_selectedJob); _notice.Text = Loc.T("Removed from the queue. The original file is unchanged."); Render();
    }
    private void RenderResult(FileTranscriptionJob job)
    {
        _body.Children.Add(Text(job.Name, 16));
        if (_queue.RecoveryError is { } recoveryError) _body.Children.Add(Text(recoveryError, 12, true));
        var duration = TimeSpan.FromSeconds(job.Result!.Duration).ToString(@"hh\:mm\:ss");
        _body.Children.Add(Text($"{job.Result.DisplayName ?? job.Result.Model} · {duration}", 12, true));
        if (job.Result.Warning is { } warning) _body.Children.Add(Text(warning, 12, true));
        _body.Children.Add(new Border { Child = new TextBlock { Text = job.Result!.Text, FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Foreground = Brush("TextBrush") }, Padding = new Thickness(18), Background = Brush("SurfaceBrush"), CornerRadius = new CornerRadius(10) });
        _formatPicker = new ChoicePicker(); _formatPicker.Configure(Loc.T("Export format"), "file", Loc.T("File export format"));
        var formats = new List<Choice> { new("txt", Loc.T("Plain text · TXT"), Loc.T("Transcribed text")) };
        if (FileTranscriptionQueue.HasSubtitles(job.Result!))
        {
            formats.Add(new("srt", Loc.T("Subtitles · SRT"), Loc.T("Provider timestamps")));
            formats.Add(new("vtt", Loc.T("Subtitles · WebVTT"), Loc.T("Provider timestamps")));
            _body.Children.Add(Text(Loc.T("TXT includes dictionary corrections and snippet expansion. SRT and WebVTT preserve the provider’s original segment text and timing."), 12, true));
        }
        else { _format = "txt"; _body.Children.Add(Text(Loc.T("Subtitle export is unavailable because this provider did not return usable timing."), 12, true)); }
        _formatPicker.SetOptions(formats, _format);
        _formatPicker.SelectionChanged += selected => _format = selected; _body.Children.Add(_formatPicker);
        // Module actions act on the History record saved for this result.
        if (_savedRecords.TryGetValue(job.Id, out var savedRecord) && ModuleActionMenu.For([savedRecord]) is { } moduleActions)
            _actions.Children.Add(moduleActions);
        _actions.Children.Add(Button(Loc.T("Export… · X"), async () => await Export(job)));
        _primaryAction = () => CopyResult(job.Result.Text);
        _actions.Children.Add(Button(Loc.T("Copy text · Enter"), _primaryAction, primary: true));
    }
    internal async void AddRecording(string path)
    {
        _watchTab = false; _tabs.SetSelected("queue"); _result = null;
        var existing = _queue.Jobs.FirstOrDefault(j => string.Equals(j.Path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        if (existing is null) { AddPaths([path]); existing = _queue.Jobs.LastOrDefault(j => string.Equals(j.Path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)); }
        if (existing is null) return;
        if (existing.Status == FileTranscriptionStatus.Ready) { _result = existing; Render(); return; }
        if (existing.Status is FileTranscriptionStatus.Failed or FileTranscriptionStatus.Canceled) _queue.Retry(existing);
        if (_session?.CanTranscribeFile == true) await RunQueue(existing);
    }
    internal bool CanAcceptActivation => !(_watchTab && (_watchEditing || _watchResult is not null)) && !_queue.IsShutdown && !_queue.Running && !_picking && _result is null
        && _recoveryDialog is null && _recoveryOperation.IsCompleted && _exportOperation.IsCompleted;
    internal string AddActivatedFiles(IReadOnlyList<string> paths)
    {
        if (!CanAcceptActivation) return _notice.Text = Loc.T("Files were not added. Finish the current file operation or close the result, then retry.");
        _watchTab = false; _tabs.SetSelected("queue");
        AddPaths(paths);
        return _notice.Text;
    }
    private void AddPaths(IEnumerable<string> paths)
    {
        var added = 0; var errors = new List<string>();
        foreach (var path in paths) { var error = _queue.Add(path); if (error is null) added++; else errors.Add(error); }
        _notice.Text = (added == 1 ? Loc.T("1 file added.") : Loc.T("{0} files added.", added)) + " " + string.Join(' ', errors.Distinct()); Render();
    }
    private async Task ChooseFiles()
    {
        if (_queue.IsShutdown || _picking || _queue.Running || XamlRoot is null) return;
        _picking = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { Title = Loc.T("Choose audio or video files") };
            foreach (var extension in FileTranscriptionQueue.Extensions) picker.FileTypeFilter.Add(extension);
            var files = await picker.PickMultipleFilesAsync();
            if (_queue.IsShutdown) return;
            if (files.Count > 0) AddPaths(files.Select(file => file.Path)); else _notice.Text = Loc.T("Selection canceled. Your queue is unchanged.");
        }
        catch (Exception) { _notice.Text = Loc.T("The file dialog could not be opened. Try dropping a file."); }
        finally { _picking = false; if (!_queue.IsShutdown) Render(); }
    }
    private async Task Export(FileTranscriptionJob job)
    {
        if (_queue.IsShutdown || _picking || XamlRoot is null) return;
        _picking = true; var format = _format;
        try
        {
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedFileName = Path.GetFileNameWithoutExtension(job.Name), Title = Loc.T("Export transcript") };
            picker.FileTypeChoices.Add(format.ToUpperInvariant(), new List<string> { "." + format });
            var file = await picker.PickSaveFileAsync();
            if (_queue.IsShutdown) return;
            if (file is null) { _notice.Text = Loc.T("Export canceled. Nothing was written."); return; }
            var destination = Path.GetFullPath(file.Path);
            if (_queue.Jobs.Any(item => string.Equals(Path.GetFullPath(item.Path), destination, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Choose a filename different from the source media.");
            _exportOperation = WriteExportAsync(destination, FileTranscriptionQueue.Export(job, format));
            await _exportOperation;
            if (!_queue.IsShutdown) _notice.Text = Loc.T("Transcript exported.");
        }
        catch (IOException) { _notice.Text = Loc.T("Could not save. Choose a writable destination different from the source media."); }
        catch (Exception) { _notice.Text = Loc.T("Export could not be completed. Your result is still available."); }
        finally { _picking = false; _exportOperation = Task.CompletedTask; }
    }
    private static async Task WriteExportAsync(string destination, string text)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".transcript-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, text, new System.Text.UTF8Encoding(false)).ConfigureAwait(false);
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static HandCursorButton Button(string text, Action action, bool primary = false, bool destructive = false)
    {
        var button = new HandCursorButton { Content = text, MinHeight = 34, Style = (Style)Application.Current.Resources[destructive ? "DestructiveButtonStyle" : primary ? "PrimaryButtonStyle" : "SecondaryButtonStyle"] };
        button.Click += (_, _) => action(); return button;
    }
    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static TextBlock Text(string text, double size, bool muted = false) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = Brush(muted ? "MutedBrush" : "TextBrush") };
}
