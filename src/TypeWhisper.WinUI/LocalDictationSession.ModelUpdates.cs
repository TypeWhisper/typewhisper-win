using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Newer versions of models that are on this PC already. They are offered and never downloaded on their own.
internal sealed partial class LocalDictationSession
{
    /// <summary>A model that gets its newer version.</summary>
    internal sealed record ModelUpdate(string PluginId, string ModelId, string Name, long Bytes);

    internal ModelDownloadController ModelUpdateDownload { get; } = new(ModelDownloadFailure.Describe) { EndsWithItsPlugin = true };
    /// <summary>The model whose newer version is being downloaded or taken into use.</summary>
    internal ModelUpdate? UpdatingModel { get; private set; }

    /// <summary>
    /// Downloads the newer version of a model and takes it into use. The download holds neither the session nor the
    /// plugins, so the user dictates with the installed version and can choose another model meanwhile.
    /// </summary>
    /// <returns>Why that did not work, or null, also after a cancellation.</returns>
    internal async Task<string?> UpdateModelAsync(ModelUpdate update)
    {
        if (_disposed || UpdatingModel is not null || ModelUpdateDownload.State.IsClosing) return Loc.T("Finish the current model operation before starting another.");
        var local = update.PluginId == LocalTranscriptionPlugin.PluginId;
        var model = local ? null : RegistryModel(update);
        if (!local && model is null) return Loc.T("This model is no longer available. Refresh its provider settings.");
        UpdatingModel = update;
        try
        {
            await ModelUpdateDownload.RunAsync((progress, ct) => local ? Models.DownloadUpdateAsync(update.ModelId, progress, ct)
                : PluginRuntime.DownloadModelUpdateAsync(model!, progress, ct));
            var state = ModelUpdateDownload.State;
            if (!state.Succeeded) return state.Canceled || _disposed ? null : state.Message;
            return await FinishModelUpdateAsync(update, model);
        }
        finally
        {
            UpdatingModel = null;
            if (!_disposed) Changed?.Invoke();
        }
    }

    private PortableDownloadableModel? RegistryModel(ModelUpdate update) => PluginRuntime.TranscriptionProviders
        .Where(provider => provider.PluginId == update.PluginId).SelectMany(provider => provider.ModelStates).FirstOrDefault(item => item.ModelId == update.ModelId);

    // A loaded model is loaded again, which takes seconds. That waits until no dictation runs; one that begins meanwhile
    // records and waits for the model, as after any choice of a model. Without this step the next start of the app does it.
    private async Task<string?> FinishModelUpdateAsync(ModelUpdate update, PortableDownloadableModel? model)
    {
        while (!CanChangeProvider || Models.Busy || !_gate.Wait(0))
        {
            await WaitForFreeSessionAsync();
            if (_disposed) return null;
        }
        try
        {
            SetStatus(Loc.T("Loading model…"), DictationPhase.LoadingModel);
            await _livePreview.StopAsync();
            if (model is null) await Models.FinishUpdateAsync(update.ModelId);
            else
            {
                // The plugin can have been turned off since the download ended. Its next start uses the new files.
                if (PluginRuntime.TranscriptionProviders.All(provider => provider.PluginId != update.PluginId)) return null;
                await PluginRuntime.FinishModelUpdateAsync(model);
                await PluginRuntime.RefreshCapabilitiesAsync();
            }
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("models.update.finish-failed", ex);
            return ModelTexts.NotStarted(ex, update.Name);
        }
        finally
        {
            _gate.Release();
            if (!_disposed) SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose and configure a transcription provider under All models."), DictationPhase.Idle);
        }
    }

    private async Task WaitForFreeSessionAsync()
    {
        var free = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Free() => free.TrySetResult();
        ActionsAvailable += Free;
        // Not everything that holds the session says when it ends.
        try { await Task.WhenAny(free.Task, Task.Delay(TimeSpan.FromSeconds(2))); }
        finally { ActionsAvailable -= Free; }
    }
}
