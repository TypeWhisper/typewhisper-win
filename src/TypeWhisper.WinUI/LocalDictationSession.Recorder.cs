namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    internal TypeWhisper.Presentation.RecorderPreferencesStore RecorderPreferences { get; } = new(WinUIProfile.DataPath("recorder.json"));
    internal IReadOnlyList<TypeWhisper.WinUI.Platform.SystemAudioOutputDevice> GetRecorderOutputDevices()
    {
        using var systemAudio = new TypeWhisper.WinUI.Platform.SystemAudioCaptureService();
        return systemAudio.GetAvailableOutputDevices();
    }
    private bool _recorderReserved;
    internal RecorderCaptureAdapter CreateRecorderCapture() => new(() => _microphones, _fileDispatcher);
    // For short recordings with the dictation's microphone and model: a word to train, or what a module asks for.
    internal IDisposable ReserveRecorder()
    {
        if (SpokenFeedback.IsBusy)
            throw new InvalidOperationException(Loc.T("Stop spoken feedback under Memory and reading aloud before starting the recorder."));
        if (!CanChangeProvider || Models.Busy || !_gate.Wait(0))
            throw new InvalidOperationException(Loc.T("Finish dictation, file transcription or model setup before starting the recorder."));
        _recorderReserved = true;
        try { StopHistoryPlayback?.Invoke(); Changed?.Invoke(); return new RecorderReservation(this); }
        catch { _recorderReserved = false; _gate.Release(); throw; }
    }
    /// <summary>
    /// Whether a recording runs or is paused. It has a microphone of its own and needs no model, so it goes on beside
    /// dictations, workflows, files and another model. Only what ends the app has to wait for it.
    /// </summary>
    internal bool RecorderRuns { get; private set; }
    /// <summary>Whether the app can close to start again: nothing records, is processed or changes a plugin.</summary>
    internal bool CanRestart => CanChangeProvider && !RecorderRuns;
    /// <param name="computerSound">Whether the recording takes the sound of this PC.</param>
    internal IDisposable BeginRecording(bool computerSound)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // What TypeWhisper plays itself does not belong in the recording.
        StopHistoryPlayback?.Invoke();
        RecorderRuns = true;
        _effects.Suspended = computerSound;
        Changed?.Invoke();
        return new RunningRecording(this);
    }
    /// <summary>
    /// Stops what is being read aloud and waits until it is silent, or a recording would begin with its end. A voice that
    /// does not come to an end holds the recording up only briefly.
    /// </summary>
    internal async Task SilenceSpeechAsync()
    {
        var silent = SpokenFeedback.CancelAndDrainAsync();
        if (await Task.WhenAny(silent, Task.Delay(TimeSpan.FromSeconds(2))) != silent) AppDiagnostics.Write("recorder.speech.still-playing");
        else if (silent.Exception is { } error) AppDiagnostics.WriteFailure("recorder.speech.stop-failed", error);
    }
    private sealed class RunningRecording(LocalDictationSession session) : IDisposable
    {
        public void Dispose()
        {
            if (!session.RecorderRuns) return;
            session.RecorderRuns = false;
            session._effects.Suspended = false;
            session.Changed?.Invoke();
        }
    }
    private sealed class RecorderReservation(LocalDictationSession session) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            session._recorderReserved = false;
            session._gate.Release();
            session.Changed?.Invoke();
        }
    }
}
