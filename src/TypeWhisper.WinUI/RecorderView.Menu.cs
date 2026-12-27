using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Beside the title: adding files, and a menu with everything that is needed rarely.
public sealed partial class RecorderView
{
    private StackPanel? _headActions;
    private HandCursorButton? _more;
    private Flyout? _menu;

    /// <summary>The buttons beside the title of the page.</summary>
    internal FrameworkElement HeadActions
    {
        get
        {
            if (_headActions is not null) return _headActions;
            var add = Marked("file", Loc.T("Add files…"), "SecondaryButtonStyle", () => _ = ChooseFilesAsync());
            _more = Look.Button("", "SecondaryButtonStyle");
            _more.Content = new TypeWhisperGlyph { Kind = "more", Width = 16, Height = 16 };
            _more.MinWidth = 0; _more.Padding = new Thickness(11, 0, 11, 0);
            AutomationProperties.SetName(_more, Loc.T("More for recordings"));
            AutomationProperties.SetAutomationId(_more, "RecorderMore");
            ToolTipService.SetToolTip(_more, Loc.T("More"));
            _menu = new Flyout { FlyoutPresenterStyle = Look.Style("ChoiceFlyoutStyle"), Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
            _menu.Opening += (_, _) => _menu.Content = Menu();
            _more.Flyout = _menu;
            add.VerticalAlignment = VerticalAlignment.Stretch; _more.VerticalAlignment = VerticalAlignment.Stretch;
            return _headActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, _more } };
        }
    }

    private StackPanel Menu()
    {
        var menu = new StackPanel { Width = 320, Padding = new Thickness(10, 0, 10, 0) };
        var output = Entry("desktop", Loc.T("Computer sound from"), OutputName(), () => _ = ChooseOutputAsync(), leads: true);
        // The device of a running recording stays the one it began with.
        output.IsEnabled = !_running;
        menu.Children.Add(output);
        menu.Children.Add(Entry("drive", Loc.T("Save recordings in"), _folders?.Chosen ?? Loc.T("The folder of TypeWhisper"), ChooseFolder, leads: true));
        var separate = _recorderPreferences?.Current.SeparateTracks == true;
        menu.Children.Add(Entry("folder", Loc.T("Open the recordings folder"), separate ? Loc.T("WAV, 16 kHz, stereo") : Loc.T("WAV, 16 kHz, mono"), OpenFolder));
        menu.Children.Add(Switch("headphones", Loc.T("Keep both sources apart"), Loc.T("Microphone left, computer sound right"), separate, true, on =>
        {
            if (_recorderPreferences is { } preferences && preferences.Save(preferences.Current with { SeparateTracks = on }) is { } error) Notify(error);
            return _recorderPreferences?.Current.SeparateTracks == true;
        }));
        menu.Children.Add(Break());
        menu.Children.Add(Entry("sync", Loc.T("Watch a folder…"), Loc.T("New files there are transcribed by themselves"), () => PageRequested?.Invoke(SettingsPlaces.WatchedFolder)));
        menu.Children.Add(Entry("export", Loc.T("Export all texts…"), Loc.T("Text, SRT or WebVTT"), ChooseExport));
        // The list is saved between two files, never in the middle of one.
        menu.Children.Add(Switch("history", Loc.T("Keep the file list after a restart"), Loc.T("Saves the paths and texts of added files on this PC"), _queue.RecoveryEnabled, !_queue.Running && !_libraryClosing, on =>
        {
            if (!_queue.SetRecoveryEnabled(on)) Notify(_queue.RecoveryError ?? Loc.T("The setting could not be changed."));
            return _queue.RecoveryEnabled;
        }));
        if (_queue.RecoveryError is { } error)
        {
            var problem = Look.Caption(error, "DangerBrush"); problem.Margin = new Thickness(28, 0, 0, 4);
            menu.Children.Add(problem);
            menu.Children.Add(Entry("delete", Loc.T("Discard the saved file list…"), "", () => _ = DiscardFileListAsync()));
        }
        menu.Children.Add(Break());
        var recovery = _session?.RecoveryPreferences.Current;
        menu.Children.Add(Entry("restore", Loc.T("Rescue interrupted dictations…"), recovery is not { Enabled: true } ? Loc.T("Off")
            : recovery.RetentionDays == 0 ? Loc.T("Keeps their sound") : recovery.RetentionDays == 1 ? Loc.T("Keeps their sound for 1 day") : Loc.T("Keeps their sound for {0} days", recovery.RetentionDays), () => PageRequested?.Invoke("Files & recovery")));
        return menu;

        LinkRow Entry(string icon, string title, string about, Action click, bool leads = false)
        {
            var row = new LinkRow(new TypeWhisperGlyph { Kind = icon, Width = 16, Height = 16, Foreground = Look.Brush("AccentBrush") }, title) { Leads = leads };
            row.State(about);
            row.Click += (_, _) => { _menu!.Hide(); click(); };
            return row;
        }

        static Border Break() => new() { Height = 1, Margin = new Thickness(0, 4, 0, 4), Background = Look.Brush("HairlineBrush") };
    }

    // A row of the menu with a switch. What is asked for is tried, and the switch shows what became of it.
    private static Grid Switch(string icon, string title, string about, bool on, bool enabled, Func<bool, bool> change)
    {
        var row = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 5, -6, 5) };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { Look.Text(title), Look.Caption(about) } };
        var toggle = AppToggleSwitch.Create(on);
        toggle.IsEnabled = enabled;
        AutomationProperties.SetName(toggle, title);
        toggle.Toggled += (_, _) =>
        {
            if (toggle.IsOn == on) return;
            on = change(toggle.IsOn);
            toggle.IsOn = on;
        };
        Grid.SetColumn(words, 1); Grid.SetColumn(toggle, 2);
        row.Children.Add(new TypeWhisperGlyph { Kind = icon, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") });
        row.Children.Add(words); row.Children.Add(toggle);
        return row;
    }

    private async Task DiscardFileListAsync()
    {
        if (_queue.Running || _picking || _libraryClosing) return;
        try
        {
            var dialog = _confirmation = Dialogs.Confirmation(Loc.T("Discard the saved file list?"),
                Loc.T("The saved list is removed, and it is no longer kept after a restart. Your files and the texts of this session stay."), Loc.T("Discard"), destructive: true);
            if (await Dialogs.ShowAsync(this, dialog) == ContentDialogResult.Primary && !_libraryClosing)
                Notify(_queue.DiscardRecoveryData() ? Loc.T("The saved file list was removed.") : _queue.RecoveryError ?? Loc.T("The saved file list could not be removed."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("The saved file list could not be removed.")); }
        finally { _confirmation = null; }
    }

    private void OpenFolder()
    {
        try
        {
            // The folder of the app is made when it is missing, one of the user is not.
            var folder = _folderAway is null ? _folders!.Current : _folders!.Default;
            if (folder == _folders.Default) System.IO.Directory.CreateDirectory(folder);
            _ = global::Windows.System.Launcher.LaunchFolderPathAsync(folder);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("The folder could not be opened.")); }
    }

    private void ChooseExport()
    {
        var picker = new ChoicePicker();
        picker.Configure(Loc.T("Export all texts"), "export", Loc.T("Export format"));
        var timed = _items.Any(item => item.HasSubtitles);
        // No format is chosen yet, so a click on any of them counts.
        picker.SetOptions([
            new("txt", Loc.T("Plain text · TXT"), Loc.T("Works with every model")),
            new("srt", Loc.T("Subtitles · SRT"), timed ? Loc.T("Only texts with times") : Loc.T("No text has times yet"), timed),
            new("vtt", Loc.T("Subtitles · WebVTT"), timed ? Loc.T("Only texts with times") : Loc.T("No text has times yet"), timed)
        ], "");
        picker.SelectionChanged += format => _ = ExportAllAsync(format);
        OpenBelowMore(picker);
    }

    private void OpenBelowMore(ChoicePicker picker)
    {
        if (_more is { IsLoaded: true } more) picker.OpenAt(more, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }, keyboard: more.FocusState == FocusState.Keyboard);
    }

    // The device of the computer sound ----------------------------------------------------

    private static IReadOnlyList<Choice>? _outputs;

    private string OutputName()
    {
        var id = _recorderPreferences?.Current.OutputDeviceId;
        if (string.IsNullOrWhiteSpace(id)) return _meter.Device is { } device ? Loc.T("{0}, as in Windows", device) : Loc.T("As in Windows");
        return _outputs?.FirstOrDefault(choice => choice.Id == id)?.Label ?? _meter.Device ?? Loc.T("Saved device");
    }

    private async Task ChooseOutputAsync()
    {
        if (_recorderPreferences is not { } preferences || _session is not { } session) return;
        // Windows can take a moment to list its outputs.
        var (found, failed) = await Task.Run(() =>
        {
            try
            {
                return (session.GetRecorderOutputDevices().Where(device => !string.IsNullOrWhiteSpace(device.Id)).DistinctBy(device => device.Id)
                    .Select(device => new Choice(device.Id!, device.Name, "")).ToArray(), false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.outputs.failed", ex); return (Array.Empty<Choice>(), true); }
        });
        if (_libraryClosing || !_presented) return;
        if (failed) { Notify(Loc.T("Audio devices could not be listed. Your saved selection is unchanged.")); return; }
        _outputs = found;
        var id = preferences.Current.OutputDeviceId ?? "";
        List<Choice> choices = [new("", Loc.T("As in Windows"), Loc.T("Follows the output you choose in Windows")), .. found];
        if (choices.All(choice => choice.Id != id)) choices.Add(new(id, Loc.T("Saved device"), Loc.T("Not connected")));
        var picker = new ChoicePicker();
        picker.Configure(Loc.T("Computer sound from"), "speaker", Loc.T("Computer sound from"));
        picker.SetOptions(choices, id);
        picker.SelectionChanged += chosen =>
        {
            if (preferences.Save(preferences.Current with { OutputDeviceId = chosen.Length == 0 ? null : chosen }) is { } error) Notify(error);
            Refresh();
        };
        OpenBelowMore(picker);
    }
}
