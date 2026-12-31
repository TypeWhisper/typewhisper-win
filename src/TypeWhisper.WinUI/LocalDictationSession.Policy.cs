using TypeWhisper.Core.Models;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    // The registry enforces policy for its roles. The local Parakeet path never touches the registry, so its
    // checks live here; its engine reports the sherpa-onnx package as its selection ID.
    private static ManagedProviderPolicy ProviderPolicy => ManagedProviderPolicy.From(WinUIManagedPolicy.Current);

    // The bundled dictionary-boosting package is judged by the allowlist on its own ID, like any other package.
    private static bool CtcAllowed => ProviderPolicy.PluginRefusal(LocalCtcVocabulary.PluginId) is null;

    private static string? LocalTranscriptionRefusal(string? modelId = null) =>
        ProviderPolicy.TranscriptionRefusal(LocalTranscriptionPlugin.PluginId, LocalTranscriptionPlugin.PluginId, ContentLocality.Local, modelId);

    /// <summary>
    /// Why policy refuses the active transcription provider and model before audio is captured, or null. A provider
    /// whose package the policy unloaded, or never loaded, has no role and is judged as a package: through the package
    /// the registry last saw serving the selection, or through the package remembered with the saved selection.
    /// </summary>
    internal string? TranscriptionPolicyRefusal()
    {
        if (!UsesRegistryProvider) return LocalTranscriptionRefusal(Models.ActiveModelId);
        if (ActiveRegistryProvider is { } provider) return PluginRuntime.TranscriptionRefusal(provider.SelectionId, provider.SelectedModelId);
        // The registry knows no such role: policy may require a provider that is not installed or enabled, or it
        // may have unloaded the package.
        return EnforcedTranscription is { } pair && IsProviderId(pair.ProviderId, _providerId)
            ? Loc.T("The transcription provider {0} is not installed or enabled.", pair.ProviderId)
            : SelectedPackageRefusal();
    }

    private string? SelectedPackageRefusal() =>
        PluginRuntime.SelectionPackageRefusal(RegistrySelectionId(_providerId))
        ?? (_selection.GetSetting<string>("ProviderPluginId") is { Length: > 0 } saved ? PluginRuntime.PackageRefusal(saved) : null);

    // Dictionary terms are text: a cloud engine receives them as a prompt only where text processing is allowed.
    private IReadOnlyList<string>? PromptTermsFor(string selectionId, IReadOnlyList<string>? terms) =>
        terms is null || PluginRuntime.TranscriptionPromptRefusal(selectionId) is not null ? null : terms;

    /// <summary>
    /// Whether the active model gets the dictionary terms by itself, with the audio or in the check after it. Without a
    /// chosen model nothing is known, and that counts as yes.
    /// </summary>
    internal bool TermsReachModel => UsesRegistryProvider
        ? ActiveRegistryProvider is not { SelectedModelId: not null } provider
            || provider.SupportsDictionaryTerms && PluginRuntime.TranscriptionPromptRefusal(provider.SelectionId) is null
        : Models.ActiveModelId is null || LocalModelIsRescored && CtcVocabulary.Enabled;

    private void DenyLocalTranscriptionIfRefused()
    {
        if (LocalTranscriptionRefusal(Models.ActiveModelId) is { } refused) throw new ManagedPolicyDeniedException("transcription", refused);
    }

    private void DenyRegistrySelectionIfRefused(string selectionId)
    {
        if (PluginRuntime.TranscriptionRefusal(selectionId) is { } refused) throw new ManagedPolicyDeniedException("transcription", refused);
    }

    // The complete pair, judged after a load and before the selection is saved.
    private void DenySelectionIfRefused(string providerId, string modelId)
    {
        if (SelectionRefusal(providerId, modelId) is { } refused) throw new ManagedPolicyDeniedException("transcription", refused);
    }

    private void DenyProviderIfRefused(DictationProviderOption provider)
    {
        if (provider.Id == "local") DenyLocalTranscriptionIfRefused();
        else DenyRegistrySelectionIfRefused(RegistrySelectionId(provider.Id));
    }

    // A spoken input records for the engine chosen at its start, local or from the registry. Once the policy refuses
    // that engine, the input ends at once as a refusal instead of recording until it stops by itself.
    private void CancelRefusedSpeechInput()
    {
        if (_speechInputActive && TranscriptionPolicyRefusal() is not null) RequestCancel();
    }

    /// <summary>Why policy refuses downloading models or runtime assets, or null.</summary>
    internal static string? ModelDownloadRefusal() => ProviderPolicy.ModelDownloadRefusal();

    /// <summary>
    /// Re-applies the package policy to the plugin runtime and the local engine after a policy change. Waits for a
    /// dictation that is being transcribed; its audio path refuses a newly refused provider on its own meanwhile. A
    /// microphone that still records does not hold this up: its recording is judged when it ends.
    /// </summary>
    internal async Task ApplyPolicyChangeAsync()
    {
        if (_disposed) return;
        try
        {
            // Work already inside a refused local engine is cancelled first, before any registry unload is awaited;
            // the gate is then taken once the cancelled operation has let go of it. The full transcription rule
            // applies, so a provider allowlist that excludes the local engine cancels as well.
            if (Models.Enabled && !UsesRegistryProvider && TranscriptionPolicyRefusal() is { } refused)
            {
                if (_audio.IsRecording || _fileBusy || _speechInputActive || _phase == DictationPhase.Processing) RequestCancel(refused);
                _training?.CancelDecode();
                _recordingRefusal = refused;
                _recordingCancellation?.Cancel();
                StopLivePart();
            }
            // Refused dictionary boosting ends alone: a dictation or file that runs now keeps its text without it.
            Task boostingEnds = Task.CompletedTask;
            if (CtcVocabulary.Enabled && !CtcAllowed)
            {
                _training?.CancelDecode();
                boostingEnds = CtcVocabulary.SetEnabledAsync(false);
            }
            CancelRefusedSpeechInput();
            // A refused local package stops downloading model data at once, before any unload is awaited.
            if (Models.Enabled && ProviderPolicy.PluginRefusal(LocalTranscriptionPlugin.PluginId) is not null) Models.CancelDownload();
            // Downloads that passed their check before the policy turned them off stop here; the runtime cancels its
            // own downloads in its pass.
            Models.ApplyDownloadRule();
            if (ModelDownloadRefusal() is not null)
            {
                ModelDownloadsRefused?.Invoke();
                await LocalLlmDownload.CancelAndDrainAsync();
                await CtcVocabulary.StopRefusedDownloadAsync();
            }
            // An installation in progress that the policy refuses now is cancelled, hook included.
            Packages.Store.ReapplyPolicy();
            await PluginRuntime.ReapplyPolicyAsync();
            if (!WinUIManagedPolicy.AutomaticOnlineChecksAllowed) await PluginRuntime.StopAutomaticModelRefreshAsync();
            await boostingEnds;
            // The registry may have unloaded the input's package only now; the input holds the gate until it ends.
            CancelRefusedSpeechInput();
            await _gate.WaitAsync();
            try
            {
                // The local engine is judged only once its package exists; an absent package has nothing to refuse.
                if (_disposed || !Packages.Store.IsInstalled(LocalTranscriptionPlugin.PluginId)) return;
                var previousError = LocalPluginError;
                if (Models.Enabled && ProviderPolicy.PluginRefusal(LocalTranscriptionPlugin.PluginId) is not null) await _livePreview.StopAsync();
                var changed = await Models.ReapplyPolicyAsync();
                if (_disposed) return;
                if (!changed)
                {
                    // The dependency follows its own allowlist entry even when the engine's state did not change.
                    if (CtcVocabulary.Enabled != (Models.Enabled && CtcAllowed))
                    {
                        var dependencyError = await CtcVocabulary.SetEnabledAsync(Models.Enabled && CtcAllowed);
                        LocalPluginError = Models.Error ?? dependencyError ?? LocalPluginError;
                    }
                    // A refusal that cleared without a state change must not linger: the current errors apply.
                    else LocalPluginError = Models.Error ?? CtcVocabulary.Error;
                    if (LocalPluginError != previousError) Changed?.Invoke();
                    return;
                }
                var vocabularyError = await CtcVocabulary.SetEnabledAsync(Models.Enabled && CtcAllowed);
                LocalPluginError = Models.Error ?? vocabularyError;
                // Every place that ends a recording must still see that one runs.
                if (IsRecording) Changed?.Invoke();
                else SetStatus(Models.Enabled
                    ? IsReady ? ModelReadyStatus() : Models.Error ?? Loc.T("Download a model in plugin settings, then select it under All models.")
                    : Models.Error ?? Loc.T("Local transcription plugin disabled"), DictationPhase.Idle);
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("policy.plugins.reapply-failed", ex); }
    }
}
