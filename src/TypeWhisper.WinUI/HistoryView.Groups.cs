using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.ModuleKit;

namespace TypeWhisper.WinUI;

// Groups that modules add to the history. While one is chosen, the list shows its entries and the detail pane the
// module's view of the chosen entry.
public sealed partial class HistoryView
{
    private ModuleHistorySidebarGroup? _group;
    private string? _groupEntry;
    // Whether the chosen entry was listed; an entry that was listed and no longer is was deleted.
    private bool _groupEntryListed;
    private IReadOnlyList<ModuleHistorySidebarEntry> _groupEntries = [];
    // The group and entry whose view the detail pane shows, so a refresh keeps the view and its state.
    private (string Group, string? Entry)? _groupView;

    private static IReadOnlyList<ModuleHistorySidebarGroup> SidebarGroups => HostModules.ActiveCatalog.HistorySidebarGroups;

    /// <summary>Whether a module's view is shown, which takes its own text.</summary>
    internal bool ShowsModule => _group is not null;

    private void GroupChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (!IsLoaded) return;
        if (_group is { } group && !IsShown(group)) { LeaveGroup(); _follow = true; }
        else if (_group is null) { SizeList(); return; }
        _ = RefilterAsync();
    });

    private static void ReportGroupFailure(ModuleHistorySidebarGroup group, string stage, Exception ex) =>
        AppDiagnostics.WriteFailure($"modules.history-group.{stage}.failed id={group.Id}", ex);

    private static bool IsShown(ModuleHistorySidebarGroup group)
    {
        try { return group.IsVisible?.Invoke() ?? true; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportGroupFailure(group, "visible", ex);
            return false;
        }
    }

    private static IReadOnlyList<ModuleHistorySidebarEntry> EntriesOf(ModuleHistorySidebarGroup group) => TryEntriesOf(group) ?? [];

    // Null when the module could not list its entries, which says nothing about whether an entry still exists.
    private static IReadOnlyList<ModuleHistorySidebarEntry>? TryEntriesOf(ModuleHistorySidebarGroup group)
    {
        try { return [.. (group.Entries() ?? []).Where(entry => entry is not null && !string.IsNullOrEmpty(entry.Id))]; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportGroupFailure(group, "entries", ex);
            return null;
        }
    }

    private static string NewTitle(ModuleHistorySidebarGroup group) => string.IsNullOrWhiteSpace(group.NewTitle) ? Loc.T("New") : group.NewTitle;
    private static string TitleOf(ModuleHistorySidebarEntry entry) => entry.Title.Length == 0 ? Loc.T("Untitled") : entry.Title;

    // Chooses the group with its newest entry, or with a new one while it has none.
    private async void OpenGroup(ModuleHistorySidebarGroup group)
    {
        if (ReferenceEquals(group, _group) || !await CanLeaveAsync()) return;
        StopAudioPlayback();
        _group = group; _groupView = null;
        _selection.Clear(); _anchor = null;
        if (_query.Length > 0) { _query = ""; _beforeSearch = null; SearchCleared?.Invoke(); }
        Notify("");
        var entries = EntriesOf(group);
        _groupEntry = entries.FirstOrDefault()?.Id;
        _groupEntryListed = _groupEntry is not null;
        if (entries.Count == 0 && group.CreateNew is not null) StartGroupEntry(group);
        else _ = RefilterAsync();
    }

    // Starts a new entry and opens it.
    private void StartGroupEntry(ModuleHistorySidebarGroup group)
    {
        string? id = null;
        try { id = group.CreateNew?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportGroupFailure(group, "new", ex); }
        if (id is not null)
        {
            // The module may list it only once it holds something; a refresh then keeps it chosen.
            _groupView = null;
            _groupEntry = id;
            _groupEntryListed = EntriesOf(group).Any(entry => entry.Id == id);
            Notify("");
        }
        _ = RefilterAsync();
    }

    /// <summary>Leaves a module's view, so that a new dictation can show its text.</summary>
    internal void ShowEntries()
    {
        if (_group is null) return;
        LeaveGroup();
        _ = RefilterAsync();
    }

    // Back to the history's own scopes; the caller draws again.
    private void LeaveGroup()
    {
        if (_group is null) return;
        _group = null; _groupEntry = null; _groupEntryListed = false; _groupEntries = []; _groupView = null;
        _detailHost.Child = null; _shownDetail = null;
    }

    private void RefilterGroup(ModuleHistorySidebarGroup group)
    {
        var listed = TryEntriesOf(group);
        // Only a list the module could give tells that the chosen entry is gone; after a failure its view stays.
        if (_groupEntry is { } chosen && listed is not null)
        {
            var isListed = listed.Any(entry => entry.Id == chosen);
            // Deleted, also by the module itself: the view goes with it.
            if (_groupEntryListed && !isListed) _groupEntry = null;
            _groupEntryListed = isListed;
        }
        _groupEntries = [.. (listed ?? []).Where(entry => _query.Length == 0 || entry.Title.Contains(_query, StringComparison.CurrentCultureIgnoreCase)
            || entry.Subtitle?.Contains(_query, StringComparison.CurrentCultureIgnoreCase) == true)];
        _lines = []; _visible = [];
        _index.Clear();
        SizeList();
        ShowHeader();
        var rows = new List<LongListRow>();
        foreach (var entry in _groupEntries)
        {
            _index[entry.Id] = rows.Count;
            var when = FlyoutContents.When(entry.Date.UtcDateTime, DateTimeOffset.Now, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture);
            var where = string.Join(" · ", new[] { when, entry.Subtitle }.Where(part => !string.IsNullOrWhiteSpace(part)));
            rows.Add(new([entry.Id, TitleOf(entry), where], (_, _) => Keep(new HistoryRow(entry.Id, "", TitleOf(entry), where, [], () => SelectGroupEntry(group, entry.Id)) { ContextFlyout = GroupMenu(group, entry) })));
        }
        Show(rows);
        _listEmpty.Child = rows.Count > 0 ? null : EmptyState("file", _query.Length > 0 ? Loc.T("No Results") : group.Title, "");
        ShowGroupDetail(group);
    }

    private MenuFlyout? GroupMenu(ModuleHistorySidebarGroup group, ModuleHistorySidebarEntry entry)
    {
        if (group.Delete is null) return null;
        var delete = new MenuFlyoutItem { Text = Loc.T("Delete…"), Icon = new FontIcon { Glyph = "\uE74D" } };
        delete.Click += (_, _) => _ = DeleteGroupEntryAsync(group, entry);
        return new MenuFlyout { Items = { delete } };
    }

    private void SelectGroupEntry(ModuleHistorySidebarGroup group, string id, bool focus = false)
    {
        if (!ReferenceEquals(group, _group)) return;
        if (id != _groupEntry || _groupView is null)
        {
            _groupEntry = id; _groupEntryListed = true;
            Notify("");
            PaintSelection();
            ShowGroupDetail(group);
        }
        if (focus) BringIntoView(id, focus: true);
    }

    private void MoveGroupSelection(ModuleHistorySidebarGroup group, int offset)
    {
        if (_groupEntries.Count == 0) return;
        var index = _groupEntry is { } chosen ? _groupEntries.ToList().FindIndex(entry => entry.Id == chosen) : -1;
        index = index < 0 ? (offset > 0 ? 0 : _groupEntries.Count - 1) : Math.Clamp(index + offset, 0, _groupEntries.Count - 1);
        SelectGroupEntry(group, _groupEntries[index].Id, focus: true);
    }

    private void ShowGroupDetail(ModuleHistorySidebarGroup group)
    {
        if (_groupView is { } shown && shown.Group == group.Id && shown.Entry == _groupEntry) return;
        _groupView = (group.Id, _groupEntry);
        _shownDetail = null; _editor = null; _editing = false;
        if (_groupEntry is not { } id)
        {
            _detailHost.Child = EmptyState("file", Loc.T("Select an Entry"), Loc.T("Choose an entry to open it."));
            return;
        }
        try { _detailHost.Child = group.CreateView(id); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportGroupFailure(group, "view", ex);
            _detailHost.Child = EmptyState("info", Loc.T("Entry Unavailable"), Loc.T("This entry could not be shown."));
            // The next refresh tries again; only a view that was created is kept.
            _groupView = null;
        }
    }

    private async Task DeleteGroupEntryAsync(ModuleHistorySidebarGroup group, ModuleHistorySidebarEntry entry)
    {
        if (group.Delete is not { } delete || !await AskAsync(Loc.T("Delete this entry?"), Loc.T("“{0}” is removed from this PC. This cannot be undone.", TitleOf(entry)))) return;
        // The entry that takes the deleted one's place in the list, or the one above it at the end.
        var entries = _groupEntries.Select(listed => listed.Id).ToList();
        var index = entries.IndexOf(entry.Id);
        var neighbor = index < 0 ? null : index + 1 < entries.Count ? entries[index + 1] : index > 0 ? entries[index - 1] : null;
        bool deleted;
        try { deleted = delete(entry.Id); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportGroupFailure(group, "delete", ex);
            deleted = false;
        }
        Notify(deleted ? Loc.T("Entry deleted.") : Loc.T("The entry could not be deleted."));
        if (!ReferenceEquals(group, _group)) return;
        if (deleted && entry.Id == _groupEntry) { _groupEntry = neighbor; _groupEntryListed = neighbor is not null; }
        await RefilterAsync();
        // The row whose menu or key deleted it is gone; the keyboard stays in the list.
        if (deleted && neighbor is not null) BringIntoView(neighbor, focus: true);
    }
}
