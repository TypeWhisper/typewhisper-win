using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    internal static string SessionProviderId(string selectionId) =>
        selectionId == CloudTranscriptionPlugin.PluginId ? "groq" : selectionId;

    internal bool IsRegistryModelSelected(PortableDownloadableModel model) =>
        RegistrySelectionId(_providerId) == model.SelectionId
        && ActiveRegistryProvider?.SelectedModelId == model.ModelId;

    internal ModelDownloadController RegistryModelDownload { get; } = new(ModelDownloadFailure.Describe);
    internal PortableDownloadableModel? ActiveRegistryModelDownload { get; private set; }

    internal async Task<string?> DownloadRegistryModelAsync(PortableDownloadableModel model)
    {
        if (!IsPluginPresent(model.PluginId)) return Loc.T("Install this plugin under Plugins first.");
        if (!CanChangeProvider || Models.Busy || RegistryModelDownload.State.IsClosing || !_gate.Wait(0))
            return Loc.T("Finish dictation and model operations before downloading a model.");
        ActiveRegistryModelDownload = model;
        try
        {
            SetStatus(Loc.T("Downloading {0}…", model.DisplayName), DictationPhase.Configuring);
            await RegistryModelDownload.RunAsync(async (progress, ct) =>
            {
                await _livePreview.StopAsync();
                ct.ThrowIfCancellationRequested();
                await PluginRuntime.DownloadModelAsync(model, progress, ct);
            });
            if (_disposed) return Loc.T("The application is shutting down.");
            await PluginRuntime.RefreshCapabilitiesAsync();
            return RegistryModelDownload.State.Succeeded ? null : RegistryModelDownload.State.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Loc.T("The model operation could not finish. Refresh its status and check the plugin's configuration.");
        }
        finally
        {
            ActiveRegistryModelDownload = null;
            _gate.Release();
            if (!_disposed)
                SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose and configure a transcription provider under All models."), DictationPhase.Idle);
        }
    }

    internal Task CancelRegistryModelDownloadAsync() => RegistryModelDownload.CancelAndDrainAsync();

    internal async Task<string?> RemoveLocalModelAsync(string modelId, long expectedGeneration)
    {
        if (!CanChangeProvider || Models.Busy || RegistryModelDownload.State.IsClosing || !_gate.Wait(0))
            return Loc.T("Finish dictation and model operations before removing a model.");
        try
        {
            SetStatus(Loc.T("Removing model…"), DictationPhase.Configuring);
            await RegistryModelDownload.RunRemovalAsync(async ct =>
            {
                await _livePreview.StopAsync();
                ct.ThrowIfCancellationRequested();
                await Models.RemoveAsync(modelId, expectedGeneration, ct);
            });
            return RegistryModelDownload.State.Succeeded ? null : Models.Error ?? RegistryModelDownload.State.Message;
        }
        finally
        {
            _gate.Release();
            if (!_disposed) SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose a downloaded model under All models."), DictationPhase.Idle);
        }
    }

    internal async Task<string?> RemoveRegistryModelAsync(PortableDownloadableModel model)
    {
        if (!IsPluginPresent(model.PluginId)) return Loc.T("This plugin is no longer installed.");
        if (!CanChangeProvider || Models.Busy || RegistryModelDownload.State.IsClosing || !_gate.Wait(0))
            return Loc.T("Finish dictation and model operations before removing a model.");
        ActiveRegistryModelDownload = model;
        try
        {
            SetStatus(Loc.T("Removing {0}…", model.DisplayName), DictationPhase.Configuring);
            await RegistryModelDownload.RunRemovalAsync(async ct =>
            {
                await _livePreview.StopAsync();
                ct.ThrowIfCancellationRequested();
                await PluginRuntime.RemoveModelAsync(model, ct);
            });
            if (_disposed) return Loc.T("The application is shutting down.");
            await PluginRuntime.RefreshCapabilitiesAsync();
            return RegistryModelDownload.State.Succeeded ? null : RegistryModelDownload.State.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Loc.T("The model operation could not finish. Refresh its status before trying again.");
        }
        finally
        {
            ActiveRegistryModelDownload = null;
            _gate.Release();
            if (!_disposed)
                SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose and configure a transcription provider under All models."), DictationPhase.Idle);
        }
    }

    /// <param name="dictate">Whether to dictate with the model from now on. Otherwise the plugin only remembers it.</param>
    internal async Task<string?> UseRegistryModelAsync(PortableDownloadableModel model, bool dictate = true, CancellationToken cancellation = default)
    {
        if (SelectionRefusal(SessionProviderId(model.SelectionId), model.ModelId) is { } refused) return refused;
        string? saveError = null;
        var error = await ChangeRegistryPluginAsync(model.PluginId, async () =>
        {
            // A provider the policy refuses for transcription is not selected, even while its package stays loaded;
            // judged again after the load, before the selection is saved.
            DenyRegistrySelectionIfRefused(model.SelectionId);
            var ct = _operationCancellation.Begin(cancellation);
            // A cloud service has nothing to load.
            var ended = !model.SupportsDownload ? null : Prepare(model.PluginId, model.ModelId, SpeechName(provider => provider.PluginId == model.PluginId, model.ModelId, model.DisplayName), SessionProviderId(model.SelectionId));
            try { await PluginRuntime.SelectModelAsync(model, ct); }
            catch (Exception ex) { ended?.Invoke(ex); throw; }
            ended?.Invoke(null);
            LentModel.Chosen(SessionProviderId(model.SelectionId), model.ModelId);
            await PluginRuntime.RefreshCapabilitiesAsync();
            if (_disposed || !dictate) return;
            DenyRegistrySelectionIfRefused(model.SelectionId);
            try
            {
                _selection.SetSetting("Provider", SessionProviderId(model.SelectionId));
                _selection.SetSetting("ProviderPluginId", model.PluginId);
                _selection.SetSetting("ProviderName", PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => provider.SelectionId == model.SelectionId)?.Name ?? model.SelectionId);
                _providerId = SessionProviderId(model.SelectionId);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                saveError = Loc.T("The plugin selected the model, but saving the dictation provider failed. Check the active provider under All models before recording.");
            }
        }, loadingModel: dictate ? ModelTexts.Name(model.DisplayName, model.SupportsDownload) : null);
        return error ?? saveError;
    }
}
