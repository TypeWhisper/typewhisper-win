using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The history is the first page of the large window.
public sealed partial class MainWindow
{
    private TypeWhisper.Core.Services.HistoryService _historyService => _services.History;
    private HistoryView? _history;
    // The last dictation spoken on the page. It belongs to the app, so it is there when the page comes back.
    private readonly DictationPageOutput _pageDictation = new();

    private bool CanPlayHistoryAudio() => !_closing && !_profileRestoreClosing && _dictation.CanChangeProvider && !_dictation.Models.Busy
        && _dictationInput?.IsRecordingOrStarting != true && _workflowTask is not { IsCompleted: false };

    internal void ShowHistoryFromTray() => OpenHistory();

    // With a record id, the history opens on that entry; with a time too, its audio player is set to that time.
    private void OpenHistory(string? recordId = null, double? atSeconds = null)
    {
        if (_closing || _profileRestoreClosing || _historyService is null) return;
        OpenSettingsPage("Home", recordId is null ? null : () => _history?.Reveal(recordId, atSeconds));
    }

    private HistoryView EnsureHistory()
    {
        if (_history is not null) return _history;
        var page = _history = new HistoryView(_dictation.HistoryReader, _dictation.HistoryActions, _historyService, _pageDictation)
        {
            CanPlayAudio = CanPlayHistoryAudio,
            PrepareAudioPlayback = _dictation.SpokenFeedback.CancelAndDrainAsync,
            LocalDeviceId = () => WinUICloudSync.HistoryDeviceId,
            Devices = () => WinUICloudSync.HistoryDevices,
            Workflows = () => WorkflowPalette.Candidates(ReadWorkflows()),
            RunWorkflow = RunWorkflowOnText
        };
        page.ActionRequested += TakeMissingStep;
        page.SearchCleared += () => _settingsWindow?.RefreshSearch();
        page.StepChanged += () => _settingsWindow?.RefreshSearch();
        page.SettingsSearchRequested += text => _settingsWindow?.SearchSettings(text);
        page.WordLearned += () => _lexicon?.RefreshApiData();
        WinUICloudSync.HistoryDevicesChanged += () => page.DispatcherQueue.TryEnqueue(page.RefreshDevices);
        return page;
    }

    // The result opens beside the history, which keeps the text as it was inserted.
    private void RunWorkflowOnText(Workflow workflow, string text)
    {
        if (_closing || _profileRestoreClosing || _workflowShortcutsStopping || _workflowTask is { IsCompleted: false } || WorkflowsView.IsBusy || !_dictation.CanStartWorkflowShortcut)
        { ShowNotice(new AppNotice(Loc.T("Finish the current recording, transcription or model operation before running a workflow."))); return; }
        if (WorkflowProblem(workflow) is { } problem) { ShowNotice(new AppNotice(workflow.Name + "\n" + problem)); return; }
        workflow = _dictation.WorkflowDefaults.Resolve(workflow);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workflowTask = completion.Task;
        _ = RunWorkflowInWindowAsync(workflow, _ => Task.FromResult(text), completion);
    }
}
