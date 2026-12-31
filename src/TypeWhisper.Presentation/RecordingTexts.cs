namespace TypeWhisper.Presentation;

/// <summary>The selected service must not receive this recording before the user has said so.</summary>
/// <param name="service">What the service is called.</param>
public sealed class RecordingServiceNotAllowedException(string service) : InvalidOperationException(Loc.T("Not sent to {0}. Choose “Try again” to be asked.", service));

/// <summary>
/// Turns recordings into text one after another, in the background and across restarts. The recordings are only read; whatever
/// goes wrong here leaves them as they are. All members belong to the UI thread.
/// </summary>
/// <param name="store">Where the texts are kept.</param>
/// <param name="transcribe">Transcribes a recording for the service it may be sent to, if any, and with the model asked for. Throws
/// <see cref="RecordingServiceNotAllowedException"/> when another service is selected.</param>
/// <param name="accept">Commits an accepted result, for example to the History, and returns a warning when that did not work.</param>
public sealed class RecordingTexts(RecordingTextStore store,
    Func<string, RecordingText, IProgress<double>, CancellationToken, Task<FileTranscriptionOutput>> transcribe,
    Func<string, FileTranscriptionOutput, string?> accept)
{
    private const int MaximumAttempts = 2;
    private readonly Dictionary<string, RecordingText> _texts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _waiting = [];
    private CancellationTokenSource? _run;
    private Task _pump = Task.CompletedTask;
    private bool _closing;

    /// <summary>Raised with the recording whose text or progress changed.</summary>
    public event Action<string>? Changed;
    /// <summary>The recording that is being transcribed.</summary>
    public string? Current { get; private set; }
    /// <summary>The completed share of <see cref="Current"/>, between 0 and 1.</summary>
    public double Progress { get; private set; }

    /// <summary>The text of a recording, or null when it was never transcribed.</summary>
    public RecordingText? Of(string recording) => _texts.GetValueOrDefault(Key(recording));

    /// <summary>Loads the saved texts and goes on with the recordings that were still waiting.</summary>
    /// <param name="recordings">The recordings that exist, the oldest first. A folder that is slow to answer can add more later.</param>
    public async Task ResumeAsync(IAsyncEnumerable<IReadOnlyList<string>> recordings)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        var saved = await store.ReadAllAsync();
        // What happened since the app started is newer.
        foreach (var (key, text) in saved) _texts.TryAdd(key, text);
        var legacy = saved.Keys.Where(key => Path.GetFileName(key) == key && !RecorderWavStore.IsRecordingName(key + ".wav"))
            .ToDictionary(key => key, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var pending = saved.Values.Any(text => text.Status is RecordingTextStatus.Waiting or RecordingTextStatus.Transcribing);
        if (!pending) Notify("");
        if (!pending && legacy.Count == 0) return;

        await foreach (var found in recordings)
            foreach (var recording in found)
            {
                if (legacy.TryGetValue(Path.GetFileNameWithoutExtension(recording), out var matches))
                    matches.Add(Path.GetFullPath(recording));
                if (pending && saved.ContainsKey(Key(recording))) Resume(recording);
            }

        // A later batch can contain a namesake, or repeat paths from the first batch.
        foreach (var (name, matches) in legacy)
        {
            if (matches.Count != 1) continue;
            var recording = matches.Single();
            if (Of(recording) is not null || !store.TryMoveLegacy(name, recording)) continue;
            _texts[Key(recording)] = saved[name];
            Notify(recording);
            Resume(recording);
        }

        void Resume(string recording)
        {
            if (Of(recording) is not { Status: RecordingTextStatus.Waiting or RecordingTextStatus.Transcribing } text
                || IsQueued(recording)) return;
            if (text.Attempts >= MaximumAttempts)
                Fail(recording, text with { Attempts = 0 }, Loc.T("The app ended twice while transcribing. The recording is saved."));
            else Queue(recording, text with { Status = RecordingTextStatus.Waiting });
        }
    }

    /// <summary>Transcribes a recording when its turn comes.</summary>
    /// <param name="recording">The recording.</param>
    /// <param name="allowedService">The service that may receive it, or null when it must stay on this PC.</param>
    /// <param name="with">The model for this one time, or null for the one recordings use when its turn comes.</param>
    public void Add(string recording, string? allowedService, RecordingModel? with = null)
    {
        if (_closing || IsQueued(recording)) return;
        Queue(recording, new() { Status = RecordingTextStatus.Waiting, AllowedService = allowedService, With = with, Earlier = Finished(recording) });
    }

    /// <summary>Remembers that the user has to say whether the recording may be sent.</summary>
    public void Ask(string recording)
    {
        if (!_closing && !IsQueued(recording)) Save(recording, new() { Status = RecordingTextStatus.Asking, Earlier = Finished(recording) });
    }

    /// <summary>Answers all open questions: the recordings are transcribed, or stay without a text.</summary>
    public void Answer(IEnumerable<string> recordings, string? allowedService, bool transcribe)
    {
        ArgumentNullException.ThrowIfNull(recordings);
        foreach (var recording in recordings.Where(recording => Of(recording)?.Status == RecordingTextStatus.Asking).ToArray())
            if (transcribe) Add(recording, allowedService); else Restore(recording);
    }

    /// <summary>Stops the transcription of a recording and forgets its text. The recording stays.</summary>
    /// <returns>Completes when nothing reads the recording any more.</returns>
    public async Task ForgetAsync(string recording)
    {
        await StopAsync(recording);
        Remove(recording);
    }

    /// <summary>Stops the transcription of a recording. A finished text stays, also one from before.</summary>
    /// <returns>Completes when nothing reads the recording any more.</returns>
    public async Task StopAsync(string recording)
    {
        if (_waiting.RemoveAll(waiting => Same(waiting, recording)) > 0) Restore(recording);
        if (Current is { } current && Same(current, recording))
        {
            var run = _run;
            run?.Cancel();
            while (ReferenceEquals(_run, run) && Current is { } still && Same(still, recording)) await Task.Delay(20);
        }
    }

    /// <summary>Stops. A recording that was being transcribed goes on with the next start.</summary>
    public Task ShutdownAsync()
    {
        _closing = true;
        _run?.Cancel();
        return _pump;
    }

    private void Queue(string recording, RecordingText text)
    {
        _waiting.Add(recording);
        Save(recording, text);
        if (_pump.IsCompleted) _pump = PumpAsync();
    }

    private async Task PumpAsync()
    {
        // Whoever added the recording continues first.
        await Task.Yield();
        while (!_closing && _waiting.Count > 0)
        {
            var recording = _waiting[0];
            _waiting.RemoveAt(0);
            if (Of(recording) is not { } text) continue;
            using var run = _run = new CancellationTokenSource();
            (Current, Progress) = (recording, 0);
            Save(recording, text with { Status = RecordingTextStatus.Transcribing, Attempts = text.Attempts + 1 });
            RecordingText? after = null;
            string? error = null;
            try
            {
                var result = await transcribe(recording, text, new Report(share =>
                {
                    if (!ReferenceEquals(_run, run) || share - Progress is > 0 and < 0.005) return;
                    Progress = share; Notify(recording);
                }), run.Token);
                run.Token.ThrowIfCancellationRequested();
                string? warning;
                try { warning = accept(recording, result); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { warning = Loc.T("Result usage could not be saved. Your transcript is unchanged."); }
                after = new()
                {
                    Status = RecordingTextStatus.Ready, Text = result.Text, Segments = result.Segments, Times = result.Words.Count > 0 ? SpokenTimes.Of(result.Text, result.Words).Saved : [], Language = result.Language, Provider = result.Provider,
                    Model = result.Model, DisplayName = result.DisplayName, RecordId = result.RecordId, Duration = result.Duration, AllowedService = text.AllowedService,
                    Warning = string.Join(" · ", new[] { result.Warning, warning }.Where(item => !string.IsNullOrWhiteSpace(item))) is { Length: > 0 } both ? both : null
                };
            }
            catch (Exception) when (run.IsCancellationRequested) { after = _closing ? text with { Status = RecordingTextStatus.Waiting } : null; }
            // The open question is about the model for all recordings. One that was asked for once is asked about when it is chosen again.
            catch (RecordingServiceNotAllowedException) when (text.With is null) { after = new() { Status = RecordingTextStatus.Asking, Earlier = text.Earlier }; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { error = ex.Message; }
            (Current, Progress) = (null, 0);
            _run = null;
            if (error is not null) Fail(recording, text, error);
            else if (after is null) Restore(recording);
            else Save(recording, after);
        }
    }

    private RecordingText? Finished(string recording) => Of(recording) is { } text ? text.Status == RecordingTextStatus.Ready ? text with { RepeatError = null } : text.Earlier : null;

    // There is no new text. The one from before is still right, and the reason is kept beside it.
    private void Fail(string recording, RecordingText text, string error) => Save(recording, text.Earlier is { } earlier
        ? earlier with { RepeatError = error }
        : new() { Status = RecordingTextStatus.Failed, Error = error, AllowedService = text.AllowedService });

    private void Restore(string recording)
    {
        if (Of(recording)?.Earlier is { } earlier) Save(recording, earlier); else Remove(recording);
    }

    private void Save(string recording, RecordingText text)
    {
        _texts[Key(recording)] = text;
        try { store.Write(recording, text); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The text stays usable until the app closes.
            if (text.Status == RecordingTextStatus.Ready)
                _texts[Key(recording)] = text with { Warning = Loc.T("The text could not be saved. Copy it before closing the app.") };
        }
        Notify(recording);
    }

    private void Remove(string recording)
    {
        _texts.Remove(Key(recording));
        try { store.Delete(recording); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("A recording's text could not be removed: {0}", ex.GetType().Name); }
        Notify(recording);
    }

    private bool IsQueued(string recording) => _waiting.Any(waiting => Same(waiting, recording)) || Current is { } current && Same(current, recording);
    private void Notify(string recording) => Changed?.Invoke(recording);
    private static string Key(string recording) => RecordingTextStore.Key(recording);
    private static bool Same(string left, string right) => string.Equals(Key(left), Key(right), StringComparison.OrdinalIgnoreCase);

    private sealed class Report(Action<double> report) : IProgress<double>
    {
        void IProgress<double>.Report(double value) => report(value);
    }
}
