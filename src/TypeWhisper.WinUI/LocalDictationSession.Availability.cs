namespace TypeWhisper.WinUI;

// Whether settings of plugins and models can be changed now, for the buttons that do it.
internal sealed partial class LocalDictationSession
{
    private int _availabilityQueued;

    /// <summary>
    /// Raised on the UI thread after an operation gave the session or the plugins free. <see cref="Changed"/> comes
    /// while the operation still holds them, so a button that was drawn then stays off without this.
    /// </summary>
    internal event Action? ActionsAvailable;

    private void FollowAvailability()
    {
        _gate.Entered += StopSpeakerModelAttempt;
        _gate.Released += QueueAvailability;
        PluginRuntime.OperationEnded += QueueAvailability;
    }

    private void QueueAvailability()
    {
        if (Interlocked.Exchange(ref _availabilityQueued, 1) == 1) return;
        if (!_fileDispatcher.Enqueue(() => { _availabilityQueued = 0; if (!_disposed) ActionsAvailable?.Invoke(); })) _availabilityQueued = 0;
    }

    /// <summary>What <see cref="CanStartPluginSettingsAction"/> waits for, in words for the user, or null when nothing holds it back.</summary>
    internal string? PluginSettingsHold => _disposed || CanStartPluginSettingsAction ? null
        : DownloadRuns ? Loc.T("Possible again once the current download is finished.") : SessionOperationRefusal() switch
    {
        "file-transcription" or "recording-text" => Loc.T("Possible again once the transcription is finished."),
        "recorder" => Loc.T("Possible again once the recording has ended."),
        "workflow" or "recording" or "phase-processing" => Loc.T("Possible again once the dictation is finished."),
        "phase-loadingmodel" => Loc.T("Possible again once the model is loaded."),
        _ => Loc.T("Possible again once the plugins are done with their current work.")
    };

    private bool DownloadRuns => RegistryModelDownload.State is { IsBusy: true, IsRemoval: false } || LocalLlmDownload.State is { IsBusy: true, IsRemoval: false }
        || SpeakerModelDownload.State.IsBusy && !SpeakerModelRests || Models.DownloadingModelId is not null;
}
