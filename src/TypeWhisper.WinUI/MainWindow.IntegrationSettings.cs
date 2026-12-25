using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

// The plugins page of the settings window: the installed plugins, the catalog, and one page per plugin.
public sealed partial class MainWindow
{
    private const string InstalledTab = "installed", DiscoverTab = "discover";
    private readonly PluginsView PluginsView = new();
    private readonly MarketplaceView MarketplaceView = new();
    private Grid? _integrationSettingsHost;
    private StackPanel? _integrationHeader;
    private HandCursorButton? _integrationBack;
    private TabBar? _integrationTabs;
    private TextBlock? _integrationTitle;
    private string _pluginQuery = "";
    private bool _discoverSettings;
    private string? _openPlugin;

    private void InitializeIntegrationSettings()
    {
        // These views belong to Settings from creation; no loaded visual parent is required.
        var host = _integrationSettingsHost = new Grid { RowSpacing = 12 };
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var tabs = _integrationTabs = new TabBar { Segmented = true };
        tabs.SetItems([new(InstalledTab, Loc.T("Installed")), new(DiscoverTab, Loc.T("Discover"))], InstalledTab);
        tabs.SelectionChanged += id => _settingsWindow?.ShowCategory(id == DiscoverTab ? SettingsWindow.DiscoverCategory : "Integrations");
        var header = _integrationHeader = new StackPanel { Spacing = 14, Margin = new Thickness(12, 0, 12, 0) };
        header.Children.Add(tabs); header.Children.Add(_integrationTitle = Look.Title(""));
        var back = _integrationBack = Look.Button("← " + SettingsWindow.DisplayName("Integrations"), "QuietButtonStyle", () => NavigateIntegrationSettingsBack());
        back.HorizontalAlignment = HorizontalAlignment.Left; back.Margin = new Thickness(0, 0, 0, 0);
        AutomationProperties.SetName(back, Loc.T("Back to {0}", SettingsWindow.DisplayName("Integrations")));
        AutomationProperties.SetAutomationId(back, "BackToPlugins");
        host.Children.Add(header); host.Children.Add(back);
        MarketplaceView.ClearSearchRequested += (_, _) => { SearchPlugins(""); _settingsWindow?.RefreshSearch(); };
        MarketplaceView.DetailModeChanged += _ => { ShowIntegrationHeader(list: !MarketplaceView.IsDetail); _settingsWindow?.RefreshSearch(); };
        PluginsView.OpenRequested += id => _settingsWindow?.ShowCategory("plugin:" + id);
        PluginsView.DiscoverRequested += () => _settingsWindow?.ShowCategory(SettingsWindow.DiscoverCategory);
        foreach (var view in new FrameworkElement[] { PluginsView, MarketplaceView })
        {
            Grid.SetRow(view, 1);
            host.Children.Add(view);
        }
        PluginsView.Visibility = MarketplaceView.Visibility = Visibility.Collapsed;
        ShowIntegrationHeader(list: true);
    }

    // The list pages have a title and tabs, a page behind them has the way back.
    private void ShowIntegrationHeader(bool list)
    {
        _integrationHeader!.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        _integrationBack!.Visibility = list ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>What the search field in the title bar finds while a list of plugins is shown.</summary>
    private PageSearch? PluginSearch => _openPlugin is not null || _discoverSettings && MarketplaceView.IsDetail ? null
        : new(Loc.T("Search plugins…"), () => _pluginQuery, SearchPlugins, move => { if (_discoverSettings) MarketplaceView.EnterResults(move); else PluginsView.EnterResults(move); });

    private void SearchPlugins(string query)
    {
        _pluginQuery = query;
        if (_discoverSettings) MarketplaceView.Filter(query.Trim());
        else PluginsView.Filter(query);
    }

    private void ShowIntegrationSettings()
    {
        OpenSettings();
        _settingsWindow?.ShowCategory("Integrations");
    }

    private async void ShowIntegrationPage(string category)
    {
        var plugin = category.StartsWith("plugin:", StringComparison.Ordinal) ? category["plugin:".Length..] : null;
        var (left, followFocus) = (_openPlugin, Look.HasFocus(_integrationSettingsHost!));
        _openPlugin = plugin;
        // Without any plugin the list would be empty, so the page starts with what can be installed.
        _discoverSettings = plugin is null && (category == SettingsWindow.DiscoverCategory || !PluginsView.HasInstalled);
        if (_discoverSettings && MarketplaceView.IsDetail && !MarketplaceView.IsInstalling) MarketplaceView.ResetNavigation();
        _integrationTabs!.SetSelected(_discoverSettings ? DiscoverTab : InstalledTab);
        _integrationTitle!.Text = _discoverSettings ? Loc.T("Discover plugins") : Loc.T("Your plugins");
        ShowIntegrationHeader(list: plugin is null && !(_discoverSettings && MarketplaceView.IsDetail));
        _settingsWindow?.RefreshSearch();
        PluginsView.Visibility = _discoverSettings ? Visibility.Collapsed : Visibility.Visible;
        MarketplaceView.Visibility = _discoverSettings ? Visibility.Visible : Visibility.Collapsed;
        // Both pages skip changes while hidden and catch up here.
        if (_discoverSettings) { PluginsView.CloseSettingsPage(); MarketplaceView.Present(_pluginQuery); }
        else if (plugin is null)
        {
            PluginsView.Filter(_pluginQuery);
            var shown = PluginsView.ShowInstalledAsync();
            if (followFocus && left is not null) PluginsView.FocusInstalled(left);
            await shown;
        }
        else
        {
            var shown = PluginsView.OpenProviderSettingsAsync(plugin);
            if (followFocus) _integrationBack!.Focus(FocusState.Programmatic);
            await shown;
        }
    }

    // Esc and the button at the top: from a plugin to the list it was opened from.
    private bool NavigateIntegrationSettingsBack()
    {
        if (_discoverSettings && MarketplaceView.IsDetail) { MarketplaceView.GoBack(); return true; }
        if (_pluginQuery.Length > 0 && _openPlugin is null) { SearchPlugins(""); _settingsWindow?.RefreshSearch(); return true; }
        if (_discoverSettings || _integrationBack!.Visibility == Visibility.Collapsed) return false;
        _settingsWindow?.ShowCategory("Integrations");
        return true;
    }
}
