using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    internal void OpenFilesFromTray() => HandleActivation(ApplicationActivationRequest.Parse(["--files"]));
    private NoticeWindow? _notice;
    private string? _noticeWorkflowId;
    private bool _noticeUsesDefault;

    // Notices appear in a card at the overlay position and never take focus from the app in front.
    internal void ShowNotice(AppNotice notice)
    {
        if (_profileRestoreClosing) return;
        // A new notice replaces the card, so a later workflow fix must not close it.
        _noticeWorkflowId = null;
        _noticeUsesDefault = false;
        _noTargetHint?.Replaced();
        try
        {
            if (_notice is null)
            {
                var window = _notice = new NoticeWindow();
                window.WhenClosed(() => { if (ReferenceEquals(_notice, window)) _notice = null; });
            }
            // Keep a visible recording overlay uncovered.
            var overlay = _liveOverlay?.IsPreviewVisible == true ? _liveOverlay.NoticeOffset : 0;
            _notice.Show(notice, ResolveOverlayDisplayArea(), OverlayPreferences, overlay);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("notice.show.failed", ex);
        }
    }

    /// <summary>Tells what happened to a text that is not where the user expects it, with a button that copies it.</summary>
    private void OfferText(string message, string text) => ShowNotice(new AppNotice(message, ActionLabel: Loc.T("Copy text"), Action: () => _ = CopyOfferedTextAsync(text)));

    private async Task CopyOfferedTextAsync(string text)
    {
        var copied = await ClipboardText.TrySetAsync(text);
        if (_closing) return;
        if (copied) ShowNotice(new AppNotice(Loc.T("Copied to the clipboard."), IsError: false, Duration: TimeSpan.FromSeconds(3)));
        else OfferText(Loc.T("The clipboard is busy. Try copying again."), text);
    }

    private NoTargetHint? _noTargetHint;

    private void InitializeNoTargetHint()
    {
        _noTargetHint = new(text => ShowNotice(new AppNotice(text, IsError: false)), () => _notice?.Extend() == true, () => _notice?.Dismiss());
        _dictation.TargetMissing += text => DispatcherQueue.Enqueue(() =>
        {
            // Setup says itself where the text goes.
            if (!_closing && _settingsWindow?.ShowsSetup != true) _noTargetHint.Missed(text);
        });
    }

    private void ShowActivationNotice(string message, string? workflowId = null)
    {
        ShowNotice(workflowId is null
            ? new AppNotice(message)
            : new AppNotice(message, Loc.T("Workflow could not start"), ActionLabel: Loc.T("Edit workflow"), Action: () => EditNoticeWorkflow(workflowId)));
        _noticeWorkflowId = workflowId;
    }

    // Closes the notice once the workflow it reported has been fixed.
    private void DismissWorkflowNotice()
    {
        _noticeWorkflowId = null;
        _noticeUsesDefault = false;
        _notice?.Dismiss();
    }

    // A rejected transcription task stops before recording, so the overlay cannot explain it.
    private void ShowTaskStartError(string? error, TypeWhisper.Core.Models.Workflow? workflow = null)
    {
        if (_closing || _profileRestoreClosing || error is null) return;
        ShowActivationNotice(workflow is null ? error : workflow.Name + "\n" + error, workflow?.Id);
    }

    private void EditNoticeWorkflow(string id)
    {
        if (_closing || _profileRestoreClosing) return;
        OpenWorkflows(() =>
        {
            if (!WorkflowsView.EditWorkflow(id))
                ShowNotice(new AppNotice(Loc.T("Finish your current workflow action first. If this workflow was deleted, you can ignore this notice.")));
        });
    }

    internal void ShowActivationFailure(Exception error)
    {
        AppDiagnostics.Write("activation.failed", error);
        if (_closing || _profileRestoreClosing) return;
        ShowActivationNotice(Loc.T("An activation request could not be opened. Retry that request; other queued requests will continue."));
    }

    internal void HandleActivation(ApplicationActivationRequest request)
    {
        if (request.OnlyNavigates) SuppressStartupWhatsNewForNavigation();
        else SuppressStartupWhatsNew();
        if (_closing || _profileRestoreClosing) return;
        if (!request.ShowWindow) return;
        if (request.AccountCallback is { } callback)
        {
            WinUIPremiumAccount.ReceiveCallback(callback);
            OpenSettings();
            return;
        }
        if (request.Error is { } error) { ShowActivationNotice(error); return; }
        if (request.SettingsCategory is { } category) { OpenSettingsPage(category, rowKey: request.SettingsRowKey); return; }
        // Routes open a settings page, which keeps any unsaved work of its own.
        switch (request.Route)
        {
            case "--account": OpenAccount(); break;
            case "--sync-backup": OpenSyncBackup(); break;
            case "--dashboard": OpenSettingsPage("Home"); break;
            case "--statistics": OpenStatistics(); break;
            case "--history": OpenHistory(request.HistoryRecordId); break;
            case "--dictionary": OpenLexicon(); break;
            case "--snippets": OpenLexicon(true); break;
            case "--files":
                // The page shows the files in its list, or says why it cannot take one.
                OpenRecorder(request.Files.Count == 0 ? null : () => RecorderView.AddActivatedFiles(request.Files));
                break;
            case "--setup": OpenSetup(); break;
            // Starting TypeWhisper again while it runs opens the small window, also when its icon is hidden.
            default:
                if (ActivationRules.OpensSmallWindow(request, new SetupPreferencesStore(WinUIProfile.DataPath("setup.json")).Current.Completed))
                    OpenFlyout(_foregroundHistory.LastTarget, ResolveInvocationDisplayArea());
                else OpenSettings();
                break;
        }
    }
}
