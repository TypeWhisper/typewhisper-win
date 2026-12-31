using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The chosen entry in full: its text as inserted and as spoken, what changed, its audio and what can be done with it.
public sealed partial class HistoryView
{
    // Longer texts are read, not looked at, and take a smaller size.
    private const int LongText = 700;
    private string _detailMode = "final";
    private bool _saving;
    /// <summary>Whether the text of an entry is open for changes. A step back closes it first.</summary>
    internal bool Editing
    {
        get;
        private set { if (field == value) return; field = value; StepChanged?.Invoke(); }
    }
    private TextBox? _editor;
    private string? _editedId;
    private string _savedText = "";
    private HandCursorButton? _save;
    private TextBlock? _text;
    // What the detail shows, so that a refresh with nothing new leaves the page, its place and a marked text alone.
    private object? _shownDetail;

    internal bool HasUnsavedEdit => Dirty;
    private bool Dirty => Editing && _editor is not null && _editor.Text.ReplaceLineEndings("\n") != _savedText.ReplaceLineEndings("\n");
    private TranscriptionRecord? Opened => _selection is [var id] ? Find(id) : null;

    private void ShowDetail()
    {
        if (_group is { } group) { ShowGroupDetail(group); return; }
        // Filtering or a refresh must not replace text the user is editing.
        if (Editing && _selection is [var editing] && editing == _editedId && _editor is not null) return;
        object shown = _selection.Count > 1 ? SelectedRecords() : Opened is { } open ? (open, _detailMode, Editing, open.Id == Unsaved?.Id) : (_loading, _records.Count == 0, _startHint);
        if (shown is object[] many ? _shownDetail is object[] before && many.SequenceEqual(before) : Equals(shown, _shownDetail)) return;
        _shownDetail = shown;
        _editor = null; _save = null; _text = null; _playButton = null; _wave = null; _position = null;
        if (_selection.Count > 1) { _detailHost.Child = MultipleSelection(); return; }
        if (Opened is not { } record)
        {
            Editing = false;
            _detailHost.Child = _records.Count > 0 || _loading || _loadError is not null ? null : EmptyState("history", Loc.T("No History Yet"), _startHint + Loc.T("Your dictations appear here once they are saved."));
            return;
        }
        var unsaved = record.Id == Unsaved?.Id;
        var body = new StackPanel { Spacing = 18, Padding = new Thickness(40, 22, 40, 28), MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(Header(record, unsaved));
        if (record.Status != TranscriptionRecordStatus.Succeeded) body.Children.Add(FailureStrip(record));
        if (Editing) body.Children.Add(Editor(record));
        else
        {
            var processed = HistoryWorkspace.WasProcessed(record);
            if (processed)
            {
                var tabs = new TabBar { Segmented = true };
                tabs.SetItems([new("final", Loc.T("Inserted text")), new("original", Loc.T("As spoken"))], _detailMode);
                tabs.SelectionChanged += mode => { _detailMode = mode; ShowDetail(); FocusTabs(); };
                body.Children.Add(tabs);
            }
            else _detailMode = "final";
            body.Children.Add(Words(record, processed));
            if (!string.IsNullOrWhiteSpace(record.AudioFileName)) body.Children.Add(AudioCard(record));
            body.Children.Add(Actions(record));
            if (!unsaved) body.Children.Add(Details(record));
        }
        // A scroll viewer places content with a maximum width in the middle, a grid leaves it at the start.
        body.HorizontalAlignment = HorizontalAlignment.Left;
        var width = new Grid { Children = { body } };
        width.SizeChanged += (_, e) => body.Width = Math.Min(e.NewSize.Width, body.MaxWidth);
        _detailHost.Child = new ScrollViewer { Content = width, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };

        void FocusTabs() => DispatcherQueue.Enqueue(() =>
        {
            if (_detailHost.Child is ScrollViewer { Content: Grid { Children: [StackPanel panel] } }) panel.Children.OfType<TabBar>().FirstOrDefault()?.SelectedControl.Focus(FocusState.Programmatic);
        });
    }

    private Grid Header(TranscriptionRecord record, bool unsaved)
    {
        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new()); header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var copy = new StackPanel { Spacing = 2 };
        var title = Text(HistoryTexts.Title(record, DateTimeOffset.Now, CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture), 16, bold: true);
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        copy.Children.Add(title);
        // Where an entry comes from is worth a word unless it was simply dictated here.
        var source = !HistoryWorkspace.IsLocal(record, LocalDeviceId()) ? OriginName(record) : HistoryWorkspace.SourceOf(record) != "dictation" ? SourceName(HistoryWorkspace.SourceOf(record)) : null;
        copy.Children.Add(Text(string.Join(" · ", new[] { source, HistoryTexts.Spoken(record), record.InboxState == HistoryWorkspace.InboxCompleted ? Loc.T("Completed") : null }.OfType<string>()), 13, muted: true));
        header.Children.Add(copy);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, -8, 0) };
        if (record.InboxState == HistoryWorkspace.InboxOpen)
        {
            var complete = Look.Button(Loc.T("Mark Complete"), "SecondaryButtonStyle", () => _ = SetInboxAsync(true));
            complete.Margin = new Thickness(0, 0, 6, 0);
            actions.Children.Add(complete);
        }
        if (!Editing)
        {
            // Entries without any text have nothing to edit.
            if (!unsaved && (record.Status == TranscriptionRecordStatus.Succeeded || !string.IsNullOrWhiteSpace(record.DisplayText)))
                actions.Children.Add(IconButton("edit", Loc.T("Edit text"), () =>
                {
                    // The editor has no audio controls, so nothing may go on playing behind it.
                    StopAudioPlayback();
                    Editing = true; ShowDetail();
                }));
            actions.Children.Add(IconButton("delete", unsaved ? Loc.T("Remove") : Loc.T("Delete entry"), () => { if (unsaved) _dictated.Clear(); else _ = DeleteSelectionAsync([record]); }));
            if (!unsaved)
            {
                var more = IconButton("more", Loc.T("More actions"));
                more.Flyout = Menu(menu => FillMenu(menu, [Find(record.Id) ?? record], detail: true));
                actions.Children.Add(more);
            }
        }
        Grid.SetColumn(actions, 1); header.Children.Add(actions);
        return header;
    }

    private static HandCursorButton IconButton(string icon, string name, Action? click = null)
    {
        var button = Look.Button("", "IconButtonStyle", click);
        button.Content = new TypeWhisperGlyph { Kind = icon, Width = 16, Height = 16, Foreground = Look.Brush("MutedBrush") };
        button.Padding = new Thickness(0); button.Width = 38; button.Height = 34;
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    // The text in the size of a letter, with the words marked that a workflow, a correction or an edit changed.
    private StackPanel Words(TranscriptionRecord record, bool processed)
    {
        var spoken = _detailMode == "original";
        var words = (spoken ? record.RawText : record.DisplayText).ReplaceLineEndings("\n");
        var empty = string.IsNullOrWhiteSpace(words);
        var size = words.Length > LongText ? 16 : 20;
        var text = _text = Text(!empty ? words : spoken ? Loc.T("No original text was saved.") : Loc.T("Untitled transcript"), size, muted: empty);
        text.LineHeight = size * 1.55;
        text.IsTextSelectionEnabled = true;
        AutomationProperties.SetName(text, text.Text);
        AutomationProperties.SetHelpText(text, spoken ? Loc.T("As spoken") : Loc.T("Inserted text"));
        var panel = new StackPanel { Spacing = 14, Children = { text } };
        if (!processed || empty) return panel;
        var note = Text("", 13, muted: true);
        note.Visibility = Visibility.Collapsed;
        panel.Children.Add(note);
        _ = MarkChangesAsync(text, note, record, spoken);
        return panel;
    }

    private static async Task MarkChangesAsync(TextBlock text, TextBlock note, TranscriptionRecord record, bool spoken)
    {
        var changes = await Task.Run(() => HistoryTexts.Changes(record.RawText.ReplaceLineEndings("\n"), record.DisplayText.ReplaceLineEndings("\n")));
        var parts = spoken ? changes?.Before : changes?.After;
        var name = string.IsNullOrWhiteSpace(record.ProfileName) ? null : record.ProfileName;
        var message = changes is null ? Loc.T("This entry is too long to mark what changed.")
            : changes.Rewritten ? name is null ? Loc.T("Almost every word was changed.") : Loc.T("“{0}” wrote almost everything anew.", name)
            : changes is { Before.Count: 0, After.Count: 0 } ? Loc.T("Only capitals and punctuation were changed.")
            : parts is not { Count: > 0 } ? ""
            : spoken ? name is null ? Loc.T("The marks show what was left out or replaced.") : Loc.T("The marks show what “{0}” left out or replaced.", name)
            : name is null ? Loc.T("The marks show what was changed.") : Loc.T("The marks show what “{0}” changed.", name);
        if (message.Length > 0) { note.Text = message; note.Visibility = Visibility.Visible; }
        if (changes is null or { Rewritten: true } || parts is not { Count: > 0 }) return;
        var marks = new TextHighlighter { Background = Look.Brush("ChangedBrush"), Foreground = Look.Brush("OnChangedBrush") };
        foreach (var part in parts) marks.Ranges.Add(new TextRange(part.Start, part.Length));
        text.TextHighlighters.Add(marks);
    }

    private ShortcutWrapPanel Actions(TranscriptionRecord record)
    {
        var row = new ShortcutWrapPanel { Spacing = 10 };
        row.Children.Add(Large("copy", Loc.T("Copy"), "PrimaryButtonStyle", "OnSelectionBrush", CopySelection));
        var other = Large("workflow", Loc.T("Another workflow"), "SecondaryButtonStyle", "TextBrush");
        other.Flyout = Menu(menu => FillWorkflows(menu, record));
        row.Children.Add(other);
        row.Children.Add(Large("dictionary", Loc.T("Teach a word"), "SecondaryButtonStyle", "TextBrush", () => _ = TeachWordAsync()));
        return row;

        static HandCursorButton Large(string icon, string name, string style, string brush, Action? click = null)
        {
            var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
            words.Children.Add(new TypeWhisperGlyph { Kind = icon, Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush(brush) });
            var text = Look.Text(name, 14, brush); text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; text.TextWrapping = TextWrapping.NoWrap;
            words.Children.Add(text);
            var button = Look.Button("", style, click);
            button.Content = words; button.MinHeight = 36; button.Padding = new Thickness(15, 7, 15, 8);
            AutomationProperties.SetName(button, name);
            return button;
        }
    }

    private Expander Details(TranscriptionRecord record)
    {
        var details = new Expander { Style = Look.Style("FoldOutStyle"), Header = Loc.T("Details"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 6, 0, 0) };
        // Most entries are left again without a look at these.
        details.Expanding += (_, _) => details.Content ??= DetailRows(record);
#if DEBUG
        // Screenshots of a test profile show the details without a click.
        if (WinUIProfile.IsTestProfile && Environment.GetEnvironmentVariable("TYPEWHISPER_WINUI_HISTORY_DETAILS_OPEN") == "1") details.IsExpanded = true;
#endif
        return details;
    }

    private Grid DetailRows(TranscriptionRecord record)
    {
        var grid = new Grid { ColumnSpacing = 24, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var rows = new List<(string, string)>
        {
            (Loc.T("Language"), string.IsNullOrWhiteSpace(record.Language) ? Loc.T("Automatic") : record.Language!),
            (Loc.T("Engine"), HistoryWorkspace.ModelLabel(record.EngineUsed, record.ModelUsed))
        };
        // Older entries and entries from other devices have no processing details; their rows are left out.
        if (HistoryWorkspace.ProcessingTime(record.TranscriptionSeconds) is { } transcriptionTime) rows.Add((Loc.T("Transcription Time"), transcriptionTime));
        if (HistoryWorkspace.LlmLabel(record.LlmProvider, record.LlmModel) is { } llm) rows.Add((Loc.T("LLM"), llm));
        if (HistoryWorkspace.ProcessingTime(record.LlmSeconds) is { } llmTime) rows.Add((Loc.T("LLM Time"), llmTime));
        rows.Add((Loc.T("Words"), record.WordCount.ToString("N0")));
        rows.Add((Loc.T("Origin"), OriginName(record)));
        if (!string.IsNullOrWhiteSpace(record.ProfileName)) rows.Add((Loc.T("Workflow"), record.ProfileName!));
        if (!string.IsNullOrWhiteSpace(record.AppUrl)) rows.Add((Loc.T("Website"), record.AppUrl!));
        foreach (var (label, value) in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = Text(label, 13, muted: true);
            var text = Text(value, 13); text.IsTextSelectionEnabled = true;
            Grid.SetRow(name, grid.RowDefinitions.Count - 1);
            Grid.SetRow(text, grid.RowDefinitions.Count - 1); Grid.SetColumn(text, 1);
            grid.Children.Add(name); grid.Children.Add(text);
        }
        return grid;
    }

    private static Border FailureStrip(TranscriptionRecord record)
    {
        var words = new StackPanel { Spacing = 2 };
        words.Children.Add(Text(Loc.T("Processing Failed"), 14, bold: true));
        words.Children.Add(Text(record.Status == TranscriptionRecordStatus.TextProcessorFailed
            ? Loc.T("Text processing failed. The preceding transcript was kept.")
            : record.WorkflowFailureMessage ?? Loc.T("The workflow could not finish. The transcript was kept."), 13, muted: true));
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new());
        row.Children.Add(new TypeWhisperGlyph { Kind = "warning", Width = 17, Height = 17, Foreground = Look.Brush("DangerBrush"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(words, 1); row.Children.Add(words);
        return new Border { Child = row, Padding = new Thickness(16, 12, 16, 13), CornerRadius = Look.ControlRadius, Background = Look.Brush("SurfaceBrush"),
            BorderBrush = Look.Brush("DangerBrush"), BorderThickness = new Thickness(1) };
    }

    private StackPanel MultipleSelection()
    {
        var records = SelectedRecords();
        var panel = EmptyState("history", Loc.T("{0:N0} Entries Selected", _selection.Count), Loc.T("Copy, export, complete or delete them together."));
        panel.MaxWidth = 560;
        var actions = new ShortcutWrapPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        actions.Children.Add(Look.Button(Loc.T("Copy"), "PrimaryButtonStyle", CopySelection));
        if (records.Any(record => record.InboxState == HistoryWorkspace.InboxOpen))
            actions.Children.Add(Look.Button(Loc.T("Mark Complete"), "SecondaryButtonStyle", () => _ = SetInboxAsync(true)));
        var export = Look.Button(Loc.T("Export…"), "SecondaryButtonStyle");
        export.Flyout = Menu(menu => { foreach (var (label, extension) in ExportFormats) menu.Items.Add(MenuItem(label, () => _ = ExportAsync(extension))); });
        actions.Children.Add(export);
        if (ModuleActionMenu.For(ModuleRecordInfos(records)) is { } moduleActions) actions.Children.Add(moduleActions);
        actions.Children.Add(Look.Button(Loc.T("Delete…"), "DestructiveButtonStyle", () => _ = DeleteSelectionAsync()));
        panel.Children.Add(actions);
        return panel;
    }

    // Editing -----------------------------------------------------------------------------

    private StackPanel Editor(TranscriptionRecord record)
    {
        _editedId = record.Id;
        _savedText = record.DisplayText;
        // AcceptsReturn must precede Text; otherwise the TextBox drops everything after the first line break. The box
        // stores line breaks as a single carriage return.
        var editor = _editor = new TextBox
        {
            AcceptsReturn = true, Text = _savedText.ReplaceLineEndings("\r"), TextWrapping = TextWrapping.Wrap, FontSize = 16, MinHeight = 220,
            Padding = new Thickness(16, 14, 16, 14), CornerRadius = Look.ControlRadius
        };
        editor.Loaded += (_, _) => editor.Focus(FocusState.Programmatic);
        AutomationProperties.SetName(editor, Loc.T("Transcript text"));
        var save = _save = Look.Button(Loc.T("Save"), "PrimaryButtonStyle", () => _ = SaveAsync());
        save.IsEnabled = false;
        ToolTipService.SetToolTip(save, Loc.T("Save (Ctrl+S)"));
        editor.TextChanged += (_, _) => save.IsEnabled = !_saving && Dirty && editor.Text.Trim().Length > 0;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { save, Look.Button(Loc.T("Discard"), "SecondaryButtonStyle", StopEditing) } };
        return new StackPanel { Spacing = 14, Children = { editor, buttons } };
    }

    private async void StopEditing()
    {
        EndEditing();
        Notify("");
        // An entry that was deleted meanwhile makes room for another one.
        if (Opened is null) await RefilterAsync(); else ShowDetail();
        FocusList();
    }

    private void EndEditing()
    {
        var edited = _editedId;
        Editing = false; _editor = null; _editedId = null;
        if (edited is not null && Find(edited) is null) _selection.Remove(edited);
    }

    private async void LeaveEdit() { if (await CanLeaveAsync()) StopEditing(); }

    private async Task SaveAsync()
    {
        if (!Dirty || _saving || _editor is null || _editedId is not { } id) return;
        var text = _editor.Text.ReplaceLineEndings("\n");
        if (text.Trim().Length == 0) { Notify(Loc.T("Enter transcript text before saving.")); return; }
        _saving = true;
        if (_save is { } button) button.IsEnabled = false;
        try
        {
            if (await _actions.EditAsync(id, text) is { } updated)
            {
                _savedText = updated.DisplayText;
                _records = _records.Select(record => record.Id == id ? updated : record).ToArray();
                Editing = false; _editor = null; _editedId = null;
                await RefilterAsync();
                ShowDetail();
                FocusList();
                Notify(Loc.T("Saved."));
            }
            else Notify(Loc.T("The entry could not be saved. It may have been deleted; your text is still here."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("history.save.failed", ex);
            Notify(Loc.T("The entry could not be saved. Your text is still here; try again."));
        }
        finally
        {
            _saving = false;
            if (Editing && _save is { } again) again.IsEnabled = Dirty;
        }
    }

    /// <summary>Asks before an edited text is left. False when the user stays.</summary>
    internal async Task<bool> CanLeaveAsync()
    {
        if (!Dirty) { EndEditing(); return true; }
        if (_dialogOpen) return false;
        var dialog = new ContentDialog
        {
            Title = Loc.T("Save Changes?"), Content = Loc.T("You edited this entry. Save your changes before leaving it?"),
            PrimaryButtonText = Loc.T("Save"), SecondaryButtonText = Loc.T("Discard"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary,
            SecondaryButtonStyle = Look.Style("DestructiveConfirmButtonStyle")
        };
        _dialogOpen = true;
        ContentDialogResult result;
        try { result = await Dialogs.ShowAsync(this, dialog); }
        finally { _dialogOpen = false; }
        if (result == ContentDialogResult.None) return false;
        if (result == ContentDialogResult.Primary)
        {
            await SaveAsync();
            if (Dirty) return false;
        }
        EndEditing();
        return true;
    }
}
