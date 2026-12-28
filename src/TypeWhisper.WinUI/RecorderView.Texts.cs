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
    private string? _textWorkEarlier;
    private string _textWorkName = "";
    private bool _asking;
    /// <summary>Raised when the user wants to choose another model.</summary>
    internal event Action? ModelsRequested;

    private void ConnectTexts(LocalDictationSession session)
    {
        _session = session;
        _texts = new(new RecordingTextStore(System.IO.Path.Combine(WinUIProfile.DataPath("recordings"), "texts")), (path, text, progress, ct) => session.TranscribeRecordingAsync(path, text.AllowedService, progress, ct, with: text.With), Accept);
        _texts.Changed += TextChanged;
        ConnectSpeakers();
        ConnectSpeakerSetup(session);
    }

    /// <summary>Goes on with recordings that were waiting when the app was closed. Called once the model is loaded.</summary>
    internal async Task ResumeTextsAsync()
    {
        if (_texts is null) return;
        try
        {
            await _texts.ResumeAsync(FindAsync());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recording-text.resume-failed", ex); }

        // What this PC has goes on at once. A folder that is slow to answer adds its recordings when it does.
        async IAsyncEnumerable<IReadOnlyList<string>> FindAsync()
        {
            var library = await _folders!.ReadAsync();
            yield return Paths(library);
            if (library.Rest is not null) yield return Paths(await library.Rest);
        }
        static string[] Paths(RecorderLibrary library) => library.Entries.OrderBy(entry => entry.CreatedAt).Select(entry => entry.FilePath).ToArray();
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

    // The user asked for the text of this recording, perhaps with another model for this one time.
    private async Task TranscribeAsync(string path, RecordingModel? with = null)
    {
        if (_texts is null || _session is null || _recorderPreferences is not { } preferences) return;
        // The answer is for this service only. When another one is selected meanwhile, it is asked about before it gets anything.
        var service = with is null ? _session.TranscriptionService : _session.ServiceOf(with);
        if (service is { } asked && !(preferences.Current.AskedService == asked.Id && preferences.Current.ServiceAllowed)
            && !(with is null ? await AskAsync(asked) == true : await AskOnceAsync(path, asked))) return;
        if (!_libraryClosing) _texts.Add(path, service?.Id, with);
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
        finally { if (_presented) ShowTexts(); }
    }

    private IEnumerable<string> LibraryPaths()
    {
        // The one that was just saved is not in the list yet. Other folders are only read in the background.
        var own = _folders!.Default;
        var paths = _entries.Select(entry => entry.FilePath).Append(_recorder?.FilePath).OfType<string>();
        return paths.Concat(System.IO.Directory.Exists(own) ? System.IO.Directory.EnumerateFiles(own, "*.wav") : []).Distinct(StringComparer.OrdinalIgnoreCase);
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

    // Asks for this recording only. What the user said about the service for dictation stays as it is.
    private async Task<bool> AskOnceAsync(string path, (string Id, string Name) service)
    {
        // Files that are tried again with different models ask one after the other.
        while (_asking && !_libraryClosing) await Task.Delay(100);
        if (_libraryClosing) return false;
        _asking = true;
        try
        {
            var dialog = _confirmation = Dialogs.Confirmation(Loc.T("Send this recording to {0}?", service.Name),
                Loc.T("{0} receives the sound of “{1}”, with the voices of everyone in it. This applies only this time.", service.Name, NameOf(path)), Loc.T("Send"));
            return await Dialogs.ShowAsync(this, dialog) == ContentDialogResult.Primary;
        }
        finally { _asking = false; _confirmation = null; }
    }

    private void TextChanged(string path)
    {
        if (_libraryClosing || _texts is null) return;
        // Progress comes many times a second and only moves the bar of its row.
        if (path.Length > 0 && _texts.Of(path)?.Status == RecordingTextStatus.Transcribing && _texts.Progress > 0 && Find(path) is { State: RecordingState.Transcribing }) ShowProgress(path);
        else QueueList();
        ReportText(path);
    }

    // A recording that was just saved is not in the list yet, so its name comes from the file.
    private string NameOf(string path) => ItemOf(_entries.FirstOrDefault(entry => Same(entry.FilePath, path)) ?? _folders!.Read(path)).Title;

    // The floating bar, for whoever is on another page.
    private void ReportText(string path)
    {
        if (_texts is not { } texts || _session is null) return;
        if (texts.Current is { } current && current == path)
        {
            if (_textWorkOf != path)
            {
                var name = _textWorkName = NameOf(path);
                var with = texts.Of(path)?.With;
                _textWork = _session.Ongoing.Begin(new(OngoingWorkKind.Files, "recording-text:" + path, Loc.T("Transcribing {0}", name), ["Recorder"])
                {
                    Stop = () => _ = texts.StopAsync(path), Open = () => Reveal(path),
                    Retry = () => { if (!System.IO.File.Exists(path)) return false; _ = TranscribeAsync(path, with); return true; }
                });
                (_textWorkOf, _textWorkEarlier) = (path, texts.Of(path)?.Earlier?.Text);
            }
            _textWork?.Report(texts.Progress, Loc.T("Transcribing {0}", _textWorkName));
        }
        else if (_textWorkOf == path && _textWork is { } work)
        {
            (_textWork, _textWorkOf) = (null, null);
            if (texts.Of(path) is { RepeatError: { } reason }) work.Fail(Loc.T("Transcription failed"), reason);
            // A stopped attempt leaves the text from before, which is no news.
            else if (texts.Of(path) is { Status: RecordingTextStatus.Ready } ready && !ReferenceEquals(ready.Text, _textWorkEarlier)) work.Succeed(Loc.T("{0} is ready", _textWorkName));
            else if (texts.Of(path) is { Status: RecordingTextStatus.Failed } failed) work.Fail(Loc.T("Transcription failed"), failed.Error);
            else work.End();
        }
    }
}
