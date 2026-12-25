using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    // Restores the selected transcription model after a workflow recording; owned by the dictation gate.
    private IAsyncDisposable? _workflowModelOverride;
    // The languages selected in Dictation before a workflow model replaced the provider.
    private IReadOnlyList<string> _languagesBeforeWorkflowModel = [];

    // Whether the start has to load a workflow model other than the loaded one.
    private bool SwitchesWorkflowModel(string? model) =>
        !string.IsNullOrWhiteSpace(model) && !(IsReady && model == _providerId + ":" + ActiveModelId);

    // Like any loading model, a workflow model must not cost the first words: the microphone opens
    // before the load and the start adopts that capture. Without it, the overlay shows the load.
    private bool BeginWorkflowModelCapture(TypeWhisper.Presentation.AutomaticWorkflowSnapshot workflow)
    {
        SetStatus(Loc.T("Loading the workflow's transcription model…"), DictationPhase.LoadingModel);
        if (BeginEarlyCapture(workflow)) return true;
        _showModelLoadingForDictation = true;
        Changed?.Invoke();
        return false;
    }

    // Loads a dictation workflow's transcription model without saving it as the selection.
    private async Task<bool> RejectWorkflowModelAsync(string? model, Action<string, bool>? rejected)
    {
        _languagesBeforeWorkflowModel = [];
        if (string.IsNullOrWhiteSpace(model)) return false;
        var languages = SelectedLanguages;
        try
        {
            _workflowModelOverride = await BeginApiModelOverrideAsync(null, model, awaitDownload: false, CancellationToken.None);
            if (_workflowModelOverride is not null) _languagesBeforeWorkflowModel = languages;
            AppDiagnostics.Write($"dictation.workflow-model engine={ActiveEngineId} model={ActiveModelId} switched={_workflowModelOverride is not null}");
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("dictation.workflow-model.failed " + ex.GetType().Name);
            // A model of a package the policy unloaded reads as missing; the policy reason is reported instead.
            if (model.IndexOf(':') is > 0 and var separator
                && (model[..separator] == "local" ? LocalTranscriptionRefusal()
                    : PluginRuntime.SelectionPackageRefusal(RegistrySelectionId(model[..separator]))) is { } refusedByPolicy)
            {
                rejected?.Invoke(refusedByPolicy, true);
                SetStatus(refusedByPolicy);
                return true;
            }
            var message = Loc.T("This workflow's transcription model could not be loaded. Download or set it up under Speech recognition, or choose another model in the workflow.");
            rejected?.Invoke(message, false);
            SetStatus(message, DictationPhase.Error);
            return true;
        }
    }

    // "Use global setting" keeps the languages selected in Dictation that the workflow model accepts,
    // and without any the model's own setting.
    private SpokenLanguageRequest InheritedLanguage()
    {
        // For a model that takes no language, the choice is for text processing, where several languages say nothing.
        if (_languagesBeforeWorkflowModel.Count > 1 && SupportedLanguages.Count == 0 && !AcceptsLanguageHints) return LanguageRequest;
        var inherited = SpokenLanguageSelection.Resolve(_languagesBeforeWorkflowModel, LanguageChoices, AcceptsLanguageHints);
        return inherited == SpokenLanguageRequest.Automatic ? LanguageRequest : inherited;
    }

    // A capture that ended outside the start and stop paths, such as a lost microphone, still restores the model and
    // then applies a selection the recording held back.
    private async Task RestoreAfterCaptureLossAsync()
    {
        if (_workflowModelOverride is not null)
        {
            await _gate.WaitAsync();
            try { if (!_disposed && !_audio.IsRecording) await RestoreWorkflowModelAsync(); }
            finally { _gate.Release(); }
        }
        ApplySelectionDeferredByRecording();
    }

    // Runs once the recording has finished or failed to start, before the gate admits the next dictation.
    private async Task RestoreWorkflowModelAsync()
    {
        if (Interlocked.Exchange(ref _workflowModelOverride, null) is not { } scope) return;
        try { await scope.DisposeAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("dictation.workflow-model.restore-failed " + ex.GetType().Name);
            SetStatus(Loc.T("Your selected transcription model could not be restored after the workflow. Select it again under Speech recognition."), DictationPhase.Error);
        }
    }
}
