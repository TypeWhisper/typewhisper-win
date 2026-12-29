using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

public sealed partial class PluginsView
{
    private string? _selectedSettingsPlugin;
    private bool _profileLayout;
    private readonly Dictionary<string, SettingsRow> _settingsRows = [];
    private LivePortablePluginSettings? OpenSettings => _settingsRows.Values.Select(row => row.Settings.Content).OfType<LivePortablePluginSettings>().FirstOrDefault();
    internal Task<bool> CanLeaveSettingsAsync() => OpenSettings?.CanLeaveAsync() ?? Task.FromResult(true);

    /// <summary>Whether something was typed on the open page that is not saved.</summary>
    internal bool HasUnsavedSettings => OpenSettings?.HasUnsavedInput == true;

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
            row.Enable.Visibility = plugin.Enabled ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(row.Enable, Loc.T("Enable {0}", plugin.Title));
            row.Enable.IsEnabled = CanToggle(plugin);
            ToolTipService.SetToolTip(row.Enable, plugin.Refusal);
            AutomationProperties.SetHelpText(row.Enable, plugin.Refusal ?? "");
            AutomationProperties.SetName(row.More, Loc.T("More for {0}", plugin.Title));
            AutomationProperties.SetHelpText(row.More, Origin(plugin) ?? "");
            var id = Path.GetFileName(plugin.Id);
            row.Used.Visibility = Dictates(id) ? Visibility.Visible : Visibility.Collapsed;
            row.Update.Visibility = _runtime.Packages.Updates.HasUpdate(id) ? Visibility.Visible : Visibility.Collapsed;
            row.Update.IsEnabled = !_changingPlugin && !_runtime.Packages.Updates.Busy && _runtime.CanChangeProvider;
            var selected = Path.GetFileName(plugin.Id) == _selectedSettingsPlugin;
            row.Page.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            if (!selected) row.Settings.Content = null;
            if (selected)
            {
                PluginPageTitle.Text = plugin.Title;
                PluginIcon.PluginId = id;
                PluginDescription.Text = plugin.Description;
                var moduleEngine = _runtime.ModuleEngine(id);
                PluginIconTile.Visibility = Visibility.Visible;
                // Above an engine's own settings, the general description of an engine that has none says nothing new.
                // The page of a plugin that only recognizes speech says it with its models.
                PluginDescription.Visibility = moduleEngine is { HasOwnDescription: false } || moduleEngine is null && plugin.Purposes is ["speech"] ? Visibility.Collapsed : Visibility.Visible;
                SettingsPluginActions.Content = row.Options;
                row.Settings.Content ??= CreatePluginSettings(plugin);
                ShowSummary(plugin);
            }
        }
        RefreshInstalled();
        if (_selectedSettingsPlugin is not null && _inventoryLoaded && !_plugins.Any(p => Path.GetFileName(p.Id) == _selectedSettingsPlugin))
        {
            CloseSettingsPage();
            PluginPageTitle.Text = Loc.T("Plugin unavailable");
            PluginSummary.Visibility = Visibility.Visible;
            PluginSummary.Text = Loc.T("It may have been removed. Go back to see your plugins.");
            PluginIconTile.Visibility = PluginDescription.Visibility = Visibility.Collapsed;
        }
    }

    private bool CanToggle(Plugin plugin) => plugin.RuntimeCanToggle && !_changingPlugin && !_runtime!.CtcVocabulary.Busy && _runtime.CanChangeProvider;
    private bool CanUninstall => !_changingPlugin && _runtime!.CanChangeProvider && !_runtime.Models.Busy && !_runtime.CtcVocabulary.Busy;

    // The plugin whose model hears the user when a dictation starts now.
    private bool Dictates(string id) => _runtime is { ActiveModelId: not null } runtime
        && (runtime.UsesRegistryProvider ? runtime.PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => LocalDictationSession.SessionProviderId(provider.SelectionId) == runtime.ActiveProviderId)?.PluginId
            : LocalTranscriptionPlugin.PluginId) == id;

    // The version and who made it. A module's engine is part of the app; the app's version would only repeat the app's own.
    private string? Origin(Plugin plugin) => _runtime!.ModuleEngine(Path.GetFileName(plugin.Id)) is not null ? null
        : string.IsNullOrWhiteSpace(plugin.Author) ? Loc.T("Version {0}", plugin.Version) : Loc.T("Version {0}", plugin.Version) + " · " + plugin.Author;

    // How many languages the models of the plugin know.
    private string Languages(string id)
    {
        // Its page asks for the languages.
        if (_runtime!.PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => provider.PluginId == id) is { ModelsAreLanguagePacks: true } packs)
            return packs.SupportsStreaming ? Loc.T("Writes while you speak") : "";
        var counts = (id == LocalTranscriptionPlugin.PluginId ? _runtime!.Models.Models.Select(state => state.Model)
            : _runtime!.PluginRuntime.TranscriptionProviders.Where(provider => provider.PluginId == id).SelectMany(provider => provider.Models))
            .Select(model => model.LanguageCount).Where(count => count > 1).Distinct().ToArray();
        return counts.Length switch { 0 => "", 1 => Loc.T("{0} languages", counts[0]), _ => Loc.T("Up to {0} languages", counts.Max()) };
    }

    // How the plugin stands when it does not just work, where it works, and its languages. The page carries a full reason.
    private void ShowSummary(Plugin plugin)
    {
        PluginSummary.Text = string.Join(" · ", new[]
        {
            // While a profile is edited, the status would describe the default provider instead.
            OpenSettings?.EditsProfiles == true || plugin.Enabled && plugin.Status == Loc.T("Ready") ? "" : plugin.Status,
            PluginTexts.Place(plugin.Locality), Languages(Path.GetFileName(plugin.Id))
        }.Where(part => !string.IsNullOrWhiteSpace(part)));
        PluginSummary.Visibility = PluginSummary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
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
        _profileLayout = profile;
        if (_plugins.FirstOrDefault(plugin => Path.GetFileName(plugin.Id) == _selectedSettingsPlugin) is { } shown) ShowSummary(shown);
        PluginContentScroll.VerticalScrollMode = profile ? ScrollMode.Disabled : ScrollMode.Auto;
        PluginContentScroll.VerticalScrollBarVisibility = profile ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private SettingsRow CreateSettingsRow(Plugin plugin)
    {
        var page = new Border { HorizontalAlignment = HorizontalAlignment.Stretch };
        var body = new Grid { RowSpacing = 8 };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var used = PluginMarks.Used(Loc.T("Used for dictation"));
        used.Margin = new Thickness(0, 0, 4, 0);
        var enable = Look.Button(Loc.T("Enable"), "PrimaryButtonStyle");
        var update = Look.Button(Loc.T("Update"), "SecondaryButtonStyle");
        AutomationProperties.SetName(update, Loc.T("Update plugin"));
        Func<IEnumerable<EntryActionMenu.Action>>? menu = null;
        var more = PluginMarks.More(() => menu?.Invoke() ?? []);
        AutomationProperties.SetAutomationId(more, "PluginActions");
        foreach (var part in new UIElement[] { used, update, enable, more }) options.Children.Add(part);
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        body.Children.Add(message);
        var settings = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        Grid.SetRow(settings, 1);
        body.Children.Add(settings); page.Child = body;
        var row = new SettingsRow(plugin, page, used, enable, update, more, settings, options);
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
        Task Toggle() => Run(() => _management!.SetEnabledAsync(row.Plugin.Id, !row.Plugin.Enabled));
        enable.Click += async (_, _) =>
        {
            var state = enable.FocusState;
            await Toggle();
            if (state != FocusState.Unfocused && enable.Visibility == Visibility.Collapsed) more.Focus(state);
        };
        update.Click += async (_, _) => await Run(async () => { await _runtime!.Packages.Updates.UpdateAsync(Path.GetFileName(row.Plugin.Id)); return PluginUpdateStatus.Text(_runtime.Packages.Updates); });
        menu = () => MenuOf(row.Plugin);
        IEnumerable<EntryActionMenu.Action> MenuOf(Plugin current)
        {
            if (current.Enabled) yield return new(Loc.T("Disable"), async () => await Toggle(), CanToggle(current));
            // A module's engine is part of TypeWhisper: it can be turned off, not uninstalled.
            if (!_runtime!.PluginRuntime.IsBuiltIn(Path.GetFileName(current.Id))) yield return new(Loc.T("Uninstall…"), async () => await Uninstall(), CanUninstall);
            if (Origin(current) is { } origin) yield return new(origin, () => { }) { Information = true };
        }
        async Task Uninstall()
        {
            if (await Dialogs.ConfirmAsync(this, Loc.T("Uninstall {0}?", row.Plugin.Title),
                Loc.T("Your API key, preferences and downloaded models will be kept."), Loc.T("Uninstall"), destructive: true))
                await Run(() => _runtime!.UninstallPluginAsync(Path.GetFileName(row.Plugin.Id)));
        }
        return row;
    }

    private void SelectSettingsPlugin(string pluginId)
    {
        _selectedSettingsPlugin = Path.GetFileName(pluginId);
        ListPlugins(false);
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

    private sealed class SettingsRow(Plugin plugin, Border page, StackPanel used, HandCursorButton enable,
        HandCursorButton update, HandCursorButton more, ContentControl settings, StackPanel options)
    {
        internal Plugin Plugin = plugin;
        internal readonly Border Page = page;
        internal readonly StackPanel Used = used;
        internal readonly HandCursorButton Enable = enable, Update = update, More = more;
        internal readonly ContentControl Settings = settings;
        internal readonly StackPanel Options = options;
    }
}
