using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    internal TypeWhisper.Presentation.RecorderPreferencesStore RecorderPreferences { get; } = new(WinUIProfile.DataPath("recorder.json"), WinUIProfile.DataPath("recordings"));
    /// <summary>The outputs whose sound can be recorded.</summary>
    /// <param name="Devices">All that are connected.</param>
    /// <param name="Default">The ID of the one Windows uses.</param>
    internal sealed record RecorderOutputs(IReadOnlyList<SystemAudioOutputDevice> Devices, string? Default);
    internal RecorderOutputs GetRecorderOutputDevices()
    {
        using var systemAudio = new SystemAudioCaptureService();
        return new(systemAudio.GetAvailableOutputDevices(), systemAudio.DefaultDeviceId);
    }
    /// <summary>The microphones of a dictation, when some were chosen for it.</summary>
    internal IReadOnlyList<MicrophonePriorityItem> DictationMicrophones => _microphones is [{ Id: "default" }, ..] ? [] : _microphones;
    // Read by the recording while it runs, on any thread. All of it is replaced and never changed.
    private RecorderDevices RecorderDevices
    {
        get
        {
            var chosen = RecorderPreferences.Current;
            return new(chosen.MicrophoneId switch
            {
                null => DictationMicrophones,
                Presentation.RecorderPreferences.WindowsMicrophone => [],
                var id => [new(id, chosen.MicrophoneName ?? id)]
            }, chosen.OutputDeviceId, chosen.OutputDeviceName);
        }
    }
    /// <summary>The microphone a recording would open now, or null without one, and the name of the chosen one when another takes its place.</summary>
    internal (string? Name, string? InsteadOf) FindRecorderMicrophone()
    {
        var devices = GetMicrophones();
        var wanted = RecorderDevices.Microphones;
        var found = wanted.Select(item => MicrophoneFailure.ResolvePriorityDevice(item, devices)).FirstOrDefault(device => device is not null);
        return found is not null ? (found.Name, null) : (devices.FirstOrDefault(device => device.IsDefault)?.Name, wanted.Count == 0 ? null : wanted[0].Name);
    }
    private bool _recorderReserved;
    internal RecorderCaptureAdapter CreateRecorderCapture() => new(() => RecorderDevices);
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
    internal bool CanRestart => CanChangeProvider && !RecorderRuns && UpdatingModel is null;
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
