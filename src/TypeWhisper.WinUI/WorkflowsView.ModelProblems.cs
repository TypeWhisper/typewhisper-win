using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// A workflow without a language model says so, leads to one, and is not switched on without it.
public sealed partial class WorkflowsView
{
    /// <summary>Raised when the model that all workflows share is to be chosen.</summary>
    internal event Action? ModelRequested;
    /// <summary>Raised with the name of a workflow that is on now because its model is there.</summary>
    internal event Action<string>? SwitchedOn;
    // The workflow the user wanted to switch on, until its model is there.
    private string? _waitsForModel;
    private bool _modelRefreshQueued;

    private WorkflowProblem? ModelProblem(WorkflowDraft workflow) => _session?.ModelProblem(workflow.Template, workflow.ProviderId, workflow.ModelId);

    private static bool IsInherited(WorkflowDraft workflow) => workflow.ProviderId == WorkflowLlmDefaults.Inherit;

    private string ModelProblemText(WorkflowDraft workflow) => ModelProblem(workflow) switch
    {
        null => "",
        { Kind: WorkflowProblemKind.NoModel } => Loc.T("Needs a language model"),
        { Kind: WorkflowProblemKind.Refused, Message: var refusal } => refusal,
        { Message: var reason } => Loc.T("Needs a language model") + ". " + reason
    };

    private void ShowModelProblem(Grid content, WorkflowDraft workflow, string problem)
    {
        if (content.FindName("RowModelProblem") is not TextBlock text || content.FindName("RowChooseModel") is not Button choose) return;
        text.Text = problem;
        text.Visibility = problem.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        choose.Content = Loc.T("Choose model");
        AutomationProperties.SetName(choose, Loc.T("Choose model") + ": " + workflow.Title);
        choose.Visibility = problem.Length > 0 && workflow.IsEditable && _session?.CanChooseTextModel == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RowChooseModel_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is WorkflowDraft workflow) ChooseModel(workflow);
    }

    private void ChooseModel(WorkflowDraft workflow)
    {
        if (_closing || IsBusy) return;
        if (IsInherited(workflow)) ModelRequested?.Invoke();
        else EditOccasion(workflow, ConfigProviderSection, ConfigProvider);
    }

    /// <summary>Whether a workflow names a model of its own instead of the shared one.</summary>
    internal bool UsesOwnModel(string? id) => _workflows.Any(workflow => workflow.Id == id && workflow.IsEditable && !IsInherited(workflow));

    /// <summary>Opens a workflow at its own model.</summary>
    internal void EditModel(string id)
    {
        if (_workflows.FirstOrDefault(workflow => workflow.Id == id) is { } workflow) ChooseModel(workflow);
    }

    // Leads to the model first. The workflow is switched on as soon as it has one.
    private void SwitchOnWithModel(WorkflowDraft workflow, WorkflowProblem problem)
    {
        if (_session?.CanChooseTextModel != true)
        {
            WorkflowSummary.Text = Loc.T("The workflow stays off. {0}", problem.Message);
            Look.Announce(WorkflowSummary);
            return;
        }
        _waitsForModel = workflow.Id;
        WorkflowSummary.Text = Loc.T("The workflow switches on once it has a language model.");
        ChooseModel(workflow);
    }

    /// <summary>The page was opened again: whoever comes back without a model has changed their mind, unless one is on its way.</summary>
    internal void ForgetUnfinishedSwitch()
    {
        if (_session is { LocalLlmLoad: not { Loading: true }, LocalLlmDownload.State.IsBusy: false }) _waitsForModel = null;
    }

    // Plugins, models and the rules of the organization change while the list is open.
    private void RefreshModelProblems()
    {
        if (_modelRefreshQueued) return;
        _modelRefreshQueued = true;
        DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _modelRefreshQueued = false;
            if (_closing) return;
            FinishSwitchingOn();
            if (_page == Page.List) ShowShortcutProblems();
        });
    }

    private void FinishSwitchingOn()
    {
        if (_waitsForModel is not { } id || _page != Page.List || IsBusy) return;
        if (_workflows.FirstOrDefault(workflow => workflow.Id == id) is not { IsEnabled: false } workflow) { _waitsForModel = null; return; }
        // While a model loads there is no problem to name, but no model either.
        if (ModelProblem(workflow) is not null || !EffectiveAvailable(workflow.ProviderId, workflow.ModelId)) return;
        _waitsForModel = null;
        SetEnabled(workflow, true);
        if (_workflows.Any(item => item.Id == id && item.IsEnabled)) SwitchedOn?.Invoke(workflow.Title);
    }
}
