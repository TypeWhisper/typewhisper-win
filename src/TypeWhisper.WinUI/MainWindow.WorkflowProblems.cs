using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What the user can do after a workflow did not change the text of a dictation.
public sealed partial class MainWindow
{
    private void InitializeWorkflowProblems()
    {
        _dictation.TidyUpSkipped += (text, help) => DispatcherQueue.Enqueue(() =>
        {
            if (!_closing) ShowModelNotice(new AppNotice(text, IsError: false, Duration: TimeSpan.FromSeconds(12)), help);
        });
        WorkflowsView.ModelRequested += () => OpenSettingsPage(SettingsPlaces.TextModels, rowKey: "DefaultTextModel");
        // The model is chosen on another page, so the workflow says from there that it is on now.
        WorkflowsView.SwitchedOn += name => { if (!_closing) ShowNotice(new AppNotice(Loc.T("“{0}” is switched on.", name), IsError: false)); };
    }

    private void ShowModelNotice(AppNotice notice, WorkflowHelp help)
    {
        ShowNotice(help.CanChooseModel ? notice with { ActionLabel = Loc.T("Choose model"), Action = () => ChooseWorkflowModel(help.WorkflowId) } : notice);
        // It goes once there is a model.
        _noticeWorkflowId = help.WorkflowId;
        _noticeUsesDefault = true;
    }

    /// <summary>Opens the place where the language model of a workflow is chosen.</summary>
    private void ChooseWorkflowModel(string? id)
    {
        if (_closing || _profileRestoreClosing) return;
        if (WorkflowsView.UsesOwnModel(id)) OpenWorkflows(() => WorkflowsView.EditModel(id!));
        else OpenSettingsPage(SettingsPlaces.TextModels, rowKey: "DefaultTextModel");
    }
}
