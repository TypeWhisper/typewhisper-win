using TypeWhisper.Core.Services;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    internal Func<PersistedProfileBackup, PersistedProfileBackupPreview, Task>? RestoreProfile { get; set; }
    internal Func<PersistedProfileBackup, PersistedProfileBackupPreview, Task>? RestoreApiProfile { get; set; }
    internal Func<IReadOnlyList<string>, Task>? DeleteAllData { get; set; }
    private bool _profileRestoreClosing;
    private Task? _profileUiDrain;

    internal Task DrainBeforeProfileExitAsync() => ShutdownCoreAsync();

    // Lets modules stop their own writers before "Delete all data" removes the profile. Failures are reported only.
    internal Task<bool> EraseModuleDataAsync() => _services.ModuleHost.UserData.EraseAllAsync();

    internal void FreezeForProfileRestore()
    {
        SuppressStartupWhatsNew();
        _profileRestoreClosing = true;
        _closing = true;
        _dictationHotkey?.Dispose();
        DisposeShortcutRegistrations();
        var workflowShortcuts = StopWorkflowShortcutsAsync();
        _dictationInput?.Dispose();
        _dictation.RequestCancel();
        // Close admission immediately, including when recorder saving will need a retry.
        // These drains can wait for the recorder's reservation without blocking this call.
        _profileUiDrain = Task.WhenAll(WinUIPremiumAccount.ShutdownAsync(), WinUICloudSync.ShutdownAsync(), WinUILicensing.ShutdownAsync(), _httpApi.ShutdownAsync(), workflowShortcuts, WorkflowsView.ShutdownAsync(),
            DrainRecoveryViewsAsync(),
            DrainReviewWindowsAsync(),
            _lexicon?.ShutdownAsync() ?? Task.CompletedTask,
            ShutdownSettingsImportsAsync(),
            SetupInstallation.ShutdownAsync(),
            _dictation.SpeakerSetup.ShutdownAsync(),
            _dictation.LocalLlmSetup.ShutdownAsync(),
            RecorderView.ShutdownFilesAsync(),
            _dictation.HistoryRetention.CloseAndDrainAsync(),
            // The search index file closes before a restore replaces History or the deletion removes the profile.
            _services.HistorySearch.StopAsync(),
            _dictationInput?.Completion ?? Task.CompletedTask);
        _settingsWindow?.Close();
        _overlay?.Close();
        _liveOverlay?.HidePreview();
        if (Content is Microsoft.UI.Xaml.UIElement content) content.IsHitTestVisible = false;
        AppWindow.Hide();
    }
}
