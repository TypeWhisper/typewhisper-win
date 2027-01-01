using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    private string _languageAtStart = "auto";
    // Several languages for a model that accepts them; _languageAtStart is then "auto".
    private IReadOnlyList<string> _hintsAtStart = [];
    private AutomaticWorkflowSnapshot? _workflowAtStart;
    private string? _targetHostAtStart;
    /// <summary>The workflow that handles the text of the running dictation, or null for none.</summary>
    internal string? WorkflowNameAtStart => _workflowAtStart?.Name;
    private readonly RunningWorkflowChoice _workflowChoice = new();
    /// <summary>The workflows that can take over the running dictation; empty while it starts and once it ends.</summary>
    internal RunningWorkflowChoice WorkflowChoice => _workflowChoice;
    // Policy can fix the pair for every workflow or supply the default for a profile that has not saved one.
    // Created on first use: the policy pairs resolve provider IDs through this session's registry.
    private WorkflowLlmDefaults? _workflowDefaults;
    internal WorkflowLlmDefaults WorkflowDefaults => _workflowDefaults ??= new(WinUIProfile.DataPath("workflow-llm-default.json"),
        EnforcedLlmSelection, RecommendedLlmSelection, () => ProviderPolicy.LlmSelectionBlocked);
    // Active tabs reported by a TypeWhisper browser extension through PUT /v1/browser/context; memory only.
    internal BrowserExtensionContextStore BrowserContext { get; } = new(ForegroundProcess, Environment.ProcessId);

    // Called once on the UI thread after the original target process has been captured,
    // before microphone capture only when the matched rule decides whether recording can run.
    private async Task CaptureWorkflowAtStartAsync()
    {
        _targetHostAtStart = null;
        _workflowChoice.End();
        try
        {
            var workflows = new ManualWorkflowStore(WinUIProfile.DataPath("workflows.json")).Read();
            if (workflows.Any(workflow => workflow.IsEnabled && workflow.Trigger.HasWebsiteBindings &&
                workflow.Trigger.Kind is TypeWhisper.Core.Models.WorkflowTriggerKind.App or TypeWhisper.Core.Models.WorkflowTriggerKind.Website))
                _targetHostAtStart = await BrowserContext.CaptureHostAsync((int)_targetProcessId, _targetApp,
                    () => WindowsBrowserTargetReader.CaptureAsync(_target, (int)_targetProcessId, _targetApp, _operationCancellation.Token));
            _operationCancellation.Token.ThrowIfCancellationRequested();
            // A translation the plugin that took the dictation over asks for joins as the lowest-ranked App rule.
            BeginDictationTarget();
            var candidates = workflows.AsEnumerable();
            if (await DictationTargetPlanAsync() is { } plan && TargetTranslationWorkflow(plan) is { } translation)
            {
                // Without a ready LLM the message goes out as dictated: a failed translation would open review over the app.
                var ready = TranslationLlmReady(translation);
                AppDiagnostics.Write($"dictation.target.translation ready={ready}");
                if (ready) candidates = workflows.Append(translation);
            }
            _operationCancellation.Token.ThrowIfCancellationRequested();
            _workflowAtStart = AutomaticWorkflowSnapshot.Select(candidates, _targetApp, _targetHostAtStart, WorkflowDefaults.Resolve);
        }
        catch (OperationCanceledException) when (_operationCancellation.Token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("workflow.catalog.failed", ex);
            _workflowAtStart = AutomaticWorkflowSnapshot.Unavailable();
        }
    }

    // Called once the recording is set up, when its task, language, model and field are settled.
    private void OfferWorkflows()
    {
        _workflowChoice.End();
        if (_setupOutputAtStart is not null) return;
        try
        {
            var inherited = InheritedLanguage();
            _workflowChoice.Offer(_workflowAtStart, new ManualWorkflowStore(WinUIProfile.DataPath("workflows.json")).Read().Select(WorkflowDefaults.Resolve), new()
            {
                Task = _taskAtStart, InheritedTask = TranscriptionTaskPreferences.Current,
                Language = _languageAtStart, HasLanguageHints = _hintsAtStart.Count > 0,
                InheritsLanguage = _languageAtStart == inherited.Language && _hintsAtStart.SequenceEqual(inherited.Hints),
                Model = _providerId + ":" + ActiveModelId, ModelFromWorkflow = _workflowModelOverride is not null,
                // The start page of TypeWhisper takes the text without a field.
                WithoutField = TargetAppAtStart is not null && !StaysInTypeWhisper && _outputAtStart.LockPasteToFocusedField
            }, CanRunWorkflow);
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("workflow.choice.failed", ex); }
    }

    private bool CanRunWorkflow(Workflow workflow)
    {
        var (behavior, output) = (workflow.Behavior, workflow.Output);
        if (!string.IsNullOrWhiteSpace(output.TargetActionPluginId) && FindWorkflowAction(output.TargetActionPluginId) is null
            || !string.IsNullOrWhiteSpace(behavior.MemoryPluginId) && FindWorkflowMemory(behavior.MemoryPluginId) is null) return false;
        try { return workflow.Template == WorkflowTemplate.Dictation || LlmAvailableForWorkflow(behavior.ProviderOverride ?? "", behavior.ModelOverride ?? ""); }
        catch (ManagedPolicyDeniedException) { return false; }
    }

    /// <summary>
    /// Hands the text of the running dictation to another workflow, or with null back to the rule from its start.
    /// A start or stop holds the gate, so a stopped recording keeps the workflow it ended with.
    /// </summary>
    internal bool ChooseWorkflow(string? id)
    {
        if (_disposed || !_audio.IsRecording || _stopPending || _earlyStopSamples is not null || _gate.CurrentCount == 0) return false;
        AutomaticWorkflowSnapshot? chosen;
        try { if (!_workflowChoice.TryChoose(id, out chosen)) return false; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("workflow.choice.failed", ex); return false; }
        _workflowAtStart = chosen;
        _workflowActionAtStart = FindWorkflowAction(chosen?.TargetActionPluginId);
        _workflowMemoryAtStart = FindWorkflowMemory(chosen?.MemoryPluginId);
        _submit.Resolve(AutoEnterModeAtStart == WorkflowAutoEnterMode.DuringDictation);
        AppDiagnostics.Write($"dictation.workflow-chosen automatic={id is null} submit={_submit.Arming}");
        Changed?.Invoke();
        return true;
    }

    // An unreadable catalog also yields no rule after capture, so the global task applies.
    private bool AutomaticRuleDecidesTask(TranscriptionTask globalTask)
    {
        if (SupportsTranslation) return false;
        try { return WorkflowTranscriptionTask.AutomaticRuleDecidesTask(new ManualWorkflowStore(WinUIProfile.DataPath("workflows.json")).Read(), globalTask, false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private static BrowserForegroundProcess? ForegroundProcess()
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == IntPtr.Zero) return null;
        NativeMethods.GetWindowThreadProcessId(window, out var processId);
        if (processId == 0) return null;
        try { using var process = System.Diagnostics.Process.GetProcessById((int)processId); return new((int)processId, process.ProcessName); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return null; }
    }

    private static string TargetProcessName(uint processId)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById((int)processId); return process.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Loc.Mark("Target app"); }
    }

    // Reports a configuration failure without treating it as cancellation:
    // a previously canceled recording may still own the operation token.
    private bool RejectTask(string? selectedTask, TranscriptionTask globalTask, Action<string, bool>? rejected)
    {
        try
        {
            _taskAtStart = WorkflowTranscriptionTask.Resolve(selectedTask, globalTask, SupportsTranslation);
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            rejected?.Invoke(ex.Message, false);
            SetStatus(ex.Message, DictationPhase.Error);
            return true;
        }
    }

    // Rejects an explicitly requested language the active model cannot use before microphone capture.
    private bool RejectLanguage(string? language, Action<string, bool>? rejected)
    {
        try
        {
            WorkflowSpokenLanguage.Resolve(language, Language, LanguageChoices, DetectsLanguage);
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            rejected?.Invoke(ex.Message, false);
            SetStatus(ex.Message, DictationPhase.Error);
            return true;
        }
    }

    private Func<string, CancellationToken, Task<string>>? WorkflowProcessor(string? configuredLanguage, string? detectedLanguage,
        WorkflowLlmUsage? usage = null)
    {
        var snapshot = _workflowAtStart;
        var memory = _workflowMemoryAtStart;
        if (snapshot is null) return null;
        Task<string> Process(string provider, string prompt, string text, string model, CancellationToken ct) =>
            ProcessLlmAsync(provider, prompt, text, model, ct, WorkflowTimeLimit.For(snapshot.OnlyTidiesUp, text));
        return (text, ct) => snapshot.ProcessAsync(text, configuredLanguage, detectedLanguage,
            LlmAvailableForWorkflow, usage is null ? Process : usage.Wrap(Process), ct,
            (id, query, token) => RecallMemoryAsync(memory, id, query, token));
    }

    // Display names for History, resolved when the LLM runs so a later uninstall does not change the entry.
    private (string Provider, string Model) LlmDisplayNames(string selectionId, string model)
    {
        var provider = LlmProviders.FirstOrDefault(item => item.SelectionId == selectionId);
        return (provider?.Name ?? selectionId, provider?.Models.FirstOrDefault(item => item.Id == model)?.DisplayName ?? model);
    }

    // Whether a workflow's LLM is ready. One the policy refuses, or whose package the policy unloaded, reports the
    // reason instead of reading as merely unavailable.
    private bool LlmAvailableForWorkflow(string provider, string model)
    {
        // A provider the organization turned off can still be listed as ready.
        if ((PluginRuntime.LlmRefusal(provider, model) ?? PluginRuntime.SelectionPackageRefusal(provider)) is { } refused)
            throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("llm", refused);
        return LlmProviders.Any(item => item.SelectionId == provider && item.Ready && item.Models.Any(candidate => candidate.Id == model));
    }
}
