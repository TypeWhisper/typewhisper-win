using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>A setting whose value the small window shows. What it does is what the large window does.</summary>
internal sealed class FlyoutSetting
{
    /// <summary>What it stands at and what there is to choose.</summary>
    internal required Func<FlyoutSettingView> Read { get; init; }
    /// <summary>Finds out what takes a moment. The setting is read again after that.</summary>
    internal Func<Task>? Load { get; init; }
    /// <summary>Takes a choice, and returns why that did not work or null.</summary>
    internal Func<FlyoutChoice, Task<string?>>? Choose { get; init; }
    /// <summary>What a choice says while it is applied, for one that takes a while.</summary>
    internal string? Working { get; init; }
    /// <summary>The field that records a shortcut, for a setting without choices.</summary>
    internal Func<ShortcutRecorder>? Recorder { get; init; }
    /// <summary>The way to everything else in the large window.</summary>
    internal (string Title, Action Open)? More { get; init; }
    /// <summary>Whether the small window changes it itself. Otherwise the row opens the large window.</summary>
    internal bool ChangesHere => Choose is not null || Recorder is not null;
}

// The settings that open in the small window: their values in the list of the search, and one step further their choices.
internal sealed partial class FlyoutWindow
{
    private readonly FlyoutSteps _steps = new();
    // The settings in the list, whose second line says what they stand at.
    private readonly List<(FlyoutRow Row, SettingSearchEntry Entry, FlyoutSetting Setting)> _values = [];
    // The setting that is open instead of the list, as it is drawn.
    private (SettingSearchEntry Entry, FlyoutSetting Setting, FlyoutSettingView View)? _open;
    private ShortcutRecorder? _recorder;

    private static string KeyOf(SettingSearchEntry entry) => entry.Category + "\n" + entry.Key;

    // Until the value is known, the line says where the setting is, like that of any other one.
    private static string ValueOf(SettingSearchEntry entry, FlyoutSetting setting) =>
        setting.Read().Value is { Length: > 0 } value ? value : SettingsWindow.DisplayName(entry.Category);

    private static void ShowValue(FlyoutRow row, SettingSearchEntry entry, FlyoutSetting setting) => row.ShowWhere(ValueOf(entry, setting), setting.Read().Problem);

    private FlyoutRow SettingRow(SettingSearchEntry entry)
    {
        void OpenLarge() { Hide(); _services.OpenSetting(entry); }
        if (_services.Setting(entry) is not { } setting)
            return new(entry.Icon, entry.Label, SettingsWindow.DisplayName(entry.Category), OpenLarge, opens: true);
        var row = new FlyoutRow(entry.Icon, entry.Label, ValueOf(entry, setting), setting.ChangesHere ? () => OpenSetting(entry, setting) : OpenLarge, opens: true);
        ShowValue(row, entry, setting);
        _values.Add((row, entry, setting));
        Load(setting);
        return row;
    }

