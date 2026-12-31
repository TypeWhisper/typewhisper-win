using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    internal Task<IAsyncDisposable?> BeginApiModelOverrideAsync(ParsedApiTranscription request, CancellationToken ct) =>
        BeginApiModelOverrideAsync(request.Engine, request.Model, request.AwaitDownload, ct);

    // The caller owns _gate (and the file pipeline _fileBusy) until this scope is disposed. A model that is only lent
    // gets ready without becoming the selection.
    internal async Task<IAsyncDisposable?> BeginApiModelOverrideAsync(string? engine, string? modelId, bool awaitDownload, CancellationToken ct, bool lent = false)
    {
        ct.ThrowIfCancellationRequested();
        DictationProviderOption? provider = null;
        if (engine is { Length: > 0 })
        {
            // An engine the policy unloaded is judged through the package that served it, before it reads as unknown.
            provider = ApiModelProvider(engine)
                ?? (PluginRuntime.SelectionPackageRefusal(RegistrySelectionId(engine)) is { } refusedEngine
                    ? throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("transcription", refusedEngine)
                    : throw new LocalApiRequestException(404, "Transcription engine not found."));
        }
        if (modelId is { Length: > 0 })
        {
            var qualified = DictationProviders.FirstOrDefault(item => modelId.StartsWith(item.Id + ":", StringComparison.Ordinal));
            if (qualified is not null)
            {
                if (provider is not null && provider.Id != qualified.Id)
                    throw new LocalApiRequestException(400, "The requested engine and model belong to different providers.");
                provider = qualified;
                modelId = modelId[(qualified.Id.Length + 1)..];
            }
            if (provider is null)
            {
                // A provider that offers the ID now wins over one that offered it before.
                var matches = DictationProviders.Where(item => item.Models.Any(model => model.Id == modelId)).ToArray();
                if (matches.Length == 0) matches = DictationProviders.Where(item => item.Models.Any(model => model.IsNamed(modelId))).ToArray();
                provider = matches.FirstOrDefault(item => item.Id == _providerId)
                    ?? (matches.Length == 1 ? matches[0] : null);
                // A qualified model whose provider the policy unloaded is judged through the package that served it.
                if (provider is null && modelId.IndexOf(':') is > 0 and var separator
                    && PluginRuntime.SelectionPackageRefusal(RegistrySelectionId(modelId[..separator])) is { } refusedPrefix)
                    throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("transcription", refusedPrefix);
                if (provider is null) throw new LocalApiRequestException(matches.Length == 0 ? 404 : 400,
                    matches.Length == 0 ? "Transcription model not found." : "Specify an engine for this ambiguous model ID.");
            }
        }
        provider ??= ApiModelProvider(_providerId)
            ?? throw new LocalApiRequestException(409, "Choose a transcription provider first.");
        // The model the start still loads in the background is the default of the local engine and the one to restore
        // afterwards. A refused one is not worth the wait.
        if (provider.Id == "local" && provider.Refusal is null && !Models.StartLoad.IsCompleted)
        {
            await Models.StartLoad.WaitAsync(ct);
            provider = ApiModelProvider("local") ?? throw new LocalApiRequestException(404, "Transcription engine not found.");
        }
        // A provider the policy refuses answers 403, the documented policy contract, before any readiness conflict.
        if (provider.Refusal is { } refusedProvider) throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("transcription", refusedProvider);
        if (!provider.Enabled) throw new LocalApiRequestException(409, "Enable this transcription provider first.");
        if (provider.Cloud && !provider.Configured) throw new LocalApiRequestException(409, "Configure this transcription provider first.");
        modelId ??= provider.SelectedModelId ?? provider.PreferredModelId
            ?? (awaitDownload ? provider.Models.FirstOrDefault()?.Id : null);
        if (modelId is null) throw new LocalApiRequestException(409, "Choose a downloaded model, or set await_download to true.");
        // A model the provider renamed since is used under its current ID.
        var model = provider.Models.FirstOrDefault(item => item.Id == modelId) ?? provider.Models.FirstOrDefault(item => item.IsNamed(modelId))
            ?? throw new LocalApiRequestException(404, "Transcription model not found in this engine.");
        modelId = model.Id;
        // An enforced pair wins over request overrides: a different provider or model is refused, never substituted silently.
        if (SelectionRefusal(provider.Id, modelId) is { } refused) throw new LocalApiRequestException(403, refused);
        if (provider.Id == _providerId && modelId == ActiveModelId && IsReady) return null;
        if (!model.Ready && !awaitDownload)
            throw new LocalApiRequestException(409, "The requested model is not downloaded. Set await_download to true to download it.");

        var previousProvider = _providerId;
        // A plugin that still reports a former ID is restored to the model under its current ID.
        var previousModel = provider.Id == "local" ? Models.ActiveModelId
            : provider.SelectedModelId is { } selected && provider.Models.All(item => item.Id != selected)
                ? provider.Models.FirstOrDefault(item => item.IsNamed(selected))?.Id ?? selected : provider.SelectedModelId;
        var previousLocalSelection = Models.SelectedModelId;
        // A provider that can use a model without saving it keeps the user's saved model untouched, also when the app
        // stops during the request. Other providers select the request's model and then the previous one, and the
        // plugin saves both.
        var transient = provider.Id != "local" && PluginRuntime.SupportsModelOverride(RegistrySelectionId(provider.Id));
        // The portable SDK cannot restore a null selection. Do not make a
        // persistent first-time selection as a side effect of one request.
        if (provider.Id != "local" && !transient && previousModel is null && !lent)
            throw new LocalApiRequestException(409, "Select an initial model for this provider before using a request-specific override.");
        var changedModel = false;
        PortableDownloadableModel? overridden = null;
        var scope = new ApiModelOverrideScope(async () =>
        {
            try
            {
                if (!changedModel) return;
                if (provider.Id == "local")
                {
                    await Models.RestoreRequestModelAsync(previousModel, previousLocalSelection);
                }
                else if (overridden is not null)
                {
                    await PluginRuntime.ClearModelOverrideAsync(overridden, CancellationToken.None);
                    await PluginRuntime.RefreshCapabilitiesAsync();
                }
                // A provider that never had a model keeps the lent one, which nobody else uses.
                else if (previousModel is not null)
                {
                    var states = await PluginRuntime.GetModelStatesAsync(RegistrySelectionId(provider.Id), CancellationToken.None);
                    var previous = states.FirstOrDefault(item => item.ModelId == previousModel)
                        ?? throw new InvalidOperationException("The previous transcription model is no longer available for restoration.");
                    await PluginRuntime.SelectModelAsync(previous, CancellationToken.None);
                    await PluginRuntime.RefreshCapabilitiesAsync();
                }
            }
            finally { if (!lent) _providerId = previousProvider; }
        });
        try
        {
            if (provider.Id == "local")
            {
                if (!model.Ready) await Models.DownloadAsync(modelId, ct, propagateErrors: true);
                changedModel = true;
                await Models.ActivateAsync(modelId, ct, persistSelection: false, forRequest: true);
            }
            else
            {
                var states = await PluginRuntime.GetModelStatesAsync(RegistrySelectionId(provider.Id), ct);
                var target = states.FirstOrDefault(item => item.ModelId == modelId)
                    ?? throw new LocalApiRequestException(404, "The requested model is no longer available.");
                if (target.SupportsDownload && !target.Downloaded)
                {
                    if (!awaitDownload) throw new LocalApiRequestException(409, "Set await_download to true to download this model.");
                    await PluginRuntime.DownloadModelAsync(target, null, ct);
                }
                changedModel = true;
                if (transient)
                {
                    // Set before the call: the restore clears an override that failed halfway, and a second clear is harmless.
                    overridden = target;
                    await PluginRuntime.OverrideModelAsync(target, ct);
                }
                else await PluginRuntime.SelectModelAsync(target, ct);
                await PluginRuntime.RefreshCapabilitiesAsync();
            }
            ct.ThrowIfCancellationRequested();
            if (lent) return scope;
            _providerId = provider.Id;
            if (!IsReady) throw new LocalApiRequestException(409, "The requested transcription model is not ready.");
            return scope;
        }
        catch (Exception ex) when (ModelStorageSpace.DescribeFailure(ex) is { } storageMessage)
        {
            await scope.DisposeAsync();
            throw new LocalApiRequestException(507, storageMessage);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    private sealed class ApiModelOverrideScope(Func<Task> restore) : IAsyncDisposable
    {
        private Func<Task>? _restore = restore;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _restore, null) is { } action) await action();
        }
    }
}
