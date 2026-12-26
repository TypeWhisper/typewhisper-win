using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

// The installed plugins as a list. Each row leads to the page of its plugin.
public sealed partial class PluginsView
{
    private readonly Dictionary<string, LinkRow> _installedRows = [];
    private string[] _installedOrder = [];
    private bool _listsPlugins;
    private string _query = "";

    internal event Action<string>? OpenRequested;
    internal event Action? DiscoverRequested;

    /// <summary>Lists only the plugins that match the text.</summary>
    internal void Filter(string query) { _query = query.Trim(); RefreshInstalled(); }

    /// <summary>Moves on from the search field: an arrow key into the list, Enter to the first plugin found.</summary>
    internal void EnterResults(int move)
    {
        if (_installedOrder.Length == 0) return;
        var first = _installedRows.First();
        if (move == 0) OpenRequested?.Invoke(Path.GetFileName(first.Key));
        else first.Value.Focus(FocusState.Keyboard);
    }

    /// <summary>Whether there is something to list. Unknown while the plugins are still being read, which counts as yes.</summary>
    internal bool HasInstalled => !_inventoryLoaded || _plugins.Count > 0;

    /// <summary>Shows the list instead of one plugin's page.</summary>
    internal async Task ShowInstalledAsync()
    {
        CloseSettingsPage();
        ListPlugins(true);
        if (_pageRefresh.OnShown() && _management is not null) { BuildPlugins(); UpdateUpdateAction(); }
        RefreshInstalled();
        await RefreshRuntimeAsync();
    }

    /// <summary>Puts the focus back on the row of a plugin whose page was just left.</summary>
    internal void FocusInstalled(string id)
    {
        if (_installedRows.FirstOrDefault(row => Path.GetFileName(row.Key) == id).Value is not { } row) return;
        InstalledScroll.UpdateLayout();
        row.Focus(FocusState.Programmatic);
    }

    private void ListPlugins(bool list)
    {
        _listsPlugins = list;
        InstalledScroll.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        PluginHeader.Visibility = PluginContentScroll.Visibility = list ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshInstalled()
    {
        if (!_listsPlugins || !_inventoryLoaded) return;
        var plugins = _plugins.Where(plugin => plugin.Title.Contains(_query, StringComparison.CurrentCultureIgnoreCase) || plugin.Description.Contains(_query, StringComparison.CurrentCultureIgnoreCase)).OrderBy(plugin => plugin.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        // The rows stay while only what they say changes, so a click or the focus is never lost.
        var order = plugins.Select(plugin => plugin.Id + "\t" + plugin.Title).ToArray();
        if (!order.SequenceEqual(_installedOrder) || InstalledList.Children.Count == 0)
        {
            _installedOrder = order;
            _installedRows.Clear();
            InstalledList.Children.Clear();
            var rows = new SettingsRows();
            foreach (var plugin in plugins)
            {
                var id = Path.GetFileName(plugin.Id);
                var row = new LinkRow(LinkRow.PluginIcon(id), plugin.Title);
                AutomationProperties.SetAutomationId(row, "Plugin " + id);
                row.Click += (_, _) => OpenRequested?.Invoke(id);
                _installedRows.Add(plugin.Id, row);
                rows.Add(row);
            }
            InstalledList.Children.Add(plugins.Length > 0 ? rows : NothingListed());
        }
        foreach (var plugin in plugins)
            _installedRows[plugin.Id].State(string.Join(" · ", new[] { plugin.Status, PluginTexts.Place(plugin.Locality) }.Where(part => part.Length > 0)), plugin.NeedsAttention);
    }

    private StackPanel NothingListed()
    {
        var empty = new StackPanel { Spacing = 14, Margin = new Thickness(0, 60, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        var text = Look.Text(_plugins.Count > 0 ? Loc.T("None of your plugins matches.") : Loc.T("No plugins are installed yet."), "MutedBrush");
        text.HorizontalAlignment = HorizontalAlignment.Center;
        var discover = Look.Button(Loc.T("Discover plugins"), "PrimaryButtonStyle", () => DiscoverRequested?.Invoke());
        discover.HorizontalAlignment = HorizontalAlignment.Center;
        empty.Children.Add(text); empty.Children.Add(discover);
        return empty;
    }
}
