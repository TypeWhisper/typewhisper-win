using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    private HotkeyRegistration? _workflowHotkeys;
    private WorkflowShortcutCatalog? _workflowShortcuts;
    private CancellationTokenSource? _workflowCancellation;
    private Task? _workflowTask;
    private Task _workflowCancelTask = Task.CompletedTask;
    private bool _workflowShortcutsStopping;
    private string? _workflowShortcutNotice;
    private readonly HashSet<WorkflowShortcutWindow> _workflowWindows = [];

    private void InitializeWorkflowShortcuts()
    {
        if (_closing) return;
        _workflowHotkeys = new HotkeyRegistration(this, (chord, stale) =>
        {
            // A dictation opens its microphone beside the live text, so waiting for that would only cost the first words.
            if (_workflowShortcuts?.Resolve(chord) is { } workflow && ManualWorkflowStore.IsDictationShortcut(workflow)) RunWorkflowShortcut(chord, stale);
            else BesideLiveText(() => RunWorkflowShortcut(chord, stale));
        }, 0x7800);
        _workflowShortcuts = new(new(WinUIProfile.DataPath("workflows.json")), _workflowHotkeys,
            chord => ShortcutConflict(GlobalShortcuts.Workflows, chord));
        WorkflowsView.Shortcuts = _workflowShortcuts;
        WorkflowsView.ConfigurationSaved += id =>
        {
            if (_noticeWorkflowId == id) DismissWorkflowNotice();
        };
        WorkflowsView.DefaultsSaved += () =>
        {
            if (_noticeUsesDefault) DismissWorkflowNotice();
        };
        LoadWorkflowShortcuts();
    }

    /// <returns>What does not work, when that is new.</returns>
    private string? LoadWorkflowShortcuts()
    {
        if (_workflowShortcuts is not { } shortcuts) return null;
        var notice = shortcuts.Initialize();
        WorkflowsView.ShowShortcutProblems();
        // Every change through the API loads them again, which should not repeat what is known.
        var known = notice == _workflowShortcutNotice;
        _workflowShortcutNotice = notice;
        return known ? null : notice;
    }

    private void RunWorkflowShortcut(string chord, bool stale)
    {
        var workflow = _workflowShortcuts?.Resolve(chord);
        if (workflow is null) return;
        SuppressStartupWhatsNew();
        if (!_closing && !_profileRestoreClosing && !_workflowShortcutsStopping && !ShortcutRecorder.AnyEditing
            && ManualWorkflowStore.IsDictationShortcut(workflow) && _dictationInput?.IsRecordingOrStarting == true)
        {
            _ = _dictationInput.SubmitAsync(DictationInputAction.Stop);
            return;
        }
        if (stale) return;
        // A dictation can start beside a recording that is being transcribed. Its own condition below decides and logs a refusal.
        if (_closing || _profileRestoreClosing || _workflowShortcutsStopping || _workflowTask is { IsCompleted: false }
            || ShortcutRecorder.AnyEditing || WorkflowsView.IsBusy || !ManualWorkflowStore.IsDictationShortcut(workflow) && !_dictation.CanStartWorkflowShortcut
            || _dictationInitialization is not { IsCompleted: true } || _dictationInput?.IsRecordingOrStarting == true) return;
        var usesDefault = workflow.Behavior.ProviderOverride == WorkflowLlmDefaults.Inherit;
        try { workflow = _dictation.WorkflowDefaults.Resolve(workflow); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowActivationNotice(Loc.T("Default LLM settings could not be loaded. Open Default LLM in Workflows and save the selection again."), workflow.Id);
            _noticeUsesDefault = true;
            return;
        }
        if (ManualWorkflowStore.IsDictationShortcut(workflow))
        {
            var error = workflow.Template == TypeWhisper.Core.Models.WorkflowTemplate.Dictation ? null : ManualWorkflowRunner.ConfigurationError(workflow.Behavior.ProviderOverride, workflow.Behavior.ModelOverride,
                (provider, model) => _dictation.LlmProviders.Any(p => p.SelectionId == provider && p.Ready && p.Models.Any(m => m.Id == model)));
            if (error is not null)
            {
                ShowActivationNotice(workflow.Name + "\n" + (usesDefault
                    ? Loc.T("The default LLM is missing or unavailable. Open Default LLM in Workflows, or choose a provider and model for this workflow.")
                    : error), workflow.Id);
                _noticeUsesDefault = usesDefault;
                return;
            }
            var snapshot = AutomaticWorkflowSnapshot.ForDictationShortcut(workflow);
            _ = _dictationInput?.SubmitAsync(DictationInputAction.Start, async () =>
            {
                await LeaveFlyoutForDictationAsync();
                _dictation.LivePreviewEnabled = _transcriptPreviewEnabled;
                ShowTaskStartError(await _dictation.StartAsync(snapshot), workflow);
            }, () => CanStartDictation(() => _dictation.WorkflowModelShortcutStartRefusal(snapshot.TranscriptionModel)));
            return;
        }
        var target = ShortcutWindow;
        NativeMethods.GetWindowThreadProcessId(target, out var processId);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workflowTask = completion.Task;
        _ = RunWorkflowInWindowAsync(workflow, cancellation => new WindowsSelectedTextCapture(WinRT.Interop.WindowNative.GetWindowHandle(this)).CaptureAsync(target, processId, cancellation), completion);
    }

    private async Task RunWorkflowInWindowAsync(TypeWhisper.Core.Models.Workflow workflow, Func<CancellationToken, Task<string>> read, TaskCompletionSource completion)
    {
        using var cancellation = new CancellationTokenSource();
        _workflowCancellation = cancellation;
        var provider = _dictation.LlmProviders.FirstOrDefault(p => p.SelectionId == workflow.Behavior.ProviderOverride);
        var label = workflow.Template == TypeWhisper.Core.Models.WorkflowTemplate.Dictation ? Loc.T("Dictation Only · no LLM processing") : (provider?.Name ?? workflow.Behavior.ProviderOverride ?? Loc.T("Not configured")) + " · " + workflow.Behavior.ModelOverride;
        try
        {
            using var reservation = _dictation.ReserveWorkflowShortcut();
            DictationChanged?.Invoke(Loc.T("Workflow: {0}", workflow.Name), false);
            if (workflow.Template != TypeWhisper.Core.Models.WorkflowTemplate.Dictation && (provider is not { Ready: true } || !provider.Models.Any(m => m.Id == workflow.Behavior.ModelOverride)))
                throw new InvalidOperationException(Loc.T("The workflow provider or model is unavailable. Configure it in Workflows before running this shortcut."));
            var source = await read(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_closing || _workflowShortcutsStopping) return;
            var window = TrackWorkflowWindow(new(workflow.Name, source, label));
            window.Activate();
            await window.RunAsync(workflow, _dictation, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closing && !_workflowShortcutsStopping)
            {
                var window = TrackWorkflowWindow(new(workflow.Name, "", label));
                window.ShowCaptureError(ex.Message);
                window.Activate();
            }
        }
        finally
        {
            _workflowCancellation = null;
            try
            {
                await ObserveWorkflowCancellationAsync(_workflowCancelTask);
                _workflowCancelTask = Task.CompletedTask;
                if (!_closing) DictationChanged?.Invoke(_dictation.Status, _dictation.IsRecording);
            }
            finally { completion.TrySetResult(); }
        }
    }

    private WorkflowShortcutWindow TrackWorkflowWindow(WorkflowShortcutWindow window)
    {
        _workflowWindows.Add(window);
        window.WhenClosed(() => _workflowWindows.Remove(window));
        return window;
    }
    private void RequestWorkflowCancellation()
    {
        if (_workflowCancellation is { IsCancellationRequested: false } request)
            _workflowCancelTask = request.CancelAsync();
    }
    private static async Task ObserveWorkflowCancellationAsync(Task callbacks)
    {
        try { await callbacks; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppDiagnostics.WriteFailure("workflow.cancel.callback-failed", ex); }
    }
    private void RequestProcessingCancellation() { RequestWorkflowCancellation(); _dictation.RequestCancel(); }
    private async Task StopWorkflowShortcutsAsync()
    {
        _workflowShortcutsStopping = true;
        _workflowHotkeys?.Dispose();
        RequestWorkflowCancellation();
        if (_workflowTask is not null) await _workflowTask;
        _workflowPalette?.Dismiss();
        await Task.WhenAll(_workflowWindows.ToArray().Select(w => w.ShutdownAsync()));
    }
}
