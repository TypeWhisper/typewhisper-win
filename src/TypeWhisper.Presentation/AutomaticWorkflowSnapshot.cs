using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>An immutable, explicitly supported automatic workflow selected at dictation start.</summary>
public sealed class AutomaticWorkflowSnapshot
{
    private readonly Workflow? _workflow;
    private AutomaticWorkflowSnapshot(Workflow? workflow, string? error)
    {
        // Keep no caller-owned collections. Only supported scalar prompt settings are copied.
        _workflow = workflow is null ? null : new Workflow
        {
            Id = workflow.Id, Name = workflow.Name, Template = workflow.Template, Trigger = WorkflowTrigger.Manual(),
            Output = workflow.Output with { },
            Behavior = new()
            {
                MemoryPluginId = workflow.Behavior.MemoryPluginId, ProviderOverride = workflow.Behavior.ProviderOverride, ModelOverride = workflow.Behavior.ModelOverride,
                FineTuning = workflow.Behavior.FineTuning, TranslationTarget = workflow.Behavior.TranslationTarget,
                SelectedTask = workflow.Behavior.SelectedTask, InputLanguage = workflow.Behavior.InputLanguage,
                TranscriptionModelOverride = workflow.Behavior.TranscriptionModelOverride
            }
        };
        Error = error;
    }

    /// <summary>The selected workflow identifier, or null for a catalog loading failure.</summary>
    public string? Id => _workflow?.Id;
    /// <summary>The selected workflow name.</summary>
    public string? Name => _workflow?.Name;
    /// <summary>The explicitly selected action destination.</summary>
    public string? TargetActionPluginId => _workflow?.Output.TargetActionPluginId;
    /// <summary>The explicitly selected memory source.</summary>
    public string? MemoryPluginId => _workflow?.Behavior.MemoryPluginId;
    /// <summary>The native transcription task for this recording; null inherits the global preference.</summary>
    public string? SelectedTask => _workflow?.Behavior.SelectedTask;
    /// <summary>The spoken language for this recording; null inherits the global preference.</summary>
    public string? InputLanguage => _workflow?.Behavior.InputLanguage;
    /// <summary>The provider-qualified transcription model for this recording; null uses the selected model.</summary>
    public string? TranscriptionModel => _workflow?.Behavior.TranscriptionModelOverride is { } model && !string.IsNullOrWhiteSpace(model) ? model : null;
    /// <summary>When Enter follows insertion. A plugin action receives the text instead, so it never submits.</summary>
    public WorkflowAutoEnterMode AutoEnterMode => _workflow is { } workflow && Error is null && string.IsNullOrWhiteSpace(workflow.Output.TargetActionPluginId)
        ? workflow.Output.AutoEnterMode : WorkflowAutoEnterMode.Never;
    /// <summary>Whether the automatic Enter also follows a paste whose text field could not be confirmed.</summary>
    public bool SubmitWithoutFieldCheck => AutoEnterMode is WorkflowAutoEnterMode.Always or WorkflowAutoEnterMode.SpokenCommand
        && _workflow!.Output.SubmitWithoutFieldCheck;
    /// <summary>The app that receives the text instead of the window the dictation started in; null inserts there.</summary>
    public string? TargetApp => _workflow is { } workflow && Error is null ? WorkflowTargetApp.Of(workflow) : null;
    /// <summary>What the workflow does, or null when the workflows could not be read.</summary>
    public WorkflowTemplate? Template => _workflow?.Template;
    /// <summary>
    /// Whether the workflow only tidies up the text and inserts it. Its result without a language model is then the
    /// dictated text, which any other workflow would pass off as a translation, a summary or the input of an action.
    /// </summary>
    public bool OnlyTidiesUp => _workflow is { Template: WorkflowTemplate.CleanedText } workflow && Error is null
        && string.IsNullOrWhiteSpace(workflow.Output.TargetActionPluginId);
    /// <summary>Whether the workflow translates, so its output can be in another language than the dictation.</summary>
    public bool Translates => _workflow?.Template == WorkflowTemplate.Translation;
    /// <summary>A recoverable configuration error that prevents automatic insertion.</summary>
    public string? Error { get; }

    /// <summary>Creates a review-only result when the catalog cannot be read safely.</summary>
    public static AutomaticWorkflowSnapshot Unavailable() => new(null, Loc.T("Workflows could not be loaded. Review your transcript; nothing was pasted."));

    /// <summary>Keeps a recording for review when its matched automatic rule cannot run with the active model.</summary>
    public static AutomaticWorkflowSnapshot Rejected(string error) => new(null, error);

    /// <summary>Captures an explicit shortcut independently of app and global matching.</summary>
    public static AutomaticWorkflowSnapshot ForDictationShortcut(Workflow workflow)
    {
        if (!workflow.IsEnabled || !ManualWorkflowStore.IsDictationShortcut(workflow))
            throw new InvalidOperationException(Loc.T("This dictation workflow is disabled or unsupported."));
        return new(workflow, null);
    }

    /// <summary>Captures an explicitly requested API workflow after validating its supported semantics.</summary>
    public static AutomaticWorkflowSnapshot ForApi(Workflow workflow)
    {
        if (!workflow.IsEnabled) throw new InvalidOperationException(Loc.T("This workflow is disabled."));
        var error = UnsupportedReason(workflow);
        if (error is not null) throw new InvalidOperationException(error);
        return new(workflow, null);
    }

