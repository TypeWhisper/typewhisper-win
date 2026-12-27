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
    internal RecorderCaptureAdapter CreateRecorderCapture() => new(_audio, _fileDispatcher);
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
    /// Reserves the microphone for a recording. A recording that is being transcribed does not hold it up: its current part
    /// ends by itself, and the next one waits until this recording is over.
    /// </summary>
    internal IDisposable ReserveRecording()
    {
        if (!_transcribingRecording) return ReserveRecorder();
        if (SpokenFeedback.IsBusy)
            throw new InvalidOperationException(Loc.T("Stop spoken feedback under Memory and reading aloud before starting the recorder."));
        if (SessionOperationRefusal(besideRecordingText: true) is not null || Models.Busy)
            throw new InvalidOperationException(Loc.T("Finish dictation, file transcription or model setup before starting the recorder."));
        _recorderReserved = true;
        var gate = _gate.WaitAsync();
        try { StopHistoryPlayback?.Invoke(); Changed?.Invoke(); return new RecordingReservation(this, gate); }
        catch { _recorderReserved = false; ReleaseAfter(gate); throw; }
    }
    private void ReleaseAfter(Task gate) => _ = gate.ContinueWith(_ => _gate.Release(), TaskScheduler.Default);
    private sealed class RecordingReservation(LocalDictationSession session, Task gate) : IDisposable
    {
        private bool _released;
        public void Dispose()
        {
            if (_released) return;
            _released = true;
            session._recorderReserved = false;
            session.ReleaseAfter(gate);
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
