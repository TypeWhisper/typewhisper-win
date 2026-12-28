using System.Collections.Concurrent;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using TypeWhisper.Core.Models;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;
using global::Windows.ApplicationModel.DataTransfer;
using global::Windows.Storage;

namespace TypeWhisper.WinUI;

// Files of the user in the same list: they are added, transcribed one after the other, and their texts are saved.
public sealed partial class RecorderView
{
    private readonly FileTranscriptionQueue _queue = new(new FileTranscriptionQueueStore(WinUIProfile.DataPath("file-queue.json")));
    // The entry of the history that belongs to a text of this session, by the path of its sound. Module actions work on it.
    // Results are accepted on the thread of the queue and shown on the UI thread.
    private readonly ConcurrentDictionary<string, ModuleRecordInfo> _savedRecords = new(StringComparer.OrdinalIgnoreCase);
    private Task _export = Task.CompletedTask;
    private bool _picking;
    private OngoingWork.Operation? _fileWork;
    // The files of the run, which can grow while it goes on.
    private readonly List<FileTranscriptionJob> _fileRun = [];
    private Grid _drop = null!;
    private TextBlock _dropText = null!;
    private FileTranscriptionJob? _reported;
    private int _reportedFiles;

    private void ConnectFiles() => _queue.Changed += () =>
    {
        // Progress comes many times a second and only moves the bar of its row.
        var running = _queue.Jobs.FirstOrDefault(job => job.Status == FileTranscriptionStatus.Processing);
        var files = new HashCode();
        foreach (var job in _queue.Jobs) { files.Add(job.Id); files.Add(job.Status); files.Add(job.Requested); }
        var known = files.ToHashCode();
        var moved = running is not null && ReferenceEquals(running, _reported) && running.Progress is not null && known == _reportedFiles;
        (_reported, _reportedFiles) = (running, known);
        if (DispatcherQueue.HasThreadAccess) Update(); else DispatcherQueue.Enqueue(Update);

        void Update()
        {
            if (_libraryClosing) return;
            _fileWork?.Report(_fileRun.Count == 1 ? running?.Progress : null, OngoingFiles.Running(_fileRun));
            if (moved && Find(running!.Path) is { State: RecordingState.Transcribing }) ShowProgress(running.Path); else QueueList();
        }
    };

    // Adding ------------------------------------------------------------------------------

