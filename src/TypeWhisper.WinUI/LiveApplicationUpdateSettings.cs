using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal static class LiveApplicationUpdateSettings
{
    internal static void Configure(string category, StackPanel content, List<ChoicePicker> pickers, AppUpdateController controller,
        PortablePluginUpdates plugins, PluginAutoUpdatePreference automaticPreference, Func<bool> canUpdatePlugins, Func<Task<string?>> restart)
    {
        if (category != "Account & about") return;
        var panel = content.Children.OfType<AccountView>().Single().UpdatePanel;
        panel.Children.Clear();
        var picker = new ChoicePicker(); picker.Configure(Loc.T("Update channel"), "download", Loc.T("Update channel"));
        var check = new HandCursorButton { Content = Loc.T("Check for updates"), Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        var install = new HandCursorButton { Content = Loc.T("Download and restart"), Style = (Style)Application.Current.Resources["PrimaryButtonStyle"] };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(check); actions.Children.Add(install);
        // The description shows the result of the last check.
        var row = new SettingsRow().Set(Loc.T("Installed version: {0}", WindowsApplicationUpdates.CurrentVersion), control: actions);
        var channelRow = new SettingsRow("UpdateChannel").Set(Loc.T("Update channel"),
            Loc.T("Stable contains released versions. Daily contains the latest development builds. Release Candidate contains versions being tested before release and also offers the final release. If you did not choose a channel here, TypeWhisper stays on Stable after installing a final release. Changing channels does not install anything until you choose Download and restart."), picker);
        var app = new SettingsCard(Loc.T("App updates"));
        app.Children.Add(row); app.Children.Add(channelRow);
        panel.Children.Add(app);
        var updatePlugins = new HandCursorButton { Style = (Style)Application.Current.Resources["SecondaryButtonStyle"], HorizontalAlignment = HorizontalAlignment.Left };
        var automatic = AppToggleSwitch.Create(automaticPreference.Enabled);
        AutomationProperties.SetName(automatic, Loc.T("Update plugins automatically"));
        // The description shows the plugin update state.
        var pluginRow = new SettingsRow().Set(Loc.T("Update plugins automatically"), "",
            Loc.T("Plugins are updated separately from the app. With automatic updates, TypeWhisper checks once a day and downloads new versions in the background. An updated plugin is used after TypeWhisper restarts."), automatic);
        pluginRow.Below(updatePlugins);
        var pluginCard = new SettingsCard(Loc.T("Plugin updates"));
        pluginCard.Children.Add(pluginRow);
        panel.Children.Add(pluginCard);
        var restarting = false;
        string? restartError = null;
        var automaticLocked = false;
        void Refresh()
        {
            var policy = controller.Policy;
            var effective = controller.EffectiveChannel;
            // Channels outside the organization's allowlist disappear from the picker; the effective one stays visible.
            var choices = new List<Choice>();
            foreach (var (channel, id, title, subtitle) in new[]
            {
                (AppUpdateChannel.Stable, "Stable", Loc.T("Stable"), Loc.T("Released versions")),
                (AppUpdateChannel.Daily, "Daily", Loc.T("Daily"), Loc.T("Latest development builds")),
                (AppUpdateChannel.ReleaseCandidate, "ReleaseCandidate", Loc.T("Release Candidate"), Loc.T("Testing before release"))
            })
                if (channel == effective || policy.ChannelAllowed(channel)) choices.Add(new(id, title, subtitle));
            picker.SetOptions(choices, effective.ToString());
            // Without app updates (external deployment or a machine-wide installation) a channel has no effect.
            var channelManaged = controller.ChannelLocked || policy.Mode == AppUpdateMode.External;
            picker.IsEnabled = !controller.Busy && !channelManaged;
            channelRow.Status = channelManaged ? Loc.T("Managed by your organization")
                : policy.AllowedChannels is not null ? Loc.T("Your organization limits the available update channels.") : "";
            // The plugin catalog can be checked even where app updates are unavailable.
            check.IsEnabled = !controller.Busy && !plugins.Checking && !plugins.Busy && (controller.CanCheck || plugins.Refusal is null);
            install.IsEnabled = !controller.Busy;
            install.Visibility = controller.Offer is null || !controller.CanInstall ? Visibility.Collapsed : Visibility.Visible;
            install.Content = controller.Offer?.IsDowngrade == true ? Loc.T("Install older version and restart") : Loc.T("Download and restart");
            row.Description = controller.Status;
            row.Status = controller.CanCheck ? WinUIManagedPolicy.AutomaticOnlineChecksRefusal ?? "" : "";
            var count = plugins.Available.Count;
            pluginRow.Description = restartError ?? (plugins.Checking && !plugins.Busy ? Loc.T("Checking for updates…")
                : !plugins.Busy && plugins.Failed.Count == 0 && count > 0 ? Loc.T("Updates available: {0}", string.Join(", ", plugins.Available.Select(entry => PluginTexts.Name(entry.Id, entry.Name) + " " + entry.Version)))
                : PluginUpdateStatus.Text(plugins) ?? (plugins.Checked ? Loc.T("All plugins are up to date.") : ""));
            // The policy decides while it applies; the user's own choice is kept and returns afterwards.
            var refusal = PluginUpdateStatus.Refusal(plugins);
            automaticLocked = refusal is not null;
            pluginRow.Status = refusal ?? "";
            automatic.IsEnabled = !automaticLocked;
            automatic.IsOn = !automaticLocked && automaticPreference.Enabled;
            updatePlugins.Visibility = count > 0 || plugins.RestartRequired || plugins.Busy || restarting ? Visibility.Visible : Visibility.Collapsed;
            updatePlugins.Content = plugins.Busy ? Loc.T("Updating...") : restarting ? Loc.T("Restarting...")
                : count > 0 ? Loc.T("Update all plugins ({0})", count) : Loc.T("Restart now");
            updatePlugins.IsEnabled = !plugins.Busy && !restarting && !controller.Busy && canUpdatePlugins();
        }
        void RefreshOnUiThread() => row.DispatcherQueue.TryEnqueue(Refresh);
        picker.SelectionChanged += id => { if (Enum.TryParse<AppUpdateChannel>(id, out var channel)) controller.Select(channel); };
        check.Click += async (_, _) => await Task.WhenAll(controller.CheckAsync(), plugins.RefreshAsync());
        install.Click += async (_, _) => await controller.InstallAsync();
        updatePlugins.Click += async (_, _) =>
        {
            restartError = null;
            if (plugins.Available.Count > 0) await plugins.UpdateAsync();
            else
            {
                restarting = true; Refresh();
                try { restartError = await restart(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { restartError = Loc.T("Restart could not finish. Close and reopen TypeWhisper."); }
                finally { restarting = false; }
            }
            Refresh();
        };
        // A failed save switches the toggle back on the refresh.
        automatic.Toggled += (_, _) => { if (!automaticLocked && automatic.IsOn != automaticPreference.Enabled) { automaticPreference.Save(automatic.IsOn); Refresh(); } };
        ViewSubscriptions.Attach(row, () => { controller.Changed += Refresh; plugins.Changed += RefreshOnUiThread; Refresh(); _ = plugins.RefreshAutomaticallyAsync(); },
            () => { controller.Changed -= Refresh; plugins.Changed -= RefreshOnUiThread; });
        pickers.Add(picker);
        Refresh();
    }
}
