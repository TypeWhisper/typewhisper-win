using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

public sealed partial class PluginsView
{
    private string? _selectedSettingsPlugin;
    internal event Action? SettingsNavigationChanged;
    internal IReadOnlyList<(string Id, string Title)> SettingsNavigationItems => _plugins
        .OrderBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase)
        .Select(p => (Path.GetFileName(p.Id), p.Title)).ToArray();
    private readonly Dictionary<string, SettingsRow> _settingsRows = [];
    internal Task<bool> CanLeaveSettingsAsync() => _settingsRows.Values
        .Select(row => row.Settings.Content).OfType<LivePortablePluginSettings>().FirstOrDefault()?.CanLeaveAsync()
        ?? Task.FromResult(true);

    private void RefreshSettingsPages()
    {
        if (_runtime is null) return;
        foreach (var removed in _settingsRows.Keys.Where(id => !_plugins.Any(p => p.Id == id)).ToArray())
        {
            SettingsPages.Children.Remove(_settingsRows[removed].Page);
            _settingsRows.Remove(removed);
        }
        foreach (var plugin in _plugins.OrderBy(p => p.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            if (!_settingsRows.TryGetValue(plugin.Id, out var row))
            {
                row = CreateSettingsRow(plugin);
                _settingsRows.Add(plugin.Id, row);
                SettingsPages.Children.Add(row.Page);
            }
            row.Plugin = plugin;
            row.Status.Text = plugin.Status;
            row.Toggle.Content = plugin.Enabled ? Loc.T("Disable") : Loc.T("Enable");
            AutomationProperties.SetName(row.Toggle, plugin.Enabled ? Loc.T("Disable {0}", plugin.Title) : Loc.T("Enable {0}", plugin.Title));
            row.Toggle.IsEnabled = plugin.RuntimeCanToggle && !_changingPlugin && !_runtime.CtcVocabulary.Busy && _runtime.CanChangeProvider;
            ToolTipService.SetToolTip(row.Toggle, plugin.Enabled ? null : plugin.Refusal);
            AutomationProperties.SetHelpText(row.Toggle, plugin.Enabled ? "" : plugin.Refusal ?? "");
            row.Remove.IsEnabled = !_changingPlugin && _runtime.CanChangeProvider && !_runtime.Models.Busy && !_runtime.CtcVocabulary.Busy;
            var id = Path.GetFileName(plugin.Id);
            // A module's engine is part of TypeWhisper: it can be turned off, not uninstalled.
            row.Remove.Visibility = _runtime.PluginRuntime.IsBuiltIn(id) ? Visibility.Collapsed : Visibility.Visible;
            row.Update.Visibility = _runtime.Packages.Updates.HasUpdate(id) ? Visibility.Visible : Visibility.Collapsed;
            row.Update.IsEnabled = !_changingPlugin && !_runtime.Packages.Updates.Busy && _runtime.CanChangeProvider;
            var selected = Path.GetFileName(plugin.Id) == _selectedSettingsPlugin;
            row.Page.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            if (!selected) row.Settings.Content = null;
            if (selected)
            {
                PluginPageTitle.Text = plugin.Title;
                // The header chip stays short; the page body and the disabled switch carry the full reason.
                PluginSummary.Text = plugin.Status;
                PluginIcon.PluginId = id;
                // The manifest's locality names where content is processed; an undeclared one shows no pill.
                PluginKind.Text = plugin.Locality switch
                {
                    TypeWhisper.Core.Models.ContentLocality.Local => Loc.T("Local"),
                    TypeWhisper.Core.Models.ContentLocality.Cloud => Loc.T("Cloud"),
                    TypeWhisper.Core.Models.ContentLocality.Configurable => Loc.T("Configurable"),
                    _ => ""
                };
                PluginKindPill.Visibility = plugin.Locality == TypeWhisper.Core.Models.ContentLocality.Unknown ? Visibility.Collapsed : Visibility.Visible;
                PluginMeta.Text = string.Join(" · ", new[] { "v" + plugin.Version, plugin.Author }.Where(part => !string.IsNullOrWhiteSpace(part)));
                PluginDescription.Text = plugin.Description;
                var moduleEngine = _runtime.ModuleEngine(id);
                PluginIconTile.Visibility = Visibility.Visible;
                // Above an engine's own settings, the general description of an engine that has none says nothing new.
                PluginDescription.Visibility = moduleEngine is { HasOwnDescription: false } ? Visibility.Collapsed : Visibility.Visible;
                // A module's engine is part of the app; the app's version would only repeat the app's own.
                PluginMeta.Visibility = moduleEngine is null ? Visibility.Visible : Visibility.Collapsed;
                SettingsPluginActions.Content = row.Options;
                row.Settings.Content ??= CreatePluginSettings(plugin);
            }
        }
        SettingsNavigationChanged?.Invoke();
        if (_selectedSettingsPlugin is not null && _inventoryLoaded && !_plugins.Any(p => Path.GetFileName(p.Id) == _selectedSettingsPlugin))
        {
            CloseSettingsPage();
            PluginPageTitle.Text = Loc.T("Plugin unavailable");
            PluginSummary.Text = Loc.T("Choose another integration from the sidebar.");
            PluginIconTile.Visibility = PluginKindPill.Visibility = PluginMeta.Visibility = PluginDescription.Visibility = Visibility.Collapsed;
        }
    }

    private UIElement CreatePluginSettings(Plugin plugin)
    {
        var id = Path.GetFileName(plugin.Id);
        SetProfileLayout(false);
        if (id == LocalTranscriptionPlugin.PluginId) return new LiveModelsView(_runtime!);
        var settings = new LivePortablePluginSettings(_runtime!, id, showEnableAction: false, _runtime!.ModuleEngine(id)?.CreateSettingsContent());
        settings.ProfileLayoutChanged += profile => { if (_selectedSettingsPlugin == id) SetProfileLayout(profile); };
        return settings;
    }

    private void SetProfileLayout(bool profile)
    {
        // The plugin summary describes its default provider, not the profile being edited.
        PluginSummaryPill.Visibility = profile ? Visibility.Collapsed : Visibility.Visible;
        PluginContentScroll.VerticalScrollMode = profile ? ScrollMode.Disabled : ScrollMode.Auto;
        PluginContentScroll.VerticalScrollBarVisibility = profile ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        ContextActionsFooter.Visibility = profile ? Visibility.Collapsed : Visibility.Visible;
    }

    private SettingsRow CreateSettingsRow(Plugin plugin)
    {
        var status = new TextBlock { FontSize = 12, Foreground = (Brush)Application.Current.Resources["MutedBrush"] };
        var page = new Border { HorizontalAlignment = HorizontalAlignment.Stretch };
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var toggle = SettingsButton(Loc.T("Enable"));
        var update = SettingsButton(Loc.T("Update"));
        var remove = SettingsButton(Loc.T("Uninstall…"));
        AutomationProperties.SetName(update, Loc.T("Update plugin"));
        options.Children.Add(update); options.Children.Add(toggle); options.Children.Add(remove);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        body.Children.Add(message);
        var settings = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        Grid.SetRow(settings, 1);
        body.Children.Add(settings); page.Child = body;
        var row = new SettingsRow(plugin, page, status, toggle, update, remove, settings, options);
        async Task Run(Func<Task<string?>> operation)
        {
            if (_changingPlugin || _runtime?.CanChangeProvider != true) return;
            _changingPlugin = true; RefreshSettingsPages();
            try
            {
                if (settings.Content is LivePortablePluginSettings editor && !await editor.CanLeaveAsync()) return;
                if (_runtime?.CanChangeProvider != true) return;
                var error = await operation();
                message.Text = error ?? ""; message.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppDiagnostics.WriteFailure(AppDiagnostics.PluginStage("plugin.operation.failed", Path.GetFileName(row.Plugin.Id)), ex);
                message.Text = Loc.T("The plugin operation could not finish. Please try again."); message.Visibility = Visibility.Visible;
            }
            finally { _changingPlugin = false; await RefreshRuntimeAsync(); }
        }
        toggle.Click += async (_, _) => await Run(() => _management!.SetEnabledAsync(row.Plugin.Id, !row.Plugin.Enabled));
        update.Click += async (_, _) => await Run(async () => { await _runtime!.Packages.Updates.UpdateAsync(Path.GetFileName(row.Plugin.Id)); return PluginUpdateStatus.Text(_runtime.Packages.Updates); });
        remove.Click += async (_, _) =>
        {
            if (await Dialogs.ConfirmAsync(this, Loc.T("Uninstall {0}?", row.Plugin.Title),
                Loc.T("Your API key, preferences and downloaded models will be kept."), Loc.T("Uninstall"), destructive: true))
                await Run(() => _runtime!.UninstallPluginAsync(Path.GetFileName(row.Plugin.Id)));
        };
        return row;
    }

    private void SelectSettingsPlugin(string pluginId)
    {
        _selectedSettingsPlugin = Path.GetFileName(pluginId);
        RefreshSettingsPages();
        PluginContentScroll.ChangeView(null, 0, null, true);
    }

    internal void CloseSettingsPage()
    {
        _selectedSettingsPlugin = null;
        SettingsPluginActions.Content = null;
        SetProfileLayout(false);
        foreach (var row in _settingsRows.Values) row.Settings.Content = null;
    }

    private static HandCursorButton SettingsButton(string title) => new() { Content = title,
        Style = (Style)Application.Current.Resources["SecondaryButtonStyle"], HorizontalAlignment = HorizontalAlignment.Left };

    private sealed class SettingsRow(Plugin plugin, Border page, TextBlock status, HandCursorButton toggle,
        HandCursorButton update, HandCursorButton remove, ContentControl settings, StackPanel options)
    {
        internal Plugin Plugin = plugin;
        internal readonly Border Page = page;
        internal readonly TextBlock Status = status;
        internal readonly HandCursorButton Toggle = toggle, Update = update, Remove = remove;
        internal readonly ContentControl Settings = settings;
        internal readonly StackPanel Options = options;
    }
}
