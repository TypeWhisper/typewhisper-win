using System.Runtime.ExceptionServices;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The model that tells speakers apart. Its plugin page, the recordings and modules ask for it, and all of them get the
// same download.
internal sealed partial class LocalDictationSession
{
    private readonly Lock _speakerModelSync = new();
    private Task _speakerModelRun = Task.CompletedTask;
    // Whoever waits for the download. It ends when the last one no longer wants it.
    private int _speakerModelWaiting;

    internal ModelDownloadController SpeakerModelDownload { get; } = new(ModelDownloadFailure.Describe);
    /// <summary>The provider whose model is downloaded, or was last.</summary>
    internal PortableDiarizationProvider? SpeakerModel { get; private set; }
    /// <summary>Whether the download rests because of a dictation, a recording or a transcription. It goes on by itself.</summary>
    internal bool SpeakerModelRests { get; private set; }

    // The part of the download that holds the plugin runtime now.
    private volatile CancellationTokenSource? _speakerModelAttempt;
    // The download keeps nobody waiting. Whatever takes the session gate stops it, and the runtime is free right after.
    private bool RuntimeIsTaken => PluginRuntime.IsBusy && _speakerModelAttempt is null;

    private void StopSpeakerModelAttempt()
    {
        try { _speakerModelAttempt?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Downloads the model of a provider unless it is there, or joins the download that runs. Everything else goes first:
    /// the download rests until it is over and then goes on where it was.
    /// </summary>
    /// <exception cref="ManagedPolicyDeniedException">The policy turns model downloads off.</exception>
    /// <exception cref="InvalidOperationException">It failed or the user stopped it, in words for the user.</exception>
    internal async Task PrepareSpeakerModelAsync(string providerId, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (PluginRuntime.DiarizationProviders.FirstOrDefault(item => string.Equals(item.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)) is { } provider)
        {
            if (provider.ModelsInstalled) return;
        }
        // The runtime knows why it is gone.
        else { await PluginRuntime.PrepareDiarizationModelsAsync(providerId, progress, cancellationToken); return; }
        if (ModelDownloadRefusal() is { } refused) throw new ManagedPolicyDeniedException("model-download", refused);
        cancellationToken.ThrowIfCancellationRequested();
        void Report() { if (SpeakerModelDownload.State is { IsBusy: true, Progress: { } part }) progress?.Report(part); }
        Task run;
        SpeakerModelDownload.Changed += Report;
        try
        {
            lock (_speakerModelSync)
            {
                if (_speakerModelRun.IsCompleted) { SpeakerModel = provider; _speakerModelRun = DownloadSpeakerModelAsync(providerId); }
                else if (SpeakerModel?.ProviderId != provider.ProviderId) throw new InvalidOperationException(Loc.T("Finish the current model operation first."));
                run = _speakerModelRun;
                _speakerModelWaiting++;
            }
            var waits = true;
            try { await run.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (Leave()) await SpeakerModelDownload.CancelAndDrainAsync().ConfigureAwait(false);
                throw;
            }
            catch (OperationCanceledException) { throw new InvalidOperationException(Loc.T("The download was stopped. It goes on from there the next time.")); }
            finally { Leave(); }

            bool Leave()
            {
                lock (_speakerModelSync)
                {
                    if (!waits) return false;
                    waits = false;
                    return --_speakerModelWaiting == 0;
                }
            }
        }
        finally { SpeakerModelDownload.Changed -= Report; }
    }

    private async Task DownloadSpeakerModelAsync(string providerId)
    {
        Exception? failure = null;
        // Not on the caller's thread, which holds the lock.
        await Task.Yield();
        await SpeakerModelDownload.RunAsync(async (progress, token) =>
        {
            // Whoever asked can have left before the controller could be stopped.
            lock (_speakerModelSync) if (_speakerModelWaiting == 0) throw new OperationCanceledException();
            try { await DownloadBetweenDictationsAsync(providerId, progress, token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex; throw; }
        }).ConfigureAwait(false);
        if (SpeakerModelDownload.State is { Succeeded: true }) return;
        if (failure is null or OperationCanceledException) throw new OperationCanceledException();
        AppDiagnostics.WriteFailure("speaker-model.download-failed", failure);
        if (failure is ManagedPolicyDeniedException) ExceptionDispatchInfo.Throw(failure);
        throw new InvalidOperationException(SpeakerModelDownload.State.Message, failure);
    }

    private async Task DownloadBetweenDictationsAsync(string providerId, IProgress<double> progress, CancellationToken token)
    {
        while (true)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            // Before the look at the session, so that no start in between is missed.
            _speakerModelAttempt = attempt;
            RecordingStarting += StopSpeakerModelAttempt;
            // A policy that turns downloads off ends it inside the runtime.
            try
            {
                if (CanStartPluginSettingsAction)
                {
                    Rest(false);
                    await PluginRuntime.PrepareDiarizationModelsAsync(providerId, progress, attempt.Token).ConfigureAwait(false);
                    return;
                }
                Rest(true);
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Rest(true);
                AppDiagnostics.Write("speaker-model.gave-way");
            }
            finally { RecordingStarting -= StopSpeakerModelAttempt; _speakerModelAttempt = null; }
            await Task.Delay(500, token).ConfigureAwait(false);
        }

        void Rest(bool rests)
        {
            if (SpeakerModelRests == rests) return;
            SpeakerModelRests = rests;
            QueueAvailability();
        }
    }

    // Tries again after a failure. The bar and the page show the result.
    private bool DownloadSpeakerModelAgain(string providerId)
    {
        if (_disposed || SpeakerModelDownload.State.IsBusy) return false;
        _ = RunAsync();
        return true;

        async Task RunAsync()
        {
            try { await PrepareSpeakerModelAsync(providerId, null, CancellationToken.None); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("speaker-model.again-failed", ex); }
        }
    }
}
