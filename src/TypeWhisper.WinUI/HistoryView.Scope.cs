using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Core.Models;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The line above the list: which entries it shows, and what narrows them down.
public sealed partial class HistoryView
{
    private readonly TextBlock _scopeName = Text("", 14, bold: true), _scopeCount = Text("", 12, muted: true), _filterName = Text("", 13, muted: true);
    private readonly HandCursorButton _scopeButton = HeaderButton(), _filterButton = HeaderButton(), _newButton = HeaderButton();
    private HistoryScope _scope = HistoryScope.All;
    private HistoryDateRange _range = HistoryDateRange.AllTime;
    private string? _app;
    private HistorySort _sort = HistorySort.NewestFirst;

    private static HandCursorButton HeaderButton()
    {
        var button = Look.Button("", "IconButtonStyle");
        button.MinHeight = 32; button.MinWidth = 0; button.Padding = new Thickness(8, 4, 8, 4);
        return button;
    }

    private Grid BuildListHeader()
    {
        _scopeName.TextWrapping = _scopeCount.TextWrapping = _filterName.TextWrapping = TextWrapping.NoWrap;
        _scopeName.TextTrimming = _filterName.TextTrimming = TextTrimming.CharacterEllipsis;
        _filterName.MaxWidth = 110;
        _filterButton.Content = Line(_filterName, Chevron());
        _scopeButton.Content = Line(_scopeName, _scopeCount, Chevron());
        _newButton.Content = Line(new TypeWhisperGlyph { Kind = "add", Width = 14, Height = 14 });
        AutomationProperties.SetAutomationId(_scopeButton, "HistoryScope"); AutomationProperties.SetAutomationId(_filterButton, "HistoryFilter");
        _scopeButton.Flyout = Menu(FillScopes);
        _filterButton.Flyout = Menu(FillFilters);
        _newButton.Click += (_, _) => { if (_group is { } group) StartGroupEntry(group); };
        var header = new Grid { Padding = new Thickness(16, 8, 8, 0), ColumnSpacing = 4 };
        header.ColumnDefinitions.Add(new()); header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _scopeButton.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(_filterButton, 1); Grid.SetColumn(_newButton, 1);
        header.Children.Add(_scopeButton); header.Children.Add(_filterButton); header.Children.Add(_newButton);
        return header;

        static TypeWhisperGlyph Chevron() => new() { Kind = "chevron-down", Width = 10, Height = 10, Foreground = Look.Brush("MutedBrush"), VerticalAlignment = VerticalAlignment.Center };
        static StackPanel Line(params UIElement[] parts)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var part in parts) { ((FrameworkElement)part).VerticalAlignment = VerticalAlignment.Center; line.Children.Add(part); }
            return line;
        }
    }

    // Filled when it opens, with the counts of that moment. A menu without any item never opens.
    private static MenuFlyout Menu(Action<MenuFlyout> fill)
    {
        var menu = new MenuFlyout { Items = { new MenuFlyoutItem() } };
        menu.Opening += (_, _) => { menu.Items.Clear(); fill(menu); };
        return menu;
    }

    private void ShowHeader()
    {
        _scopeName.Text = _group?.Title ?? ScopeTitle(_scope);
        _scopeCount.Text = _loading || _group is not null ? "" : _visible.Count.ToString("N0");
        var name = _group?.Title ?? ScopeTitle(_scope);
        AutomationProperties.SetName(_scopeButton, _loading || _group is not null ? name : Loc.T("{0}, {1} entries", name, _visible.Count));
        var filtered = _range != HistoryDateRange.AllTime || _app is not null || _sort != HistorySort.NewestFirst;
        _filterName.Text = _app ?? (_range != HistoryDateRange.AllTime ? RangeName(_range) : _sort != HistorySort.NewestFirst ? SortName(_sort) : Loc.T("All Apps"));
        _filterName.Foreground = Look.Brush(filtered ? "AccentBrush" : "MutedBrush");
        AutomationProperties.SetName(_filterButton, Loc.T("Filter history")); AutomationProperties.SetItemStatus(_filterButton, _filterName.Text);
        ToolTipService.SetToolTip(_filterButton, Loc.T("Filter history"));
        _filterButton.Visibility = _group is null ? Visibility.Visible : Visibility.Collapsed;
        _newButton.Visibility = _group?.CreateNew is null ? Visibility.Collapsed : Visibility.Visible;
        if (_group is not { } group) return;
        AutomationProperties.SetName(_newButton, NewTitle(group)); ToolTipService.SetToolTip(_newButton, NewTitle(group));
    }

    private void FillScopes(MenuFlyout menu)
    {
        void Add(string name, int count, bool selected, Action choose, double indent = 0)
        {
            var item = new RadioMenuFlyoutItem { Text = name, GroupName = "scope", IsChecked = selected, KeyboardAcceleratorTextOverride = count > 0 ? count.ToString("N0") : "" };
            if (indent > 0) item.Padding = new Thickness(11 + indent, 8, 11, 9);
            AutomationProperties.SetName(item, count > 0 ? Loc.T("{0}, {1} entries", name, count) : name);
            item.Click += (_, _) => choose();
            menu.Items.Add(item);
        }
        // While a module's group is chosen, none of the scopes is.
        var scope = _group is null ? _scope : null;
        foreach (var mailbox in new[] { HistoryMailbox.All, HistoryMailbox.Inbox, HistoryMailbox.WithAudio, HistoryMailbox.Failed })
            Add(ScopeTitle(new(mailbox)), _records.Count(record => HistoryWorkspace.InMailbox(record, mailbox)), scope?.Mailbox == mailbox, () => SelectScope(new(mailbox)));
        menu.Items.Add(new MenuFlyoutSeparator());
        var localId = LocalDeviceId();
        var local = _records.Where(record => HistoryWorkspace.IsLocal(record, localId)).ToArray();
        Add(Loc.T("This PC"), local.Length, scope is { Mailbox: null, Source: null, Device: null }, () => SelectScope(new(null)));
        foreach (var source in new[] { "dictation", "recording", "file", "other" })
            if (local.Count(record => HistoryWorkspace.SourceOf(record) == source) is > 0 and var count)
                Add(SourceName(source), count, scope is { Mailbox: null, Device: null } && scope.Source == source, () => SelectScope(new(null, source)), indent: 16);
        // Devices known from the sync folder, even before any of their entries arrived.
        var remote = _records.Where(record => !HistoryWorkspace.IsLocal(record, localId)).GroupBy(record => record.OriginDeviceId!)
            .ToDictionary(group => group.Key, group => (Count: group.Count(), Platform: group.First().OriginPlatform));
        foreach (var (id, device) in Devices())
            if (id != localId && !id.StartsWith("transport:", StringComparison.Ordinal)) remote.TryAdd(id, (0, device.Platform));
        foreach (var (id, device) in remote.OrderBy(pair => DeviceName(pair.Key, pair.Value.Platform), StringComparer.CurrentCultureIgnoreCase))
            Add(DeviceName(id, device.Platform), device.Count, scope?.Device == id, () => SelectScope(new(null, Device: id)));
        var groups = SidebarGroups.Where(IsShown).ToArray();
        if (groups.Length > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var group in groups) Add(group.Title, EntriesOf(group).Count, ReferenceEquals(_group, group), () => OpenGroup(group));
    }

    private void FillFilters(MenuFlyout menu)
    {
        void Add(MenuFlyoutSubItem list, string name, string group, bool selected, Action choose)
        {
            var item = new RadioMenuFlyoutItem { Text = name, GroupName = group, IsChecked = selected };
            item.Click += (_, _) => { choose(); _ = RefilterAsync(); };
            list.Items.Add(item);
        }
        var apps = new MenuFlyoutSubItem { Text = Loc.T("App") };
        Add(apps, Loc.T("All Apps"), "app", _app is null, () => _app = null);
        foreach (var app in HistoryWorkspace.Apps(_records)) Add(apps, app, "app", string.Equals(_app, app, StringComparison.OrdinalIgnoreCase), () => _app = app);
        var dates = new MenuFlyoutSubItem { Text = Loc.T("Date") };
        foreach (var range in new[] { HistoryDateRange.AllTime, HistoryDateRange.Last7Days, HistoryDateRange.Last30Days, HistoryDateRange.Last90Days })
            Add(dates, RangeName(range), "date", _range == range, () => _range = range);
        var sort = new MenuFlyoutSubItem { Text = Loc.T("Sort") };
        foreach (var order in new[] { HistorySort.NewestFirst, HistorySort.OldestFirst, HistorySort.Duration, HistorySort.AppName })
            Add(sort, SortName(order), "sort", _sort == order, () => _sort = order);
        menu.Items.Add(apps); menu.Items.Add(dates); menu.Items.Add(sort);
        if (_range == HistoryDateRange.AllTime && _app is null && _sort == HistorySort.NewestFirst) return;
        menu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = Loc.T("Clear Filters") };
        clear.Click += (_, _) => { _sort = HistorySort.NewestFirst; ClearFilters(); };
        menu.Items.Add(clear);
    }

    private void ClearFilters()
    {
        _range = HistoryDateRange.AllTime; _app = null;
        // A search that found nothing here looks through everything next.
        if (_query.Length > 0) _scope = HistoryScope.All;
        _ = RefilterAsync();
    }

    private async void SelectScope(HistoryScope scope)
    {
        if ((scope == _scope && _group is null) || !await CanLeaveAsync()) return;
        LeaveGroup();
        _scope = scope;
        _selection.Clear(); _anchor = null; _follow = true;
        await RefilterAsync();
        _listScroll.ChangeView(null, 0, null, true);
    }

    private static string RangeName(HistoryDateRange range) => range switch
    {
        HistoryDateRange.Last7Days => Loc.T("Last 7 Days"), HistoryDateRange.Last30Days => Loc.T("Last 30 Days"),
        HistoryDateRange.Last90Days => Loc.T("Last 90 Days"), _ => Loc.T("All Time")
    };

    private static string SortName(HistorySort sort) => sort switch
    {
        HistorySort.OldestFirst => Loc.T("Oldest First"), HistorySort.Duration => Loc.T("Duration"),
        HistorySort.AppName => Loc.T("App Name"), _ => Loc.T("Newest First")
    };

    private string ScopeTitle(HistoryScope scope) => scope.Mailbox switch
    {
        HistoryMailbox.Inbox => Loc.T("Inbox"),
        HistoryMailbox.WithAudio => Loc.T("With Audio"),
        HistoryMailbox.Failed => Loc.T("Failed"),
        HistoryMailbox.All => Loc.T("Everything"),
        _ => scope.Device is { } device ? DeviceName(device, _records.FirstOrDefault(record => record.OriginDeviceId == device)?.OriginPlatform)
            : scope.Source is null ? Loc.T("This PC") : SourceName(scope.Source)
    };

    /// <summary>The names of other devices arrived or changed.</summary>
    internal void RefreshDevices() { if (IsLoaded) _ = RefilterAsync(); }

    // Device names as on macOS: the name the device reported, otherwise its platform.
    private string DeviceName(string deviceId, string? platform)
    {
        if (Devices().TryGetValue(deviceId, out var device) && device.Name is { } name) return name;
        return (platform ?? device?.Platform ?? "").ToLowerInvariant() switch
        {
            var value when value.Contains("mac") => "Mac",
            var value when value.Contains("ipad") => "iPad",
            var value when value.Contains("ios") || value.Contains("iphone") || value.Contains("watch") => "iPhone",
            var value when value.Contains("windows") => Loc.T("Windows PC"),
            _ => Loc.T("Device")
        };
    }

    private string OriginName(TranscriptionRecord record) =>
        HistoryWorkspace.IsLocal(record, LocalDeviceId()) ? Loc.T("This PC") : DeviceName(record.OriginDeviceId!, record.OriginPlatform);

    private static string SourceName(string source) => source switch
    {
        "dictation" => Loc.T("Windows Dictation"),
        "recording" => Loc.T("Recorder"),
        "file" => Loc.T("File Transcription"),
        _ => Loc.T("Other")
    };
}
