using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What the user can do about a workflow that did not change the text of a dictation.</summary>
/// <param name="WorkflowId">The workflow, or null when the workflows could not be read.</param>
/// <param name="CanChooseModel">Whether choosing a language model can help and is allowed here.</param>
/// <param name="Target">The window that can still take the dictated text, or null when it has no such place.</param>
internal sealed record WorkflowHelp(string? WorkflowId, bool CanChooseModel, PasteTarget? Target = null);

internal sealed partial class LocalDictationSession
{
    private readonly TidyUpNotices _tidyUpNotices = new();
    /// <summary>Raised on the UI thread when a text went out without the tidying up its workflow is for, at most once per reason.</summary>
    internal event Action<string, WorkflowHelp>? TidyUpSkipped;
    // Before the plugins have started, every model would seem to be missing.
    private bool _pluginsStarted;

    private void LogWorkflowProblem(WorkflowProblem problem, Exception error) => AppDiagnostics.Write(
        $"workflow.failed reason={problem.Reason} kind={_workflowAtStart?.Template?.ToString() ?? "unknown"}", error is WorkflowProblemException ? error.InnerException : error);

    /// <summary>
    /// What keeps a workflow from using a language model, or null when nothing does, when it needs none, and while the
    /// answer can still change by itself because the plugins start or a model loads.
    /// </summary>
    internal WorkflowProblem? ModelProblem(WorkflowTemplate template, string? provider, string? model)
    {
        if (template == WorkflowTemplate.Dictation || !_pluginsStarted) return null;
        WorkflowLlmSelection? chosen;
        try { chosen = WorkflowDefaults.Effective(provider, model); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { chosen = null; }
        if (!WorkflowProblem.NamesModel(chosen?.Provider, chosen?.Model)) return new(WorkflowProblemKind.NoModel);
        try { return LlmAvailableForWorkflow(chosen!.Provider, chosen.Model) || LocalLlmLoad is { Loading: true } ? null : new(WorkflowProblemKind.ModelUnavailable); }
        catch (ManagedPolicyDeniedException ex) { return WorkflowProblem.From(ex); }
    }

    /// <summary>Whether the organization leaves a language model to choose, so that no button leads to a page where nothing can be done.</summary>
    internal bool CanChooseTextModel
    {
        get
        {
            if (WorkflowDefaults.Managed) return false;
            var policy = ProviderPolicy;
            return LlmProviders.Any(provider => PluginRuntime.LlmRefusal(provider.SelectionId) is null
                    && (!provider.ManagesLocalModels || provider.Models.Count + provider.LoadableModels.Count > 0 || ModelDownloadRefusal() is null))
                // Another provider can still be installed.
                || policy.PluginDownloadRefusal() is null && policy.AllowedPlugins is not { Count: 0 } && policy.AllowedLlmProviders is not { Count: 0 };
        }
    }

    // The window the dictation started in can still take the text, unless the text was meant for another place.
    private WorkflowHelp HelpWith(WorkflowProblem problem) => new(_workflowAtStart?.Id,
        problem.Kind != WorkflowProblemKind.Settings && CanChooseTextModel,
        PageOutput is null && TargetAppAtStart is null && _targetPlugin is null && _target != IntPtr.Zero && _targetProcessId != 0 ? new(_target, _targetProcessId) : null);
}
