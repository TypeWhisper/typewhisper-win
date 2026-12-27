using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    // The registry provider's own model selection before an enforced pair replaced it. The dictation provider and the
    // local engine's model need no retention: the enforced pair is applied without writing their stores.
    private readonly SelectionPolicyStore _selectionPolicy = new(WinUIProfile.DataPath("selection-policy.json"));
    // Engines ask for the selection again on any thread, so the flags that coalesce the passes are changed atomically.
    private int _selectionPolicyApplying;
    private volatile bool _selectionPolicyRerun;
    // The fallback would have changed the provider while the microphone recorded; it applies once the dictation ended.
    private volatile bool _selectionAfterRecording;

    /// <summary>The transcription pair policy enforces, or null.</summary>
    internal static ManagedSelection? EnforcedTranscription => ProviderPolicy.EnforcedTranscription;

    /// <summary>Whether the dictation provider and model are fixed by policy or wait for a readable one.</summary>
    internal static bool TranscriptionSelectionLocked => EnforcedTranscription is not null || ProviderPolicy.TranscriptionSelectionBlocked;

    // Policy names providers by their stable selection ID; the session calls the local engine "local" and the
    // built-in Groq role "groq". IDs compare case-insensitively, as the registry does.
    // Other IDs resolve to the installed provider's own spelling, so session lookups that compare exactly still find it.
    private string PolicyProviderId(string selectionId) =>
        string.Equals(selectionId, LocalTranscriptionPlugin.PluginId, StringComparison.OrdinalIgnoreCase) ? "local"
        : string.Equals(selectionId, CloudTranscriptionPlugin.PluginId, StringComparison.OrdinalIgnoreCase) ? "groq"
        : PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => string.Equals(provider.SelectionId, selectionId, StringComparison.OrdinalIgnoreCase))?.SelectionId ?? selectionId;

    private bool IsProviderId(string policyId, string sessionId) =>
        string.Equals(PolicyProviderId(policyId), sessionId, StringComparison.OrdinalIgnoreCase);

    /// <summary>The model policy enforces for the active provider, or null; shown selected even before it is downloaded.</summary>
    internal string? EnforcedModelId => EnforcedTranscription is { } pair && IsProviderId(pair.ProviderId, _providerId) ? pair.ModelId : null;

    /// <summary>What the locked dictation row says: the required pair, or why it cannot be used yet.</summary>
    internal string? SelectionLockReason()
    {
        if (ProviderPolicy.TranscriptionSelectionBlocked)
            return Loc.T("Your organization's policy could not be read. This operation waits until it is readable.");
        if (EnforcedTranscription is not { } pair) return null;
        var provider = DictationProviders.FirstOrDefault(item => IsProviderId(pair.ProviderId, item.Id));
        var model = provider?.Models.FirstOrDefault(item => pair.IsModel(item.Id));
        return Loc.T("Managed by your organization") + ": " + (provider?.Name ?? pair.ProviderId) + " · " + (model?.Name ?? pair.ModelId)
            + (TranscriptionPolicyRefusal() is { } refused ? " · " + refused : "");
    }

    /// <summary>Why a user or API selection may not become the dictation selection, or null.</summary>
    internal string? SelectionRefusal(string providerId, string modelId)
    {
        if (ProviderPolicy.TranscriptionSelectionBlocked)
            return Loc.T("Your organization's policy could not be read. This operation waits until it is readable.");
        if (EnforcedTranscription is not { } pair) return null;
        return !IsProviderId(pair.ProviderId, providerId)
            ? Loc.T("Your organization requires the transcription provider {0}.", pair.ProviderId)
            : !pair.IsModel(modelId) ? Loc.T("Your organization requires the transcription model {0}.", pair.ModelId) : null;
    }

    // A dictation workflow's own model is ignored while policy fixes the selection: the enforced pair wins.
    private string? WorkflowTranscriptionModel(AutomaticWorkflowSnapshot? workflow) =>
        TranscriptionSelectionLocked ? null : CurrentTranscriptionModel(workflow?.TranscriptionModel);

    // A provider-qualified model ID ("provider:model") as the provider names the model now: a workflow saved with a
    // model the provider has renamed since, such as a retired cloud model, uses its successor (PluginModelInfo.FormerIds).
    internal string? CurrentTranscriptionModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return model;
        var provider = DictationProviders.FirstOrDefault(item => model.StartsWith(item.Id + ":", StringComparison.Ordinal));
        if (provider is null) return model;
        var id = model[(provider.Id.Length + 1)..];
        return provider.Models.Any(item => item.Id == id) ? model
            : provider.Models.FirstOrDefault(item => item.IsNamed(id)) is { } current ? provider.Id + ":" + current.Id : model;
    }

    // The provider at startup: the enforced pair, then the user's saved choice, then a recommendation, then local.
    private string StartupProviderId() => EnforcedTranscription is { } enforced ? PolicyProviderId(enforced.ProviderId)
        : _selection.GetSetting<string>("Provider") is { } chosen ? SessionProviderId(chosen)
        : ProviderPolicy.RecommendedTranscription is { } recommended ? PolicyProviderId(recommended.ProviderId) : "local";

    // The local engine reads the pair when it enables itself, so the enforced model loads once instead of twice.
    internal static (string? Enforced, string? Recommended) LocalEnginePolicyModels()
    {
        var policy = ProviderPolicy;
        return (policy.EnforcedTranscription is { } pair && pair.IsProvider(LocalTranscriptionPlugin.PluginId) ? pair.ModelId : null,
            policy.RecommendedTranscription is { } recommended && recommended.IsProvider(LocalTranscriptionPlugin.PluginId) ? recommended.ModelId : null);
    }

    // Resolved to the installed provider's own spelling: workflow availability checks compare selection IDs exactly.
    private string PolicyLlmProviderId(string selectionId) =>
        LlmProviders.FirstOrDefault(provider => string.Equals(provider.SelectionId, selectionId, StringComparison.OrdinalIgnoreCase))?.SelectionId ?? selectionId;

    private WorkflowLlmSelection? EnforcedLlmSelection() => ProviderPolicy.EnforcedLlm is { } pair ? PolicyLlmSelection(pair) : null;

    private WorkflowLlmSelection? RecommendedLlmSelection() => ProviderPolicy.RecommendedLlm is { } pair ? PolicyLlmSelection(pair) : null;

    // The provider's own spelling of the model as well: availability checks compare model IDs exactly.
    private WorkflowLlmSelection PolicyLlmSelection(ManagedSelection pair)
    {
        var provider = LlmProviders.FirstOrDefault(item => string.Equals(item.SelectionId, pair.ProviderId, StringComparison.OrdinalIgnoreCase));
        return new(provider?.SelectionId ?? pair.ProviderId,
            provider?.Models.FirstOrDefault(model => pair.IsModel(model.Id))?.Id ?? pair.ModelId);
    }

    /// <summary>Applies the enforced transcription pair after a policy change; serialized behind the dictation gate.</summary>
    internal async Task ApplySelectionPolicyAsync()
    {
        if (_disposed) return;
        _selectionPolicyRerun = true;
        // A pass that runs already sees the request; after it ends, a request that came too late for it starts another.
        while (!_disposed && _selectionPolicyRerun && Interlocked.CompareExchange(ref _selectionPolicyApplying, 1, 0) == 0)
        {
            try
            {
                do
                {
                    _selectionPolicyRerun = false;
                    await _gate.WaitAsync();
                    try { await ApplySelectionPolicyCoreAsync(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("policy.selection.apply-failed", ex); }
                    finally { _gate.Release(); }
                } while (_selectionPolicyRerun && !_disposed);
            }
            // A full fence: the loop condition must not read the rerun request before this release is visible, or a
            // request that saw the pass still running and the pass that missed it would both stop.
            finally { Interlocked.Exchange(ref _selectionPolicyApplying, 0); }
        }
    }

    // Called once a dictation released the gate: applies the selection a recording held back.
    private void ApplySelectionDeferredByRecording()
    {
        if (_disposed || _audio.IsRecording || !_selectionAfterRecording) return;
        _selectionAfterRecording = false;
        _ = ApplySelectionPolicyAsync();
    }

    // Runs with the gate held. Never writes the dictation provider store or the local engine's selection; the registry
    // provider's own selection is changed and retained. A request model override (ITranscriptionModelOverride) would not
    // do here: it ends when the package reloads, and nothing applies the enforced pair again then.
    private async Task ApplySelectionPolicyCoreAsync()
    {
        // Disposal may have happened while the caller waited for the gate.
        if (_disposed) return;
        var policy = ProviderPolicy;
        var before = (_providerId, ActiveModelId);
        try
        {
            if (policy.TranscriptionSelectionBlocked) return;
            if (policy.EnforcedTranscription is { } pair)
            {
                await _livePreview.StopAsync();
                _providerId = PolicyProviderId(pair.ProviderId);
                if (!UsesRegistryProvider)
                {
                    await WaitForLocalStartLoadAsync();
                    if (_disposed) return;
                    // Activated under the catalog's own spelling of the required model.
                    if (Models.Enabled && !Models.Busy
                        && Models.Models.FirstOrDefault(item => pair.IsModel(item.Model.Id) && item.Downloaded) is { } required
                        && Models.ActiveModelId != required.Model.Id)
                        await Models.ActivateAsync(required.Model.Id, CancellationToken.None, persistSelection: false);
                }
                else if (ActiveRegistryProvider is { } provider && !pair.IsModel(provider.SelectedModelId ?? ""))
                {
                    var target = provider.ModelStates.FirstOrDefault(item => pair.IsModel(item.ModelId));
                    if (target is not null && (!target.SupportsDownload || target.Downloaded))
                    {
                        // The provider is changed only once the user's own model is safely retained. Each replaced
                        // provider keeps its own entry: a pair that moves to another provider leaves the earlier
                        // provider's model retained until no pair is enforced, since the pair refuses selecting it now.
                        if (_selectionPolicy.Current.RetainedModel(provider.SelectionId) is null && provider.SelectedModelId is { } own
                            && !_selectionPolicy.Save(_selectionPolicy.Current.With(provider.SelectionId, own)))
                        {
                            AppDiagnostics.Write("policy.selection.retention-failed");
                            return;
                        }
                        await PluginRuntime.SelectModelAsync(target, CancellationToken.None);
                        await PluginRuntime.RefreshCapabilitiesAsync();
                    }
                }
                return;
            }
            // A recording keeps the provider and model it started with, a workflow's model included. The gate is free
            // while the microphone records, so what changed applies once the dictation ended.
            if (_audio.IsRecording || _workflowModelOverride is not null) { _selectionAfterRecording = true; return; }
            // Confirmed removal: the user's saved provider applies again and a retained registry model is selected once.
            await RestoreRetainedSelectionAsync();
            var chosen = _selection.GetSetting<string>("Provider");
            var saved = chosen is not null ? SessionProviderId(chosen)
                : policy.RecommendedTranscription is { } suggested ? PolicyProviderId(suggested.ProviderId) : "local";
            // While the saved provider is a module's engine that cannot transcribe now, another local provider stands in.
            var effective = EffectiveProviderId(saved);
            if (_providerId != effective)
            {
                if (effective != saved) AppDiagnostics.Write($"modules.transcription-engine.fallback provider={saved} using={effective}");
                await _livePreview.StopAsync(); _providerId = effective;
            }
            // A recommended registry model is the initial selection of a profile without any choice, once it is downloaded.
            if (chosen is null && policy.RecommendedTranscription is { } recommended && UsesRegistryProvider
                && ActiveRegistryProvider is { SelectedModelId: null } fresh && recommended.IsProvider(fresh.SelectionId)
                && fresh.ModelStates.FirstOrDefault(item => recommended.IsModel(item.ModelId)) is { } initial && (!initial.SupportsDownload || initial.Downloaded))
            {
                await PluginRuntime.SelectModelAsync(initial, CancellationToken.None);
                await PluginRuntime.RefreshCapabilitiesAsync();
            }
            if (!UsesRegistryProvider) await WaitForLocalStartLoadAsync();
            if (_disposed) return;
            if (!UsesRegistryProvider && Models.Enabled && !Models.Busy && Models.SavedModelId is { } selected && Models.ActiveModelId != selected
                && Models.Models.Any(item => item.Model.Id == selected && item.Downloaded))
                await Models.ActivateAsync(selected, CancellationToken.None, persistSelection: false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("policy.selection.apply-failed", ex); }
        finally
        {
            if (!_disposed && before != (_providerId, ActiveModelId))
            {
                AppDiagnostics.Write($"policy.selection.applied provider={_providerId} model={ActiveModelId}");
                // A recording that runs keeps its state, so every place that ends it still offers that.
                if (!_audio.IsRecording) SetStatus(IsReady ? ModelReadyStatus() : SelectionLockReason() ?? Loc.T("Choose and configure a transcription provider under All models."), DictationPhase.Idle);
                Changed?.Invoke();
            }
        }
    }

    // Selects each retained registry model once and forgets it only after it applied: a provider that is disabled or
    // refused, or a model that is unavailable right now, keeps its retention for a later pass. Runs with the gate held
    // and only while no pair is enforced.
    private async Task RestoreRetainedSelectionAsync()
    {
        foreach (var (retainedProvider, retainedModel) in _selectionPolicy.Current.Retained?.ToArray() ?? [])
        {
            var provider = PluginRuntime.TranscriptionProviders.FirstOrDefault(item => item.SelectionId == retainedProvider);
            if (provider is null) continue;
            if (provider.SelectedModelId != retainedModel)
            {
                var target = provider.ModelStates.FirstOrDefault(item => item.ModelId == retainedModel);
                if (target is null || (target.SupportsDownload && !target.Downloaded)) continue;
                await _livePreview.StopAsync();
                try { await PluginRuntime.SelectModelAsync(target, CancellationToken.None); }
                catch (ManagedPolicyDeniedException) { continue; }
                await PluginRuntime.RefreshCapabilitiesAsync();
            }
            _selectionPolicy.Save(_selectionPolicy.Current.Without(retainedProvider));
        }
    }

    /// <summary>Conflicts between the enforced pairs and what is installed, allowed or available; for the managed settings page.</summary>
    internal IEnumerable<string> SelectionPolicyIssues()
    {
        var policy = ProviderPolicy;
        if (policy.EnforcedTranscription is { } transcription)
        {
            var provider = DictationProviders.FirstOrDefault(item => IsProviderId(transcription.ProviderId, item.Id));
            if (provider is null)
                yield return ManagedPolicyKeys.TranscriptionProviderId + ": " + Loc.T("The transcription provider {0} is not installed or enabled.", transcription.ProviderId);
            else
            {
                if (provider.Refusal is { } refused) yield return ManagedPolicyKeys.TranscriptionProviderId + ": " + refused;
                else if (!provider.Enabled || !provider.Configured)
                    yield return ManagedPolicyKeys.TranscriptionProviderId + ": " + Loc.T("The transcription provider {0} is not installed or enabled.", transcription.ProviderId);
                if (provider.Models.FirstOrDefault(item => transcription.IsModel(item.Id)) is not { } required)
                    yield return ManagedPolicyKeys.TranscriptionModelId + ": " + Loc.T("The model {0} is not offered by {1}.", transcription.ModelId, provider.Name);
                else if (!required.Ready)
                    yield return ManagedPolicyKeys.TranscriptionModelId + ": " + Loc.T("The model {0} is not downloaded.", transcription.ModelId);
            }
        }
        if (policy.EnforcedLlm is { } llm)
        {
            var provider = LlmProviders.FirstOrDefault(item => string.Equals(item.SelectionId, llm.ProviderId, StringComparison.OrdinalIgnoreCase));
            if (provider is null)
                yield return ManagedPolicyKeys.LlmProviderId + ": " + Loc.T("The text model provider {0} is not installed or enabled.", llm.ProviderId);
            else
            {
                if (PluginRuntime.LlmRefusal(provider.SelectionId) is { } refused) yield return ManagedPolicyKeys.LlmProviderId + ": " + refused;
                if (!provider.Models.Any(item => llm.IsModel(item.Id)))
                    yield return ManagedPolicyKeys.LlmModelId + ": " + Loc.T("The model {0} is not offered by {1}.", llm.ModelId, provider.Name);
            }
        }
    }
}