    private async void Load(FlyoutSetting setting)
    {
        if (setting.Load is not { } load) return;
        try { await load(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("flyout.setting.load-failed", ex); return; }
        RefreshSettings();
    }

    private void OpenSetting(SettingSearchEntry entry, FlyoutSetting setting)
    {
        _steps.Open(KeyOf(entry), entry.Label);
        ShowNotice("");
        ShowSetting(entry, setting, setting.Read());
        // The field names the setting. Typing replaces that and searches again.
        _search.Text = _steps.Text;
        if (_recorder is not null) return;
        _search.Focus(FocusState.Programmatic);
        _search.SelectAll();
        if (_open is not { } open) return;
        if (_items.Count > 0) Select(Math.Max(0, IndexOf(open.View, null)), announce: false);
        Say(string.Join(". ", new[] { entry.Label, open.View.Note, _selected >= 0 ? Loc.T("{0}, {1} of {2}", _items[_selected].Spoken, _selected + 1, _items.Count) : "" }.Where(part => part.Length > 0)));
    }

    private void ShowSetting(SettingSearchEntry entry, FlyoutSetting setting, FlyoutSettingView view)
    {
        Clear(); ShowTop();
        _open = (entry, setting, view);
        Heading(entry.Label);
        if (setting.Recorder is { } create)
        {
            var recorder = _recorder = create();
            recorder.Margin = new Thickness(12, 4, 12, 8);
            recorder.Loaded += (_, _) => (FocusManager.FindFirstFocusableElement(recorder) as Control)?.Focus(FocusState.Programmatic);
            _rows.Children.Add(recorder);
            return;
        }
        var note = view.Note.Length > 0 ? view.Note : view.Choices.Count == 0 && setting.More is null ? Loc.T("Loading…") : "";
        if (note.Length > 0)
        {
            var text = Look.Text(note, 13, "MutedBrush");
            text.Margin = new Thickness(12, 0, 12, 8);
            AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
            _rows.Children.Add(text);
        }
        foreach (var choice in view.Choices)
        {
            FlyoutRow row = null!;
            row = new FlyoutRow(choice, () => Choose(choice, row));
            Add(row);
        }
        if (setting.More is { } more) Add(new FlyoutRow("expand", more.Title, Loc.T("Opens the large window"), () => { Hide(); more.Open(); }));
        Number();
    }

    // The choice with this id, or without one the choice the setting stands at.
    private static int IndexOf(FlyoutSettingView view, string? id) => view.Choices.ToList().FindIndex(choice => id is null ? choice.Current : choice.Id == id);

    /// <summary>Something changed that a setting on the display can depend on.</summary>
    internal void RefreshSettings()
    {
        if (!IsOpen) return;
        foreach (var (row, entry, setting) in _values) ShowValue(row, entry, setting);
        // A choice on its way says so in its line, and the field for a shortcut keeps itself up to date.
        if (_open is not { } open || _recorder is not null || _steps.Choosing) return;
        var view = open.Setting.Read();
        if (!view.Equals(open.View)) Redraw(open.Entry, open.Setting, open.View, view);
    }

    private void Redraw(SettingSearchEntry entry, FlyoutSetting setting, FlyoutSettingView before, FlyoutSettingView view)
    {
        var id = _selected >= 0 && _selected < before.Choices.Count ? before.Choices[_selected].Id : null;
        var more = _selected >= 0 && _selected == before.Choices.Count;
        ShowSetting(entry, setting, view);
        if (_items.Count > 0) Select(more ? _items.Count - 1 : Math.Max(0, IndexOf(view, id)), announce: false);
        if (view.Note.Length > 0 && view.Note != before.Note) Say(view.Note);
    }

    private async void Choose(FlyoutChoice choice, FlyoutRow row)
    {
        if (_open is not { Setting: { Choose: { } apply } setting } shown || _steps.Choosing) return;
        if (!shown.View.Applies(choice)) { StepBack(); return; }
        ShowNotice("");
        if (setting.Working is { } working) { row.ShowWhere(working); Say(row.Spoken); }
        var (tried, error, waiting) = await _steps.ChooseAsync(() => apply(choice));
        if (!tried) return;
        if (!IsOpen) { if (error is not null) _services.Failed(error); return; }
        if (error is not null) ShowNotice(error);
        if (!waiting) { RefreshSettings(); return; }
        if (error is null) { StepBack(); return; }
        // The line said that the choice is applied, so it is drawn again also when nothing changed.
        if (_open is { } open) Redraw(open.Entry, open.Setting, open.View, open.Setting.Read());
    }

    // From a setting back to the list, with the setting selected. Its line says what it stands at now.
    private bool StepBack()
    {
        if (_steps.Back() is not { } key) return false;
        ShowNotice("");
        Render();
        _search.Text = _steps.Text;
        _search.Focus(FocusState.Programmatic);
        _search.Select(_search.Text.Length, 0);
        if (_values.FirstOrDefault(value => KeyOf(value.Entry) == key).Row is { } row) Select(_items.IndexOf(row));
        return true;
    }

    // The field for a shortcut takes the keys while it records. Before and after that it is used like any other part.
    private void RecorderKeys(ShortcutRecorder recorder, KeyRoutedEventArgs e)
    {
        if (recorder.IsEditing && (recorder.IsCapturing || e.Key == VirtualKey.Escape)) { recorder.CaptureKeyDown(e); return; }
        // The press that opened the setting or left the recording can still be held.
        if (e.Key is VirtualKey.Enter or VirtualKey.Escape && e.KeyStatus.WasKeyDown) { e.Handled = true; return; }
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        StepBack();
    }
}
