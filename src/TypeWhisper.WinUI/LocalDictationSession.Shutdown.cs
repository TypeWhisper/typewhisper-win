using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    private readonly OperationCancellationScope _operationCancellation = new();
    private readonly AsyncShutdownCoordinator _shutdown = new();
    internal bool CanCancelProcessing => !_disposed && !_fileBusy && _phase == DictationPhase.Processing && !_operationCancellation.Token.IsCancellationRequested;

    internal void RequestCancel() => RequestCancel(null);
    // refusal: the reason of a policy that ends the operation instead of the user.
    private void RequestCancel(string? refusal)
    {
        // Adoption begins a fresh cancellation scope, so a capture still waiting for its model is marked instead.
        // A policy is judged at the adoption, which names its reason.
        if (_earlyCapture && refusal is null) _earlyCancelled = true;
        try { if (refusal is null) _operationCancellation.Cancel(); else _operationCancellation.Refuse(refusal); }
        catch (AggregateException ex) { AppDiagnostics.WriteFailure("dictation.cancel.callback-failed", ex); }
        _livePreview.Cancel();
        _cloudStream?.Cancel();
        if (!_disposed && !_fileBusy && _phase == DictationPhase.Processing)
            SetStatus(refusal ?? Loc.T("Canceling processing…"), DictationPhase.Processing);
    }

    internal Task ShutdownAsync() => _shutdown.Run(() =>
    {
        _disposed = true;
        _audio.SuspendMicrophonePreroll(true);
        _lastCompletedDictation.Close();
        CtcVocabulary.RequestCancelActivation();
        Models.CancelStartLoad();
        try { _operationCancellation.Close(); }
        catch (AggregateException ex) { AppDiagnostics.WriteFailure("dictation.shutdown.cancel-failed", ex); }
        _recordingCancellation?.Cancel();
        StopLivePart();
        _livePreview.Cancel();
        _cloudStream?.Cancel();
        _retentionTimer.Stop();
        StopSilenceMonitoring();
        return DrainAndReleaseAsync(Task.WhenAll(_training?.DisposeAsync().AsTask() ?? Task.CompletedTask, CorrectionLearning.Cancel(), Packages.Updates.ShutdownAsync(), HistoryRetention.CloseAndDrainAsync(), Recovery.ShutdownAsync(),
            DrainSpokenFeedbackAsync(), RegistryModelDownload.ShutdownAsync(), ModelUpdateDownload.ShutdownAsync(), LocalLlmDownload.ShutdownAsync(), SpeakerModelDownload.ShutdownAsync(), CancelAndDrainLocalLlmLoadAsync()));
    });

    private async Task DrainAndReleaseAsync(Task retentionDrain)
    {
        await retentionDrain;
        await _gate.WaitAsync();
        var failures = new List<Exception>();
        async Task Release(Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { failures.Add(ex); AppDiagnostics.WriteFailure("dictation.shutdown.step-failed", ex); }
        }
        try
        {
            await Release(() => StopRecoveryCaptureAsync(preserve: true));
            await Release(_livePreview.StopAsync);
            await Release(StopCloudStreamAsync);
            // A recording still open at exit has not restored the model its workflow replaced.
            await Release(RestoreWorkflowModelAsync);
            await Release(() => _plugins.DisposeAsync().AsTask());
            await Release(() => { _effects.End(); _audio.Dispose(); return Task.CompletedTask; });
            // Windows remembers each app's volume, so lowered apps are restored before exiting, and the journal
            // in the profile is no longer written once this completes.
            await Release(_ducking.ShutdownAsync);
            await Release(() => _recoveryAudio.DisposeAsync().AsTask());
            await Release(() => _inserter.Restored);
            await Release(async () => { if (_originalField is not null) await _originalField.DisposeAsync(); _originalField = null; _inserter.Dispose(); _operationCancellation.Dispose(); });
        }
        finally { _gate.Release(); }
        if (failures.Count > 0) throw new AggregateException("Some resources could not be shut down cleanly.", failures);
    }
}