    /// <summary>Selects App, Website and Global rules using a one-time browser hostname; manual and hotkey rules remain separate.</summary>
    public static AutomaticWorkflowSnapshot? Select(IEnumerable<Workflow> workflows, string? processName, string? browserHost = null,
        Func<Workflow, Workflow>? resolve = null)
    {
        var match = WorkflowService.MatchSnapshot(workflows.Where(w =>
            w.Trigger.Kind is WorkflowTriggerKind.App or WorkflowTriggerKind.Website or WorkflowTriggerKind.Global)
            .Select(workflow => workflow with { Trigger = workflow.Trigger with
            { WebsitePatterns = workflow.Trigger.WebsitePatterns.Select(pattern => BrowserWorkflowContext.NormalizePattern(pattern) ?? pattern).ToArray() } }),
            processName, BrowserWorkflowContext.NormalizeHost(browserHost));
        if (match is null) return null;
        var selected = resolve?.Invoke(match.Workflow) ?? match.Workflow;
        return new(selected, UnsupportedReason(selected));
    }

    /// <summary>Reports semantics that this automatic dictation integration cannot execute.</summary>
    public static string? UnsupportedReason(Workflow workflow)
    {
        var behavior = workflow.Behavior;
        var output = workflow.Output;
        if ((workflow.Trigger.Kind == WorkflowTriggerKind.Global && (workflow.Trigger.HasAppBindings || workflow.Trigger.HasWebsiteBindings))
            || !Enum.IsDefined(workflow.Template) || !Enum.IsDefined(workflow.Trigger.ContextMatchMode)
            || workflow.Trigger.WebsitePatterns.Any(pattern => BrowserWorkflowContext.NormalizePattern(pattern) is null)
            || workflow.Trigger.Hotkeys.Count != 0
            || behavior.Settings.Count != 0 || !WorkflowSpokenLanguage.IsSupported(behavior.InputLanguage)
            || behavior.InputLanguageHints.Count != 0 || !WorkflowTranscriptionTask.IsSupported(behavior.SelectedTask)
            || behavior.WhisperModeOverride is not null || !SupportsTranscriptionModel(workflow)
            || !string.IsNullOrWhiteSpace(output.Format) || !WorkflowAutoEnterModes.IsKnown(output.AutoEnterModeRaw)
            || !string.IsNullOrWhiteSpace(output.NumberNormalizationModeRaw)
            || (output.TargetAppProcessName is not null && (!WorkflowTargetApp.IsValid(output.TargetAppProcessName)
                || !string.IsNullOrWhiteSpace(output.TargetActionPluginId))))
            return Loc.T("The selected workflow has unsupported trigger, recording or output settings. Review your transcript; nothing was pasted.");
        if (workflow.Template == WorkflowTemplate.Custom && string.IsNullOrWhiteSpace(behavior.FineTuning))
            return Loc.T("The selected custom workflow requires instructions. Review your transcript; nothing was pasted.");
        return null;
    }

    /// <summary>Whether a matching App, Website or Global rule could submit with Enter during dictation. An unsupported
    /// rule only opens review, so it never takes Enter.</summary>
    public static bool MaySubmitDuringDictation(IEnumerable<Workflow> workflows) => workflows.Any(workflow => workflow.IsEnabled
        && workflow.Trigger.Kind is WorkflowTriggerKind.App or WorkflowTriggerKind.Website or WorkflowTriggerKind.Global
        && workflow.Output.AutoEnterMode == WorkflowAutoEnterMode.DuringDictation && string.IsNullOrWhiteSpace(workflow.Output.TargetActionPluginId)
        && UnsupportedReason(workflow) is null);

    // Only dictation shortcuts and API starts know their workflow before capture, when the model can still change.
    private static bool SupportsTranscriptionModel(Workflow workflow) => string.IsNullOrWhiteSpace(workflow.Behavior.TranscriptionModelOverride)
        || workflow.Template == WorkflowTemplate.Dictation && workflow.Trigger.Kind is WorkflowTriggerKind.Hotkey or WorkflowTriggerKind.Manual
            && workflow.Behavior.TranscriptionModelOverride.Length <= 256 && workflow.Behavior.TranscriptionModelOverride.Contains(':');

    /// <summary>Runs the exact provider and model with the Core prompt, rejecting late canceled or empty results.</summary>
    public async Task<string> ProcessAsync(string text, string? configuredLanguage, string? detectedLanguage,
        Func<string, string, bool> available,
        Func<string, string, string, string, CancellationToken, Task<string>> process,
        CancellationToken ct,
        Func<string, string, CancellationToken, Task<IReadOnlyList<string>>>? recall = null)
    {
        ct.ThrowIfCancellationRequested();
        if (Error is not null) throw new WorkflowProblemException(WorkflowProblemKind.Settings, Error);
        var workflow = _workflow!;
        if (workflow.Template == WorkflowTemplate.Dictation) return text;
        var provider = workflow.Behavior.ProviderOverride;
        var model = workflow.Behavior.ModelOverride;
        if (!WorkflowProblem.NamesModel(provider, model)) throw new WorkflowProblemException(WorkflowProblemKind.NoModel);
        if (!available(provider!, model!)) throw new WorkflowProblemException(WorkflowProblemKind.ModelUnavailable);
        var prompt = workflow.SystemPrompt(detectedLanguage: detectedLanguage, configuredLanguage: configuredLanguage);
        if (string.IsNullOrWhiteSpace(prompt)) throw new WorkflowProblemException(WorkflowProblemKind.Settings, Loc.T("The workflow has no instructions."));
        var context = await WorkflowMemoryContext.PrepareAsync(workflow.Behavior.MemoryPluginId, prompt, text, recall, ct);
        var result = await process(provider!, context.Prompt, context.Input, model!, ct);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(result)) throw new WorkflowProblemException(WorkflowProblemKind.Failed, Loc.T("The workflow returned no text."));
        return result;
    }
}