    private void BuildDrop(Grid page)
    {
        var title = Look.Text(Loc.T("Drop to transcribe"), 20); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.HorizontalAlignment = HorizontalAlignment.Center;
        _dropText = Look.Text("", 13); _dropText.HorizontalAlignment = HorizontalAlignment.Center;
        var limit = Look.Text(Loc.T("Audio and video, up to {0} files at once", FileTranscriptionQueue.MaximumJobs), 13, "MutedBrush"); limit.HorizontalAlignment = HorizontalAlignment.Center;
        _drop = new Grid
        {
            Visibility = Visibility.Collapsed, IsHitTestVisible = false, Margin = new Thickness(-12, -4, -12, 0), Children =
            {
                new Border { Background = Look.Brush("SelectionSurfaceBrush"), CornerRadius = Look.CardRadius, Opacity = Look.HighContrast ? 1 : 0.94 },
                new Microsoft.UI.Xaml.Shapes.Rectangle { Stroke = Look.Brush("AccentBrush"), StrokeThickness = 1.5, StrokeDashArray = [4, 3], RadiusX = Look.CardRadius.TopLeft, RadiusY = Look.CardRadius.TopLeft },
                new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Children =
                    { new TypeWhisperGlyph { Kind = "download", Width = 30, Height = 30, Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Center, Foreground = Look.Brush("AccentBrush") }, title, _dropText, limit } }
            }
        };
        Grid.SetRowSpan(_drop, 3);
        page.Children.Add(_drop);
        page.DragEnter += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            ShowDrop(null);
            var deferral = e.GetDeferral();
            try { ShowDrop((await e.DataView.GetStorageItemsAsync()).OfType<StorageFile>().Count()); }
            // Some programs only hand over their files once they are dropped. The number is no more than a help.
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            finally { deferral.Complete(); }
        };
        page.DragOver += (_, e) =>
        {
            var accepts = !_libraryClosing && e.DataView.Contains(StandardDataFormats.StorageItems);
            e.AcceptedOperation = accepts ? DataPackageOperation.Copy : DataPackageOperation.None;
            if (accepts && e.DragUIOverride is { } shown) shown.Caption = Loc.T("Transcribe");
        };
        page.DragLeave += (_, _) => _drop.Visibility = Visibility.Collapsed;
        page.Drop += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            _drop.Visibility = Visibility.Collapsed;
            try
            {
                if (_libraryClosing || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
                var items = await e.DataView.GetStorageItemsAsync();
                AddFiles(items.OfType<StorageFile>().Select(file => file.Path), items.Any(item => item is not StorageFile) ? Loc.T("Folders are not supported.") : null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("Could not accept this drop. Try “Add files…” instead.")); }
            finally { deferral.Complete(); }
        };
    }

    private void ShowDrop(int? count)
    {
        var files = count is not { } known ? null : known == 1 ? Loc.T("1 file") : Loc.T("{0} files", known);
        var how = _session is not { } session ? null : session.TranscriptionService is { } service ? Loc.T("The sound is sent to {0}", service.Name)
            : session.IsReady ? Loc.T("With {0}, on this PC", session.ActiveModelName) : Loc.T("No model is ready");
        _dropText.Text = string.Join(" · ", new[] { files, how }.OfType<string>());
        _drop.Visibility = Visibility.Visible;
    }

    private async Task ChooseFilesAsync()
    {
        if (_libraryClosing || _picking || XamlRoot is null) return;
        _picking = true;
        try
        {
            var picker = new FileOpenPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { Title = Loc.T("Choose audio or video files") };
            foreach (var extension in FileTranscriptionQueue.Extensions) picker.FileTypeFilter.Add(extension);
            var files = await picker.PickMultipleFilesAsync();
            if (files.Count > 0) AddFiles(files.Select(file => file.Path));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("The file dialog could not be opened. Try dropping a file.")); }
        finally { _picking = false; }
    }

    /// <summary>Adds files another program opened with the app, and says what became of them.</summary>
    internal void AddActivatedFiles(IReadOnlyList<string> paths) => AddFiles(paths);

    // Whoever adds a file wants its text, so it begins at once.
    private void AddFiles(IEnumerable<string> paths, string? also = null)
    {
        if (_libraryClosing) return;
        var added = new List<FileTranscriptionJob>();
        var errors = new List<string>();
        RecordingItem? recording = null;
        foreach (var path in paths)
        {
            // A recording is in the list already and has its own text.
            if (_entries.FirstOrDefault(entry => Same(entry.FilePath, path)) is { } own && !_queue.Jobs.Any(job => Same(job.Path, path)))
            {
                recording = ItemOf(own);
                if (recording.State is RecordingState.NoText or RecordingState.Failed) Transcribe(recording);
                continue;
            }
            if (_queue.Add(path) is { } error) { errors.Add(error); continue; }
            added.Add(_queue.Jobs[^1]);
        }
        if (also is not null) errors.Add(also);
        if (errors.Count > 0) Notify(string.Join(" ", errors.Distinct()));
        if (added.Count == 0) { if (recording is not null) Reveal(recording.Path); return; }
        _query = ""; _onlyWatched = false; SearchChanged?.Invoke();
        QueueList();
        _ = TranscribeFilesAsync(added);
    }

    // Transcribing ------------------------------------------------------------------------

    private async Task TranscribeFilesAsync(IReadOnlyList<FileTranscriptionJob> jobs, RecordingModel? with = null)
    {
        if (_session is not { } session || _recorderPreferences is not { } preferences) return;
        try
        {
            if (with is not null) { if (session.ServiceOf(with) is { } once && !Allowed(once.Id) && !await AskOnceAsync(jobs[0].Path, once)) return; }
            else if (session.TranscriptionService is { } service && !Allowed(service.Id))
            {
                // The question is one for recordings and files, and somebody may already be answering it.
                while (_asking) await Task.Delay(200);
                if (session.TranscriptionService is { } asked && !Allowed(asked.Id) && !(preferences.Current.TextModel is null ? await AskAsync(asked) == true : await AllowDictationServiceAsync(session))) { QueueList(); return; }
            }
            if (_libraryClosing) return;
            foreach (var job in jobs) { if (!_queue.Repeat(job)) _queue.Retry(job); job.With = with; }
            var started = jobs.Where(job => job.Status == FileTranscriptionStatus.Queued && !job.Requested).ToArray();
            if (started.Length == 0) return;
            _fileRun.AddRange(started);
            var first = _fileWork is null;
            var runs = new List<Task>();
            // Files that come during a run belong to it, and the bar shows them as one operation.
            if (first) _fileWork = session.Ongoing.Begin(new(OngoingWorkKind.Files, "files", OngoingFiles.Running(_fileRun), ["Recorder"])
            {
                Stop = () => _queue.Cancel(), Open = () => { if ((_fileWork is null ? _fileRunShown : _fileRun) is [var only]) Reveal(only.Path); }, Retry = RetryFiles
            });
            foreach (var job in started) runs.Add(_queue.RunAsync(TranscribeFileAsync, AcceptFile, job));
            if (!first) return;
            try { await Task.WhenAll(runs); while (_queue.Running) await _queue.RunCompletion; }
            finally
            {
                var work = _fileWork; _fileWork = null;
                _fileRunShown = [.. _fileRun]; _fileRun.Clear();
                OngoingFiles.Finish(work!, _fileRunShown);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("recorder.files.failed", ex);
            Notify(Loc.T("File processing failed: {0}", ex.Message));
        }

        bool Allowed(string id) => preferences.Current.AllowsDictationService(id);
    }

    private IReadOnlyList<FileTranscriptionJob> _fileRunShown = [];

    // Says whether the files that failed are transcribed again.
    private bool RetryFiles()
    {
        var again = _fileRunShown.Where(job => (job.Status == FileTranscriptionStatus.Failed || job.RepeatError is not null) && _queue.Jobs.Contains(job)).ToArray();
        if (again.Length == 0 || _libraryClosing) return false;
        // The files of a run can have been started with different models.
        foreach (var jobs in again.GroupBy(job => job.With)) _ = TranscribeFilesAsync([.. jobs], jobs.Key);
        return true;
    }

    private async Task<FileTranscriptionOutput> TranscribeFileAsync(string path, Action<string> stage, CancellationToken ct)
    {
        var session = _session!;
        // Minutes can lie between adding a file and its turn, and the user may have chosen another service since.
        var preferences = _recorderPreferences!.Current;
        // The user was asked about this service when choosing the model.
        var with = _queue.Jobs.FirstOrDefault(job => job.Path == path && job.Status == FileTranscriptionStatus.Processing)?.With;
        if (with is null && session.TranscriptionService is { } service && !preferences.AllowsDictationService(service.Id)) throw NotAllowed(service.Name);
        try { return await session.TranscribeMediaFileAsync(path, stage, new Progress<double>(share => _queue.Report(path, share)), ct, with); }
        catch (RecordingServiceNotAllowedException) { throw NotAllowed(session.TranscriptionService?.Name ?? ""); }

        static InvalidOperationException NotAllowed(string name) => new(Loc.T("Not sent to {0}. Choose “Try again” to be asked.", name));
    }

    private string? AcceptFile(FileTranscriptionOutput result)
    {
        // The queue sets the result of a file before it accepts it.
        var path = _queue.Jobs.FirstOrDefault(job => ReferenceEquals(job.Result, result))?.Path;
        return Accept(path, result);
    }

    // Commits the result, then tells module hooks about it once the bookkeeping is done.
    private string? Accept(string? path, FileTranscriptionOutput result)
    {
        var warning = _session!.AcceptFileResult(result, out var recordId);
        if (path is null) return warning;
        // Another attempt replaces the record of the earlier text.
        var earlier = _texts?.Of(path)?.Earlier?.RecordId ?? _queue.Jobs.FirstOrDefault(job => job.Path == path)?.Earlier?.RecordId;
        if (recordId is not null && result.PendingHistory is { } saved) _savedRecords[path] = ModuleHistoryReading.ToRecordInfo(saved);
        else _savedRecords.TryRemove(path, out _);
        var hooks = HostModules.ActiveCatalog.FileTranscriptionHooks;
        if (hooks.Count > 0)
        {
            var transcription = ModuleFileTranscriptions.Map(result, path, recordId, earlier);
            DispatcherQueue.Enqueue(() => ModuleFileTranscriptions.Notify(hooks, transcription, AppDiagnostics.WriteFailure));
        }
        return warning;
    }

    // Saving texts ------------------------------------------------------------------------

    private async Task ExportAsync(string path)
    {
        if (_libraryClosing || _picking || XamlRoot is null || Find(path) is not { State: RecordingState.Ready } item) return;
        _picking = true;
        try
        {
            var text = item.Export;
            var picker = new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = TranscriptFileExport.FileName(text.Name), Title = Loc.T("Export transcript") };
            picker.FileTypeChoices.Add(Loc.T("Plain text · TXT"), new List<string> { ".txt" });
            if (item.HasSubtitles)
            {
                picker.FileTypeChoices.Add(Loc.T("Subtitles · SRT"), new List<string> { ".srt" });
                picker.FileTypeChoices.Add(Loc.T("Subtitles · WebVTT"), new List<string> { ".vtt" });
            }
            if (await picker.PickSaveFileAsync() is not { } file || _libraryClosing) return;
            var destination = System.IO.Path.GetFullPath(file.Path);
            if (_items.Any(other => Same(System.IO.Path.GetFullPath(other.Path), destination))) throw new IOException("The destination is a source.");
            var format = System.IO.Path.GetExtension(destination).ToLowerInvariant() switch { ".srt" when item.HasSubtitles => "srt", ".vtt" when item.HasSubtitles => "vtt", _ => "txt" };
            await (_export = SaveAsync());
            Notify(Loc.T("Transcript exported."));

            // Closing the app waits for all of it, also for the names of the speakers.
            async Task SaveAsync() => await WriteAsync(destination, TranscriptFileExport.Content(format == "txt" ? await WordsOfAsync(item) : text.Text, text.Segments, text.Duration, format));
        }
        catch (IOException) { Notify(Loc.T("Could not save. Choose a writable destination different from the source media.")); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("Export could not be completed. Your result is still available.")); }
        finally { _picking = false; _export = Task.CompletedTask; }
    }

    private static async Task WriteAsync(string destination, string text)
    {
        var temporary = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(destination)!, ".transcript-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, text, new System.Text.UTF8Encoding(false)).ConfigureAwait(false);
            File.Move(temporary, destination, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task ExportAllAsync(string format)
    {
        if (_libraryClosing || _picking || XamlRoot is null) return;
        var ready = _items.Where(item => item.State == RecordingState.Ready && (format == "txt" || item.HasSubtitles)).ToArray();
        if (ready.Length == 0) { Notify(Loc.T("There is no text to export yet.")); return; }
        _picking = true;
        try
        {
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { Title = Loc.T("Export all texts") };
            if (await picker.PickSingleFolderAsync() is not { } folder || _libraryClosing) return;
            var export = SaveAsync();
            _export = export;
            var failures = await export;
            Notify(Loc.T("{0} transcripts exported.", ready.Length - failures.Count) + " " + (failures.Count > 0 ? string.Join(" ", failures) : Loc.T("Existing files were preserved.")));

            async Task<IReadOnlyList<string>> SaveAsync()
            {
                var texts = new List<TranscriptExport>();
                foreach (var item in ready) texts.Add(format == "txt" ? item.Export with { Text = await WordsOfAsync(item) } : item.Export);
                return await TranscriptFileExport.ExportBatchAsync(texts, folder.Path, format);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("Export could not finish. Your transcripts remain available.")); }
        finally { _picking = false; _export = Task.CompletedTask; }
    }
}
