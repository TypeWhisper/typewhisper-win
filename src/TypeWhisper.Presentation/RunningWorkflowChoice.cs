using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>What is settled once a recording runs. A workflow that needs any of it differently cannot take over.</summary>
public sealed record RunningRecording
{
    /// <summary>The task the recording is transcribed with.</summary>
    public required TranscriptionTask Task { get; init; }
    /// <summary>The task of a workflow that does not choose one.</summary>
    public required TranscriptionTask InheritedTask { get; init; }
    /// <summary>The spoken language of the recording, or auto.</summary>
    public required string Language { get; init; }
    /// <summary>Whether the recording has the language of a workflow that does not choose one.</summary>
    public required bool InheritsLanguage { get; init; }
    /// <summary>Whether several languages are given to the model as hints.</summary>
    public bool HasLanguageHints { get; init; }
    /// <summary>The provider-qualified transcription model of the recording.</summary>
    public required string Model { get; init; }
    /// <summary>Whether a workflow that does not choose a model would use another one.</summary>
    public bool ModelFromWorkflow { get; init; }
    /// <summary>Whether the paste is locked to a field that was not looked up, because the text goes to another app.</summary>
    public bool WithoutField { get; init; }
}

/// <summary>
/// The workflow of a running recording and the ones the user can choose instead. The choice ends with the recording.
/// Used on the UI thread only.
/// </summary>
public sealed class RunningWorkflowChoice
{
    private AutomaticWorkflowSnapshot? _start;
    private Func<Workflow, bool> _ready = _ => false;

    /// <summary>The workflows that can take over, without the one the recording started with.</summary>
    public IReadOnlyList<Workflow> Workflows { get; private set; } = [];

    /// <summary>The chosen workflow, or null while the rule from the start applies.</summary>
    public string? ChosenId { get; private set; }

    /// <summary>The name of the workflow the recording started with, or null for none.</summary>
    public string? StartName => _start?.Name;

    /// <summary>Starts the choice once a recording is set up.</summary>
    /// <param name="start">The workflow of the start, or null for none.</param>
    /// <param name="workflows">Every stored workflow, with its default provider applied.</param>
    /// <param name="recording">What the start settled.</param>
    /// <param name="ready">Whether the model, action and memory a workflow needs are there. It is asked again for a choice.</param>
    public void Offer(AutomaticWorkflowSnapshot? start, IEnumerable<Workflow> workflows, RunningRecording recording, Func<Workflow, bool> ready)
    {
        // First without any, so a list that cannot be read leaves none of the previous recording.
        (_start, _ready, ChosenId, Workflows) = (start, ready, null, []);
        Workflows = workflows.Where(workflow => workflow.Id != start?.Id && Fits(workflow, recording) && ready(workflow)).ToArray();
    }

    /// <summary>
    /// The workflow that handles the text from now on. False when it cannot take over; the previous one then stays.
    /// </summary>
    /// <param name="id">The workflow, or null for the rule from the start.</param>
    /// <param name="chosen">The workflow to use; null for none.</param>
    public bool TryChoose(string? id, out AutomaticWorkflowSnapshot? chosen)
    {
        chosen = _start;
        if (id is not null)
        {
            if (Workflows.FirstOrDefault(item => item.Id == id) is not { } workflow || !_ready(workflow)) return false;
            chosen = AutomaticWorkflowSnapshot.ForApi(AsManual(workflow));
        }
        ChosenId = id;
        return true;
    }

    /// <summary>Forgets the recording.</summary>
    public void End() => (_start, _ready, ChosenId, Workflows) = (null, _ => false, null, []);

    /// <summary>Whether a workflow would record the same way, so it can handle the text of a recording that already runs.</summary>
    public static bool Fits(Workflow workflow, RunningRecording recording)
    {
        if (!workflow.IsEnabled || workflow.Trigger is { Kind: WorkflowTriggerKind.Hotkey, HotkeyBehavior: WorkflowHotkeyBehavior.ProcessSelectedText }) return false;
        // What starts a workflow plays no part here, because the user chooses it.
        if (AutomaticWorkflowSnapshot.UnsupportedReason(AsManual(workflow)) is not null) return false;
        var behavior = workflow.Behavior;
        var task = behavior.SelectedTask switch
        {
            "transcribe" => TranscriptionTask.Transcribe,
            "translate" => TranscriptionTask.Translate,
            _ => recording.InheritedTask
        };
        var language = WorkflowSpokenLanguage.Inherits(behavior.InputLanguage) ? recording.InheritsLanguage
            : !recording.HasLanguageHints && string.Equals(behavior.InputLanguage, recording.Language, StringComparison.OrdinalIgnoreCase);
        var model = string.IsNullOrWhiteSpace(behavior.TranscriptionModelOverride) ? !recording.ModelFromWorkflow
            : behavior.TranscriptionModelOverride == recording.Model;
        // A plugin action needs no field either.
        var field = !recording.WithoutField || !string.IsNullOrWhiteSpace(workflow.Output.TargetActionPluginId) || WorkflowTargetApp.Of(workflow) is not null;
        return task == recording.Task && language && model && field;
    }

    private static Workflow AsManual(Workflow workflow) => workflow with { Trigger = WorkflowTrigger.Manual() };
}
