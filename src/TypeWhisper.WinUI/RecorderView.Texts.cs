using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The texts of the recordings: when one is transcribed, what the user is asked before, and what the page and the bar show.
public sealed partial class RecorderView
{
    private LocalDictationSession? _session;
    private RecordingTexts? _texts;
    private OngoingWork.Operation? _textWork;
    private string? _textWorkOf;
    private bool _asking;
    /// <summary>Raised when the user wants to choose another model.</summary>
    internal event Action? ModelsRequested;

    private void ConnectTexts(LocalDictationSession session)
    {
        _session = session;
        _texts = new(new RecordingTextStore(System.IO.Path.Combine(WinUIProfile.DataPath("recordings"), "texts")), session.TranscribeRecordingAsync, AcceptText);
        _texts.Changed += TextChanged;
    }

    /// <summary>Goes on with recordings that were waiting when the app was closed. Called once the model is loaded.</summary>
    internal async Task ResumeTextsAsync()
    {
        if (_texts is null) return;
        try { await _texts.ResumeAsync(async () => (await _library.ReadAsync()).OrderBy(entry => entry.CreatedAt).Select(entry => entry.FilePath).ToArray()); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recording-text.resume-failed", ex); }
    }

    // A recording was just stopped and saved.
    private void TranscribeStopped(string path)
    {
        if (_texts is null || _session is null || _recorderPreferences is not { } preferences) return;
        var service = _session.TranscriptionService;
        switch (preferences.Current.PlanFor(service?.Id))
        {
            case RecordingTextPlan.Transcribe: _texts.Add(path, service?.Id); break;
            case RecordingTextPlan.Ask: _texts.Ask(path); _ = AskAboutServiceAsync(); break;
        }
    }

    // The user asked for the text of this recording.
    private async Task TranscribeAsync(string path)
    {
        if (_texts is null || _session is null || _recorderPreferences is not { } preferences) return;
        // The answer is for this service only. When another one is selected meanwhile, it is asked about before it gets anything.
        var service = _session.TranscriptionService;
        if (service is { } asked && !(preferences.Current.AskedService == asked.Id && preferences.Current.ServiceAllowed)
            && await AskAsync(asked) != true) return;
        if (!_libraryClosing) _texts.Add(path, service?.Id);
    }

    // Asks once per service. Without an answer the recordings keep waiting for one.
    private async Task AskAboutServiceAsync(bool starting = false)
    {
        try
        {
            if (_texts is null || _session is not { } session || _recorderPreferences is not { } preferences || !_presented) return;
            var waiting = LibraryPaths().Any(path => _texts.Of(path)?.Status == RecordingTextStatus.Asking);
            if (session.TranscriptionService is not { } service)
            {
                // The sound stays on this PC now, so there is nothing left to ask.
                if (waiting && session.IsReady) _texts.Answer(LibraryPaths(), null, transcribe: true);
            }
            else if (preferences.Current.AskedService == service.Id) { if (waiting) _texts.Answer(LibraryPaths(), service.Id, preferences.Current.ServiceAllowed); }
            else if (waiting || starting && preferences.Current.PlanFor(service.Id) == RecordingTextPlan.Ask) await AskAsync(service);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recording-text.question-failed", ex); }
    }

    private IEnumerable<string> LibraryPaths()
    {
        var folder = WinUIProfile.DataPath("recordings");
        return System.IO.Directory.Exists(folder) ? System.IO.Directory.EnumerateFiles(folder, "*.wav") : [];
    }

    private async Task<bool?> AskAsync((string Id, string Name) service)
    {
        if (_asking || _libraryClosing || _recorderPreferences is not { } preferences) return null;
        _asking = true;
        try
        {
            var local = Look.Button(Loc.T("Use a model on this PC…"), "QuietButtonStyle", () => { });
            var content = new StackPanel { Spacing = 12, Children =
            {
                new TextBlock { TextWrapping = TextWrapping.Wrap, Text = Loc.T("To write the text, {0} receives the sound of the whole recording, with the voices of everyone in it. Nothing is sent before you answer.", service.Name) },
                new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Look.Brush("MutedBrush"), Text = Loc.T("Your answer applies to future recordings too. You are asked again when you choose another service.") },
                local
            } };
            // Escape is no answer, so there are only the two.
            var dialog = new ContentDialog { Title = Loc.T("Send your recordings to {0}?", service.Name), Content = content, PrimaryButtonText = Loc.T("Send"), SecondaryButtonText = Loc.T("Do not send") };
            var models = false;
            local.Click += (_, _) => { models = true; dialog.Hide(); };
            var answer = await Dialogs.ShowAsync(this, dialog);
            if (models) ModelsRequested?.Invoke();
            if (answer == ContentDialogResult.None) return null;
            var allowed = answer == ContentDialogResult.Primary;
            preferences.Save(preferences.Current with { AskedService = service.Id, ServiceAllowed = allowed });
            // The answer is the same for all recordings that were waiting for one.
            _texts?.Answer(LibraryPaths(), service.Id, allowed);
            return allowed;
        }
        finally { _asking = false; }
    }

    private string? AcceptText(string path, FileTranscriptionOutput result)
    {
        var warning = _session!.AcceptFileResult(result, out var recordId);
        var hooks = HostModules.ActiveCatalog.FileTranscriptionHooks;
        if (hooks.Count > 0)
        {
            var transcription = ModuleFileTranscriptions.Map(result, path, recordId);
            DispatcherQueue.Enqueue(() => ModuleFileTranscriptions.Notify(hooks, transcription, AppDiagnostics.WriteFailure));
        }
        return warning;
    }

    private void TextChanged(string path)
    {
        if (_libraryClosing || _texts is null) return;
        if (path.Length == 0) { foreach (var (recording, line) in _textLines) ShowText(recording, line); }
        else if (_textLines.TryGetValue(path, out var line)) ShowText(path, line);
        RefreshLibraryActions();
        ReportText(path);
    }

    private void ShowText(string path, TextBlock line)
    {
        var text = _texts?.Of(path);
        line.Text = text?.Status switch
        {
            RecordingTextStatus.Waiting => Loc.T("Waiting to be transcribed"),
            RecordingTextStatus.Asking => Loc.T("Not transcribed yet · your answer is missing"),
            RecordingTextStatus.Transcribing => Loc.T("Transcribing, {0}%", (int)(_texts!.Progress * 100)),
            RecordingTextStatus.Ready => (text.Warning is { } warning ? warning + "\n" : "") + (text.Text.Length > 400 ? text.Text[..400] : text.Text),
            RecordingTextStatus.Failed => Loc.T("Not transcribed: {0}", text.Error ?? ""),
            _ => ""
        };
        line.Visibility = line.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // The floating bar, for whoever is on another page.
    private void ReportText(string path)
    {
        if (_texts is not { } texts || _session is null) return;
        var name = PageSentences.RecordingTitle(System.IO.Path.GetFileNameWithoutExtension(path));
        if (texts.Current is { } current && current == path)
        {
            if (_textWorkOf != path)
            {
                _textWork = _session.Ongoing.Begin(new(OngoingWorkKind.Files, "recording-text:" + path, Loc.T("Transcribing {0}", name), ["Recorder"])
                {
                    Stop = () => _ = texts.ForgetAsync(path), Open = () => { _selectRecordingPath = path; ShowLibrary(true); },
                    Retry = () => { if (!System.IO.File.Exists(path)) return false; _ = TranscribeAsync(path); return true; }
                });
                _textWorkOf = path;
            }
            _textWork?.Report(texts.Progress, Loc.T("Transcribing {0}", name));
        }
        else if (_textWorkOf == path && _textWork is { } work)
        {
            (_textWork, _textWorkOf) = (null, null);
            if (texts.Of(path) is { Status: RecordingTextStatus.Ready }) work.Succeed(Loc.T("{0} is ready", name));
            else if (texts.Of(path) is { Status: RecordingTextStatus.Failed } failed) work.Fail(Loc.T("Transcription failed"), failed.Error);
            else work.End();
        }
    }

    private void CopyRecordingText(string path)
    {
        if (_texts?.Of(path) is not { Status: RecordingTextStatus.Ready } text) return;
        LibraryStatus.Text = ClipboardText.TrySet(text.Text) ? Loc.T("Transcript copied.") : Loc.T("Clipboard is unavailable. Try again.");
    }
}
