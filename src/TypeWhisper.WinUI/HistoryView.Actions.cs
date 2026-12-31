using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Core.Models;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What can be done with entries: copy, export, complete, delete, run a workflow and learn a word.
public sealed partial class HistoryView
{
    private static (string Name, string Extension)[] ExportFormats => [("Markdown", ".md"), (Loc.T("Plain Text"), ".txt"), ("JSON", ".json")];
    // One menu for all rows. It asks which row it opened on, so a long list does not carry a menu per row.
    private readonly MenuFlyout _rowMenu;

    private TranscriptionRecord[] SelectedRecords()
    {
        if (_selection is [var only]) return Find(only) is { } record ? [record] : [];
        var byId = new Dictionary<string, TranscriptionRecord>(StringComparer.Ordinal);
        foreach (var record in _records) byId.TryAdd(record.Id, record);
        if (Unsaved is { } unsaved) byId[unsaved.Id] = unsaved;
        // In the order of the list, whichever end the user started from.
        var order = _index;
        return [.. _selection.Select(id => byId.GetValueOrDefault(id)).OfType<TranscriptionRecord>().OrderBy(record => order.GetValueOrDefault(record.Id, int.MaxValue))];
    }

    private MenuFlyout BuildRowMenu()
    {
        MenuFlyout menu = null!;
        menu = Menu(_ =>
        {
            if (menu.Target is not HistoryRow row || Find(row.Id) is not { } record) return;
            // The menu acts on the row it was opened on, or on the whole selection when that row is part of it.
            FillMenu(menu, _selection.Count > 1 && _selection.Contains(record.Id) ? SelectedRecords() : [record], detail: false);
        });
        return menu;
    }

