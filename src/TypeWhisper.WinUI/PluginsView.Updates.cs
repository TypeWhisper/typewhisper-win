using Microsoft.UI.Xaml;

namespace TypeWhisper.WinUI;

public sealed partial class PluginsView
{
    internal Func<Task<string?>>? RestartRequested { get; set; }
    private bool _updating;
    private string? _updateError;
    private string? RuntimeUpdateStatus(string? id) => id is null || _runtime is null ? null
        : _runtime.Packages.Store.PendingRestart(id) ? Loc.T("Restart required")
        : _runtime.Packages.Updates.HasUpdate(id) ? Loc.T("Update available") : null;

    private void UpdateUpdateAction()
    {
        if (_runtime is null) return;
        var updates = _runtime.Packages.Updates;
        var count = updates.Available.Count;
        InstalledUpdateButton.Visibility = count > 0 || updates.RestartRequired || updates.Busy || _updating
            ? Visibility.Visible : Visibility.Collapsed;
        InstalledUpdateButton.Content = updates.Busy ? Loc.T("Updating...") : _updating ? Loc.T("Restarting...")
            : count > 0 ? Loc.T("Update all ({0})", count) : Loc.T("Restart now");
        InstalledUpdateButton.IsEnabled = !_updating && !updates.Busy && _runtime.CanChangeProvider && !_changingPlugin;
        var notice = _updateError ?? PluginUpdateStatus.Text(updates)
            // Until someone checks, the page cannot know about updates and says where to look for them.
            ?? (updates.AutomaticChecksOff && updates.Refusal is null && !updates.Checked && !updates.Checking
                ? WinUIManagedPolicy.AutomaticOnlineChecksRefusal + " " + Loc.T("You can check for plugin updates yourself under Account and updates.") : null);
        UpdateNotice.Text = notice ?? "";
        UpdateNotice.Visibility = notice is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void InstalledUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null || !InstalledUpdateButton.IsEnabled) return;
        _updateError = null;
        var updates = _runtime.Packages.Updates;
        if (updates.Available.Count > 0)
            await updates.UpdateAsync();
        else if (RestartRequested is not null)
        {
            if (!await CanLeaveSettingsAsync()) return;
            _updating = true; UpdateUpdateAction();
            try
            {
                _updateError = await RestartRequested();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _updateError = Loc.T("Restart could not finish. Close and reopen TypeWhisper."); }
            finally { _updating = false; }
        }
        await RefreshRuntimeAsync();
    }
}
