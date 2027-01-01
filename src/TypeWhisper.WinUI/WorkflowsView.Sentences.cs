using System.Diagnostics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

// The list says every workflow as a sentence. A blue word changes just that, the full editor stays behind the button.
public sealed partial class WorkflowsView
{
    // The names of apps by their process, from the history and the open windows.
    private Dictionary<string, string> _appNames = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<string> _openApps = [];
    private IReadOnlyDictionary<string, TranscriptionRecord> _examples = new Dictionary<string, TranscriptionRecord>();
    private bool _namesLoading;

    private SentenceNames Names => new(AppName,
        id => _session?.PluginRuntime.Actions.FirstOrDefault(action => action.PluginId == id)?.Name ?? id,
        chord => ShortcutKeys.Display(chord, ShortcutKeys.LayoutCharacter));

    // Without a better name, "outlook" at least looks like one.
    private string AppName(string process) => _appNames.GetValueOrDefault(process) ?? WorkflowSentence.Capitalized(process);

    // The sentence as one text, for the search and for screen readers. What the editor does not know has none.
    private string SentenceText(WorkflowDraft workflow) => workflow is { IsEditable: true, Stored: { } stored } ? WorkflowSentence.Text(WorkflowSentence.Of(stored, Names)) : workflow.Description;

    /// <summary>Reads what the sentences and their examples are made of. Called whenever the page is opened.</summary>
    internal async void LoadExamples()
    {
        if (_namesLoading || _session is not { } session) return;
        _namesLoading = true;
        try
        {
            var records = await session.HistoryReader.ReadAsync();
            var (names, open, examples) = await Task.Run(() =>
            {
                var windows = OpenWindows();
                var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var record in records)
                    if (!string.IsNullOrWhiteSpace(record.AppProcessName) && !string.IsNullOrWhiteSpace(record.AppName)) known.TryAdd(record.AppProcessName, record.AppName);
                foreach (var (process, name) in windows) known.TryAdd(process, name);
                return (known, windows.Select(window => window.Process).ToArray(), records
                    .Where(record => record is { WorkflowId.Length: > 0, Status: TranscriptionRecordStatus.Succeeded, WorkflowFailureMessage: null } && record.RawText.Length > 0 && record.DisplayText.Length > 0)
                    .GroupBy(record => record.WorkflowId!).ToDictionary(group => group.Key, group => group.First()));
            });
            if (_closing) return;
            var renamed = names.Count != _appNames.Count || names.Any(pair => _appNames.GetValueOrDefault(pair.Key) != pair.Value);
            var changed = examples.Count != _examples.Count || examples.Any(pair => _examples.GetValueOrDefault(pair.Key)?.Id != pair.Value.Id);
            (_appNames, _openApps, _examples) = (names, open, examples);
            // The search also looks for the names of the apps.
            if (renamed && _query.Length > 0) Filter(_query);
            if (renamed || changed) ShowRows();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("workflow.examples.failed", ex); }
        finally { _namesLoading = false; }
    }

    // Programs with a window by process and by the name they give themselves.
    private static List<(string Process, string Name)> OpenWindows()
    {
        var apps = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || process.MainWindowHandle == IntPtr.Zero || apps.ContainsKey(process.ProcessName)) continue;
                    string? name = null;
                    // An elevated or protected process does not let us read its module.
                    try { name = process.MainModule?.FileVersionInfo.FileDescription?.Trim(); }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
                    apps[process.ProcessName] = string.IsNullOrWhiteSpace(name) ? WorkflowSentence.Capitalized(process.ProcessName) : name;
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { continue; }
            }
        }
        return [.. apps.Take(100).OrderBy(app => app.Value, StringComparer.CurrentCultureIgnoreCase).Select(app => (app.Key, app.Value))];
    }

    // Rows --------------------------------------------------------------------------------

    private void InitializeRows()
    {
        WorkflowList.ContainerContentChanging += (_, args) => { if (args is { InRecycleQueue: false, ItemContainer: ListViewItem row, Item: WorkflowDraft workflow }) ShowRow(row, workflow); };
        WorkflowList.SelectionChanged += (_, e) =>
        {
            foreach (var workflow in e.RemovedItems.Concat(e.AddedItems).OfType<WorkflowDraft>())
                if (WorkflowList.ContainerFromItem(workflow) is ListViewItem row) ShowRow(row, workflow);
        };
        // Enter on a word of the sentence belongs to that word.
        WorkflowList.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter || e.OriginalSource is not ListViewItem || WorkflowList.SelectedItem is not WorkflowDraft workflow) return;
            e.Handled = true;
            Edit(workflow);
        };
        WorkflowList.DoubleTapped += (_, e) =>
        {
            for (var node = e.OriginalSource as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ToggleSwitch or ButtonBase) return;
                if (node is ListViewItem row) { if (WorkflowList.ItemFromContainer(row) is WorkflowDraft workflow) Edit(workflow); return; }
            }
        };
    }

    private void ShowRows()
    {
        foreach (var workflow in FilteredWorkflows)
            if (WorkflowList.ContainerFromItem(workflow) is ListViewItem row) ShowRow(row, workflow);
    }

    private void ShowRow(ListViewItem row, WorkflowDraft workflow)
    {
        if (row.ContentTemplateRoot is not Grid content) return;
        var selected = ReferenceEquals(WorkflowList.SelectedItem, workflow);
        // The open sentence lies on a card, the others are told apart by lines.
        row.Background = selected ? Look.Brush("SurfaceBrush") : null;
        row.CornerRadius = selected ? Look.CardRadius : new CornerRadius(0);
        row.BorderBrush = selected && !Look.HighContrast ? null : Look.Brush("HairlineBrush");
        row.BorderThickness = selected && Look.HighContrast ? new Thickness(1) : new Thickness(0, 0, 0, 1);
        ShowProblem(row, content, workflow);
        // A recycled row keeps its controls, so their names follow the workflow now shown.
        foreach (var toggle in content.Children.OfType<ToggleSwitch>()) NameRowAction(toggle, workflow);
        if (content.FindName("RowSentence") is TextBlock sentence) ShowSentence(sentence, workflow);
        if (content.FindName("RowDetail") is not StackPanel detail) return;
        detail.Children.Clear();
        detail.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        if (selected) FillDetail(detail, workflow);
    }

    /// <summary>Says at each workflow which of its shortcuts another app uses, and whether it lacks a language model.</summary>
    internal void ShowShortcutProblems()
    {
        foreach (var workflow in FilteredWorkflows)
            if (WorkflowList.ContainerFromItem(workflow) is ListViewItem { ContentTemplateRoot: Grid content } row) ShowProblem(row, content, workflow);
    }

    private void ShowProblem(ListViewItem row, Grid content, WorkflowDraft workflow)
    {
        var reason = Shortcuts?.ProblemOf(workflow.Id)?.Reason ?? "";
        var model = ModelProblemText(workflow);
        AutomationProperties.SetName(row, string.Join(" ", new[] { workflow.Title + ": " + SentenceText(workflow), reason, model }.Where(text => text.Length > 0)));
        ShowModelProblem(content, workflow, model);
        if (content.FindName("RowProblem") is not TextBlock problem) return;
        problem.Text = reason;
        problem.Visibility = reason.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowSentence(TextBlock sentence, WorkflowDraft workflow)
    {
        // Selecting a row leaves its words alone: one of them may just have been clicked and hold the menu.
        if (sentence.Tag is (WorkflowDraft shown, Dictionary<string, string> names) && ReferenceEquals(shown, workflow) && ReferenceEquals(names, _appNames)) return;
        sentence.Tag = (workflow, _appNames);
        sentence.Inlines.Clear();
        sentence.Foreground = Look.Brush(workflow.IsEnabled ? "TextBrush" : "MutedBrush");
        if (workflow is not { IsEditable: true, Stored: { } stored })
        {
            sentence.Inlines.Add(new Run { Text = workflow.Description });
            return;
        }
        foreach (var words in WorkflowSentence.Of(stored, Names))
        {
            if (words.Part == SentencePart.Plain) { sentence.Inlines.Add(new Run { Text = words.Text }); continue; }
            var link = new Hyperlink { Foreground = Look.Brush("AccentBrush"), FontWeight = FontWeights.SemiBold, UnderlineStyle = UnderlineStyle.Single, Inlines = { new Run { Text = words.Text } } };
            link.Click += (_, _) => ChangePart(sentence, link, workflow, words.Part);
            sentence.Inlines.Add(link);
        }
    }

    // What the workflow last made of the user's own words, and everything else that can be done with it.
    private void FillDetail(StackPanel detail, WorkflowDraft workflow)
    {
        if (_examples.GetValueOrDefault(workflow.Id) is { } example)
        {
            var columns = new Grid { ColumnSpacing = 28 };
            columns.ColumnDefinitions.Add(new()); columns.ColumnDefinitions.Add(new());
            var before = Example(Loc.T("You say"), example.RawText, 0);
            var after = Example(Loc.T("You get"), example.DisplayText, 1);
            columns.Children.Add(before); columns.Children.Add(after);
            detail.Children.Add(columns);
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (workflow.IsEditable)
        {
            actions.Children.Add(Look.Button(Loc.T("Edit…"), "SecondaryButtonStyle", () => Edit(workflow)));
            actions.Children.Add(Look.Button(Loc.T("Test workflow…"), "SecondaryButtonStyle", () => TestWorkflow(workflow)));
        }
        actions.Children.Add(Look.Button(Loc.T("Delete"), "DestructiveButtonStyle", () => Delete(workflow)));
        foreach (var button in actions.Children.OfType<Button>()) AutomationProperties.SetName(button, ((string)button.Content).TrimEnd('…', ' ') + ": " + workflow.Title);
        detail.Children.Add(actions);

        static StackPanel Example(string title, string text, int column)
        {
            var name = Look.Text(title, 12, "MutedBrush");
            name.FontWeight = FontWeights.SemiBold;
            var words = Look.Text(text.ReplaceLineEndings("\n").Trim(), 14);
            words.MaxLines = 4; words.TextTrimming = TextTrimming.CharacterEllipsis; words.LineHeight = 21;
            var part = new StackPanel { Spacing = 5, Children = { name, words } };
            Grid.SetColumn(part, column);
            return part;
        }
    }

    // Changing one part --------------------------------------------------------------------

    private void ChangePart(TextBlock sentence, Hyperlink link, WorkflowDraft workflow, SentencePart part)
    {
        if (_closing || IsBusy) return;
        WorkflowList.SelectedItem = workflow;
        switch (part)
        {
            case SentencePart.Shortcut: ConfigureShortcut(workflow.ActivationId); return;
            case SentencePart.Websites: EditOccasion(workflow, ConfigWebsiteSection, ConfigWebsiteDomains); return;
            case SentencePart.Occasion: EditOccasion(workflow, ConfigTriggerSection, ConfigTrigger); return;
        }
        var menu = new MenuFlyout();
        if (part == SentencePart.Apps) FillApps(menu, workflow);
        else if (part == SentencePart.Work) FillWork(menu, workflow);
        else FillOutput(menu, workflow);
        // Right below the first line of the words that were clicked.
        var words = link.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        menu.ShowAt(sentence, new FlyoutShowOptions { Position = new(words.Left, words.Bottom + 4), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    private void EditOccasion(WorkflowDraft workflow, SettingsRow row, Control field)
    {
        Edit(workflow);
        DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_page != Page.Configuration) return;
            field.Focus(FocusState.Programmatic);
            Reveal(row);
        });
    }

    // Near the top, where what belongs to the setting still fits below it.
    private void Reveal(SettingsRow row)
    {
        ConfigurationScroll.UpdateLayout();
        ConfigurationScroll.ChangeView(null, Math.Max(0, row.TransformToVisual(ConfigurationFields).TransformPoint(new(0, 0)).Y - 24), null, true);
    }

    private void FillApps(MenuFlyout menu, WorkflowDraft workflow)
    {
        var chosen = workflow.Stored!.Trigger.ProcessNames;
        foreach (var app in chosen.Concat(_openApps.Except(chosen, StringComparer.OrdinalIgnoreCase)))
        {
            var isChosen = chosen.Contains(app, StringComparer.OrdinalIgnoreCase);
            // The last app stays: a sentence about no app would never apply.
            var item = new ToggleMenuFlyoutItem { Text = AppName(app), IsChecked = isChosen, IsEnabled = !isChosen || chosen.Count > 1 };
            item.Click += (_, _) => Change(workflow, draft => draft with
            {
                AppProcesses = string.Join(", ", isChosen ? chosen.Where(name => !name.Equals(app, StringComparison.OrdinalIgnoreCase)) : chosen.Append(app))
            });
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(Loc.T("Another occasion…"), () => EditOccasion(workflow, ConfigTriggerSection, ConfigTrigger)));
    }

    private void FillWork(MenuFlyout menu, WorkflowDraft workflow)
    {
        foreach (var template in new[] { WorkflowTemplate.CleanedText, WorkflowTemplate.EmailReply, WorkflowTemplate.MeetingNotes, WorkflowTemplate.Checklist, WorkflowTemplate.Summary, WorkflowTemplate.Json, WorkflowTemplate.Dictation })
            menu.Items.Add(Option(WorkflowSentence.Work(template, null), workflow.Template == template && !(template == WorkflowTemplate.Dictation && workflow.SelectedTask == "translate"), () => ChangeWork(workflow, template)));
        var translate = new MenuFlyoutSubItem { Text = Loc.T("Translate into") };
        var language = workflow.Template != WorkflowTemplate.Translation ? null : string.IsNullOrWhiteSpace(workflow.TranslationTarget) ? "English" : workflow.TranslationTarget.Trim();
        foreach (var target in WorkflowSentence.Languages)
            translate.Items.Add(Option(LanguageName(target), target.Equals(language, StringComparison.OrdinalIgnoreCase), () => ChangeWork(workflow, WorkflowTemplate.Translation, target)));
        menu.Items.Insert(1, translate);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(Loc.T("Follow my own instructions…"), () =>
        {
            Edit(workflow);
            if (_page != Page.Configuration) return;
            ConfigTemplate.Choose(nameof(WorkflowTemplate.Custom));
            DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { ConfigInstruction.Focus(FocusState.Programmatic); Reveal(ConfigInstructionSection); });
        }));

        static string LanguageName(string english) => SpokenLanguageEditor.LanguageName(System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.NeutralCultures)
            .FirstOrDefault(culture => culture.EnglishName == english)?.Name ?? english);
    }

    // A name that only repeated the old choice follows the new one.
    private void ChangeWork(WorkflowDraft workflow, WorkflowTemplate template, string? language = null) => Change(workflow, draft => draft with
    {
        Template = template, TranslationTarget = language ?? draft.TranslationTarget,
        Title = WorkflowTemplateNames.ForSelection(draft.Title, Loc.T(WorkflowTemplateCatalog.DefinitionFor(draft.Template).Name), Loc.T(WorkflowTemplateCatalog.DefinitionFor(template).Name)),
        // A dictation that the transcription model translates does not leave the text as it is.
        // Without a task of its own it would follow the global one, which can translate, too.
        SelectedTask = template == WorkflowTemplate.Dictation && draft.SelectedTask == "translate" ? "transcribe" : draft.SelectedTask,
        // Only a dictation without further work can use a model of its own.
        TranscriptionModel = template == WorkflowTemplate.Dictation ? draft.TranscriptionModel : null
    });

    private void FillOutput(MenuFlyout menu, WorkflowDraft workflow)
    {
        var action = workflow.TargetActionPluginId;
        if (workflow.TriggerKind == WorkflowTriggerKind.Manual || workflow.ActivationId == "Hotkey")
            menu.Items.Add(Option(workflow.TriggerKind == WorkflowTriggerKind.Manual ? WorkflowSentence.Insert(null, false) : Loc.T("show it to me first"),
                string.IsNullOrEmpty(action), () => Change(workflow, draft => draft with { TargetActionPluginId = null })));
        else
        {
            var enter = workflow.AutoEnterMode == WorkflowAutoEnterMode.Always;
            var here = string.IsNullOrEmpty(action) && string.IsNullOrWhiteSpace(workflow.TargetApp);
            foreach (var pressed in new[] { false, true })
                menu.Items.Add(Option(WorkflowSentence.Insert(null, pressed), here && enter == pressed, () => Change(workflow, draft => draft with
                { TargetActionPluginId = null, TargetApp = null, AutoEnterMode = pressed ? WorkflowAutoEnterMode.Always : WorkflowAutoEnterMode.Never })));
            var elsewhere = new MenuFlyoutSubItem { Text = Loc.T("Insert it in another app") };
            string[] saved = string.IsNullOrWhiteSpace(workflow.TargetApp) ? [] : [workflow.TargetApp];
            foreach (var app in saved.Concat(_openApps.Except(saved, StringComparer.OrdinalIgnoreCase)).Where(WorkflowTargetApp.IsValid))
                elsewhere.Items.Add(Option(AppName(app), string.IsNullOrEmpty(action) && app.Equals(workflow.TargetApp, StringComparison.OrdinalIgnoreCase),
                    () => Change(workflow, draft => draft with { TargetActionPluginId = null, TargetApp = app })));
            if (elsewhere.Items.Count == 0) elsewhere.Items.Add(new MenuFlyoutItem { Text = Loc.T("No other app has a window open"), IsEnabled = false });
            menu.Items.Add(elsewhere);
        }
        if (_session?.PluginRuntime is { } runtime)
            foreach (var target in runtime.Actions.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = Option(Loc.T("send it to {0}", target.Name), target.PluginId == action, () => Change(workflow, draft => draft with { TargetActionPluginId = target.PluginId, TargetApp = null }));
                if (runtime.TextTransferRefusal(target.PluginId) is { } refusal) { item.IsEnabled = false; ToolTipService.SetToolTip(item, refusal); }
                menu.Items.Add(item);
            }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(Loc.T("More options…"), () => EditOccasion(workflow, ConfigActionSection, ConfigActionTarget)));
    }

    private static MenuFlyoutItem Item(string text, Action click)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => click();
        return item;
    }

    // Choosing what already applies changes nothing, not even a finer setting behind it.
    private static RadioMenuFlyoutItem Option(string text, bool chosen, Action click)
    {
        var item = new RadioMenuFlyoutItem { Text = WorkflowSentence.Capitalized(text), GroupName = "choice", IsChecked = chosen };
        item.Click += (_, _) => { if (!chosen) click(); };
        return item;
    }

    private void Change(WorkflowDraft workflow, Func<WorkflowDraft, WorkflowDraft> change)
    {
        if (_closing || IsBusy) return;
        WorkflowDraft updated;
        try { updated = Store(workflow, change(WithCurrentTranscriptionModel(workflow))); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            WorkflowSummary.Text = Loc.T("Changes were not saved. {0}", ex.Message);
            Look.Announce(WorkflowSummary);
            return;
        }
        Replace(workflow, updated, row => row);
        WorkflowSummary.Text = Loc.T("Workflow saved");
        ConfigurationSaved?.Invoke(updated.Id);
    }

    // The list makes a new row for a changed workflow, so the focus is put back to where the user was.
    private void Replace(WorkflowDraft workflow, WorkflowDraft updated, Func<ListViewItem, Control?> focused)
    {
        var selected = ReferenceEquals(WorkflowList.SelectedItem, workflow);
        _workflows[_workflows.FindIndex(item => item.Id == updated.Id)] = updated;
        var index = FilteredWorkflows.IndexOf(workflow);
        if (index < 0) return;
        FilteredWorkflows[index] = updated;
        if (selected) WorkflowList.SelectedItem = updated;
        ShowFallback();
        DispatcherQueue.Enqueue(() => { if (WorkflowList.ContainerFromItem(updated) is ListViewItem row) focused(row)?.Focus(FocusState.Programmatic); });
    }

    private WorkflowDraft Store(WorkflowDraft before, WorkflowDraft updated)
    {
        if (_store is null || _loadError is not null) throw new InvalidOperationException(Loc.T("Workflow storage is unavailable."));
        RequireUnchangedApiWorkflow(before);
        var stored = updated.ToStored();
        if (Shortcuts is { } shortcuts) shortcuts.Save(stored);
        else if (stored.Trigger.Kind == WorkflowTriggerKind.Hotkey) throw new InvalidOperationException(Loc.T("Wait for workflow shortcuts to initialize."));
        else _store.Save(stored, allowAutomatic: true);
        ShowShortcutProblems();
        return WorkflowDraft.FromStored(stored);
    }

    // What happens without any of the sentences, unless one of them says that itself.
    private void ShowFallback() => WorkflowFallback.Visibility =
        _page == Page.List && _loadError is null && !_workflows.Any(workflow => workflow is { IsEnabled: true, TriggerKind: WorkflowTriggerKind.Global }) ? Visibility.Visible : Visibility.Collapsed;
}