    private static MenuFlyoutItem MenuItem(string text, Action click)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => click();
        return item;
    }

    private void FillMenu(MenuFlyout menu, TranscriptionRecord[] records, bool detail)
    {
        if (!detail) menu.Items.Add(MenuItem(Loc.T("Copy"), () => Copy(records)));
        if (records is [var only] && only.Id == Unsaved?.Id) { menu.Items.Add(MenuItem(Loc.T("Remove"), _dictated.Clear)); return; }
        var export = new MenuFlyoutSubItem { Text = Loc.T("Export as…") };
        foreach (var (label, extension) in ExportFormats) export.Items.Add(MenuItem(label, () => _ = ExportAsync(extension, records)));
        menu.Items.Add(export);
        if (records is [{ AudioFileName: { Length: > 0 } } heard]) menu.Items.Add(MenuItem(Loc.T("Show audio in folder"), () => _ = ShowAudioAsync(heard.Id)));
        if (records.Any(item => item.InboxState == HistoryWorkspace.InboxOpen)) menu.Items.Add(MenuItem(Loc.T("Mark Complete"), () => _ = SetInboxAsync(true, records)));
        if (records.Any(item => item.InboxState == HistoryWorkspace.InboxCompleted)) menu.Items.Add(MenuItem(Loc.T("Reopen"), () => _ = SetInboxAsync(false, records)));
        foreach (var (action, state) in ModuleRecordActionState.Offered(HostModules.ActiveCatalog.RecordActions, ModuleRecordInfos(records), AppDiagnostics.WriteFailure))
        {
            var item = MenuItem(state.Title, () => RunModuleAction(action, records));
            item.IsEnabled = state.Enabled; item.Icon = new FontIcon { Glyph = action.Glyph };
            if (state.Help is { } help) { ToolTipService.SetToolTip(item, help); AutomationProperties.SetHelpText(item, help); }
            menu.Items.Add(item);
        }
        if (detail) return;
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem(records.Length > 1 ? Loc.T("Delete {0} Entries…", records.Length) : Loc.T("Delete…"), () => _ = DeleteSelectionAsync(records)));
    }

    private static ModuleRecordInfo[] ModuleRecordInfos(IEnumerable<TranscriptionRecord> records) =>
        records.Select(ModuleHistoryReading.ToRecordInfo).ToArray();

    private static void RunModuleAction(ModuleRecordAction action, TranscriptionRecord[] records) =>
        ModuleRecordActionState.Perform(action, records.Select(record => record.Id).ToArray(), AppDiagnostics.WriteFailure);

    // One entry is copied the way it is shown, with unsaved edits or as it was spoken.
    private void CopySelection()
    {
        var records = SelectedRecords();
        if (records is [var record] && (_editor is not null || _detailMode == "original")) CopyText(_editor?.Text ?? record.RawText, 1);
        else Copy(records);
    }

    private void Copy(TranscriptionRecord[] records)
    {
        if (records.Length > 0) CopyText(string.Join("\n\n", records.Select(record => record.DisplayText)), records.Length);
    }

    private async void CopyText(string text, int entries) => Notify(!await ClipboardText.TrySetAsync(text) ? Loc.T("The clipboard is busy. Try copying again.")
        : entries == 1 ? Loc.T("Copied to the clipboard.") : Loc.T("Copied {0} entries to the clipboard.", entries));

    private void FillWorkflows(MenuFlyout menu, TranscriptionRecord record)
    {
        var workflows = Workflows();
        foreach (var item in workflows)
        {
            // The workflow gets the words as they were spoken: that is what another workflow would have got.
            var entry = MenuItem(item.Workflow.Name, () => RunWorkflow?.Invoke(item.Workflow, string.IsNullOrWhiteSpace(record.RawText) ? record.DisplayText : record.RawText));
            AutomationProperties.SetHelpText(entry, item.Subtitle);
            menu.Items.Add(entry);
        }
        if (workflows.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = Loc.T("No workflow can change text yet"), IsEnabled = false });
    }

    // The word goes into the dictionary, and with what was recognized instead of it, also into the corrections.
    private async Task TeachWordAsync()
    {
        if (_dialogOpen) return;
        var marked = _text?.SelectedText.Trim() ?? "";
        if (marked.Length > 160 || marked.Contains('\n') || marked.Contains('\r')) marked = "";
        var wrong = Field(Loc.T("TypeWhisper wrote"), marked);
        var right = Field(Loc.T("It should be"), "");
        var hint = Look.Caption(Loc.T("Leave the first field empty for a word that TypeWhisper should just know."));
        var error = Look.Caption("", "DangerBrush"); error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(error, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var body = new StackPanel { Spacing = 14, Width = 380, Children = { wrong, right, hint, error } };
        var dialog = new ContentDialog { Title = Loc.T("Teach a word"), Content = body, PrimaryButtonText = Loc.T("Save"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false };
        right.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = right.Text.Trim().Length > 0;
        dialog.Opened += (_, _) => (marked.Length > 0 ? right : wrong).Focus(FocusState.Programmatic);
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var problem = Learn(wrong.Text.Trim(), right.Text.Trim());
            if (problem is null) return;
            args.Cancel = true;
            error.Text = problem; error.Visibility = Visibility.Visible;
            Look.Announce(error);
        };
        _dialogOpen = true;
        ContentDialogResult result;
        try { result = await Dialogs.ShowAsync(this, dialog); }
        finally { _dialogOpen = false; }
        if (result != ContentDialogResult.Primary) return;
        WordLearned?.Invoke();
        Notify(Loc.T("Learned. TypeWhisper uses it from the next dictation on."));

        static TextBox Field(string name, string text)
        {
            var field = new TextBox { Header = name, Text = text, MaxLength = 160 };
            AutomationProperties.SetName(field, name);
            return field;
        }
    }

    /// <summary>Raised after a word was saved to the dictionary.</summary>
    internal event Action? WordLearned;

    private static string? Learn(string wrong, string right)
    {
        var dictionary = new Lexicon(DictationDictionarySnapshot.StoragePath);
        if (wrong.Length > 0 && !wrong.Equals(right, StringComparison.OrdinalIgnoreCase)) return dictionary.SaveSuggestedAliases(right, [wrong]);
        // Only the capitals are wrong, so there is a correction from one to the other but no second word.
        if (wrong.Length > 0 && wrong != right) return dictionary.Save(new(Guid.NewGuid(), LexiconKind.Correction, wrong, right));
        return dictionary.Save(new(Guid.NewGuid(), LexiconKind.Word, right));
    }

    private async Task SetInboxAsync(bool completed, TranscriptionRecord[]? records = null)
    {
        var ids = (records ?? SelectedRecords()).Select(record => record.Id).ToArray();
        if (ids.Length == 0) return;
        try
        {
            var changed = await _actions.SetInboxCompletedAsync(ids, completed);
            Notify(changed == 0 ? Loc.T("Nothing to change.") : completed
                ? changed == 1 ? Loc.T("Marked 1 entry complete.") : Loc.T("Marked {0} entries complete.", changed)
                : changed == 1 ? Loc.T("Reopened 1 entry.") : Loc.T("Reopened {0} entries.", changed));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("history.inbox.failed", ex);
            Notify(Loc.T("The Inbox change could not be saved. Try again."));
        }
        await RefreshAsync();
    }

    private async Task ExportAsync(string extension, TranscriptionRecord[]? records = null)
    {
        var ids = (records ?? SelectedRecords()).Select(record => record.Id).ToArray();
        if (ids.Length == 0 || XamlRoot is not { } root) return;
        try
        {
            var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(root.ContentIslandEnvironment.AppWindowId)
            {
                SuggestedStartLocation = Microsoft.Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary, SuggestedFileName = ids.Length == 1 ? "transcript" : "history-selection",
                Title = ids.Length == 1 ? Loc.T("Export transcript") : Loc.T("Export {0} entries", ids.Length)
            };
            picker.FileTypeChoices.Add(extension switch { ".txt" => Loc.T("Plain Text"), ".json" => "JSON", _ => "Markdown" }, new List<string> { extension });
            if (await picker.PickSaveFileAsync() is not { } file) return;
            await _actions.ExportFileAsync(ids, file.Path);
            Notify(ids.Length == 1 ? Loc.T("Transcript exported.") : Loc.T("Exported {0} entries.", ids.Length));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("history.export.failed", ex);
            Notify(Loc.T("Export failed. Choose a writable location and try again."));
        }
    }

    private async Task<bool> AskAsync(string title, string message)
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        try { return await Dialogs.ConfirmAsync(this, title, message, Loc.T("Delete"), destructive: true); }
        finally { _dialogOpen = false; }
    }

    private async Task DeleteSelectionAsync(TranscriptionRecord[]? records = null)
    {
        records ??= SelectedRecords();
        if (records is [var unsaved] && unsaved.Id == Unsaved?.Id) { _dictated.Clear(); return; }
        var ids = records.Select(record => record.Id).Where(id => id != Unsaved?.Id).ToArray();
        if (ids.Length == 0 || !await AskAsync(ids.Length == 1 ? Loc.T("Delete this entry?") : Loc.T("Delete {0} entries?", ids.Length),
            Loc.T("The transcript and any saved audio are removed from this PC. This cannot be undone."))) return;
        // A row deleted from its menu can differ from the entry whose audio is playing.
        if (_playerId is { } playing && ids.Contains(playing)) StopAudioPlayback();
        var inList = Look.HasFocus(_listScroll) || _selection.Any(ids.Contains);
        // The entry that takes the place of the deleted one, or the one above it at the end.
        var listed = _lines.Where(line => line.Record is not null).Select(line => line.Record!.Id).ToList();
        var at = listed.FindIndex(ids.Contains);
        var next = at < 0 ? null : listed.Skip(at).FirstOrDefault(id => !ids.Contains(id)) ?? listed.Take(at).LastOrDefault(id => !ids.Contains(id));
        string message;
        try
        {
            if (await _actions.DeleteAsync(ids))
            {
                // A row deleted from its menu can differ from the open entry; keep that entry and its edits.
                if (_editedId is { } edited && ids.Contains(edited)) { Editing = false; _editor = null; _editedId = null; }
                _selection.RemoveAll(id => ids.Contains(id));
                if (_selection.Count == 0 && next is not null) { _selection.Add(next); _anchor = next; _follow = false; }
                message = ids.Length == 1 ? Loc.T("Entry deleted.") : Loc.T("Deleted {0} entries.", ids.Length);
            }
            else message = Loc.T("The entries could not be deleted. Your history was not changed.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("history.delete.failed", ex);
            message = Loc.T("The entries could not be deleted. Your history was not changed.");
        }
        await RefreshAsync();
        Notify(message);
        // The focus went with the row or with the dialog.
        if (inList && _selection is [var open]) BringIntoView(open, focus: true);
    }
}
