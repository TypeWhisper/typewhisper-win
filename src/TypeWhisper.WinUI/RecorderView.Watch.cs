using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.Windows.Storage.Pickers;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// A folder whose new files become texts by themselves. They stand in the list with the recordings.
public sealed partial class RecorderView
{
    private const string Subfolder = "Transcripts";
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private WatchedFolderProcessor? _watcher;
    private Border _beforeWatch = null!;
    private StackPanel _watch = null!, _watchMore = null!;
    private Grid _watchRow = null!, _watchSent = null!, _watchFailed = null!;
    private TextBlock _watchTitle = null!, _watchHow = null!, _watchSentText = null!, _watchFailedText = null!, _watchFolder = null!, _watchTexts = null!, _watchOptionsText = null!;
    private TypeWhisperGlyph _watchChevron = null!;
    private HandCursorButton _watchChoose = null!, _watchAllow = null!, _watchRetry = null!, _watchOptions = null!, _watchFormat = null!;
    private ToggleSwitch _watchSwitch = null!;
    private bool _watchOpen, _watchAsking, _onlyWatched;
    private string _watchShown = "";
    private object? _watchedReported;

    private WatchedFolderSettings? Watch => _watcher?.Settings;
    private static string NameOfFolder(string folder) => RecorderFolders.NameOf(folder);

    /// <summary>Goes on with the folder that was watched when the app was closed. It is watched on every page.</summary>
    internal void ResumeWatching()
    {
        if (_watcher is not null || _libraryClosing) return;
        _watcher = new(WinUIProfile.DataPath("watched-folder.json"));
        _watcher.Changed += () => { if (DispatcherQueue.HasThreadAccess) WatchChanged(); else DispatcherQueue.Enqueue(WatchChanged); };
        _watchTimer.Tick += async (_, _) => await LookIntoFolderAsync();
        if (_session is { } session) session.Changed += () => DispatcherQueue.Enqueue(() => { if (_presented) ShowWatch(); });
        if (_watcher.Settings?.StartWithApp == true) _watcher.Start(); else WatchChanged();
        // Its files belong to the list, which may be there already.
        QueueList();
    }

    private void WatchChanged()
    {
        if (_watcher is not { } watcher || _libraryClosing) return;
        // Looking costs a little every time, so it is only done while there is something to look for.
        if (!watcher.Wanted) _watchTimer.Stop(); else if (!_watchTimer.IsEnabled) _watchTimer.Start();
        var files = new HashCode();
        foreach (var file in watcher.Files) { files.Add(file.Id); files.Add(file.Status); }
        var known = (files.ToHashCode(), watcher.Wanted);
        // Progress only moves the bar of its row.
        if (known.Equals(_watchedReported)) ShowProgress(); else { _watchedReported = known; QueueList(); }
        if (_presented) ShowWatch();
    }

    private async Task LookIntoFolderAsync()
    {
        if (_watcher is not { Busy: false, Settings: { } settings } watcher || _session is not { } session || _libraryClosing) return;
        var service = session.TranscriptionService;
        // Whoever had it watched before this question was told where the files go, and that goes on.
        if (settings is { Service: null, StartWithApp: true } && session.CanTranscribeFile) watcher.Configure(settings with { Service = service?.Id ?? "" });
        try
        {
            // A text that is already there is saved in the folder without asking anybody.
            await watcher.PollAsync(session.CanTranscribeFile && MaySend(service), async (path, stage, ct) =>
            {
                var now = session.TranscriptionService;
                if (!MaySend(now)) throw NotAllowed(now!.Value.Name);
                try { return await session.TranscribeMediaFileAsync(path, stage, new Progress<double>(watcher.Report), ct); }
                catch (RecordingServiceNotAllowedException) { throw NotAllowed(session.TranscriptionService?.Name ?? ""); }
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.watch.failed", ex); }

        static InvalidOperationException NotAllowed(string name) => new(Loc.T("Not sent to {0}. Choose “Try again” to be asked.", name));
    }

    private bool MaySend((string Id, string Name)? service) => service is not { } receiver || Watch?.Service == receiver.Id;

    /// <summary>Stops watching and waits for the file that is being transcribed.</summary>
    internal Task ShutdownWatchAsync()
    {
        _watchTimer.Stop();
        return _watcher?.ShutdownAsync() ?? Task.CompletedTask;
    }

    // The row in the card --------------------------------------------------------------------

    private StackPanel BuildWatch()
    {
        _watchTitle = Look.Text(""); _watchTitle.VerticalAlignment = VerticalAlignment.Center;
        _watchHow = Look.Text("", 13, "MutedBrush"); _watchHow.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(_watchHow, AutomationLiveSetting.Polite);
        _watchChoose = Look.Button(Loc.T("Choose folder…"), "SecondaryButtonStyle", () => _ = ChooseWatchedAsync());
        AutomationProperties.SetAutomationId(_watchChoose, "RecorderWatchChoose");
        _watchAllow = Look.Button(Loc.T("Allow…"), "SecondaryButtonStyle", () => _ = SwitchWatchAsync(true));
        _watchRetry = Look.Button(Loc.T("Retry saving"), "SecondaryButtonStyle", () => _watcher?.RetrySavingProgress());
        _watchOptionsText = new TextBlock { Foreground = Look.Brush("AccentBrush") };
        _watchChevron = new TypeWhisperGlyph { Kind = "chevron-down", Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") };
        _watchOptions = Look.Button("", "QuietButtonStyle", () => { _watchOpen = !_watchOpen; ShowWatch(); });
        _watchOptions.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _watchOptionsText, _watchChevron } };
        AutomationProperties.SetAutomationId(_watchOptions, "RecorderWatchOptions");
        _watchSwitch = AppToggleSwitch.Create(false); _watchSwitch.Margin = new Thickness(0, 0, -12, 0);
        AutomationProperties.SetAutomationId(_watchSwitch, "RecorderWatch");
        _watchSwitch.Toggled += (_, _) => { if (!_showing) _ = SwitchWatchAsync(_watchSwitch.IsOn); };
        var icon = new TypeWhisperGlyph { Kind = "folder", Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { _watchRetry, _watchAllow, _watchChoose, _watchOptions } };
        _watchRow = new Grid { ColumnSpacing = 12, RowSpacing = 2, Padding = new Thickness(0, 8, 0, 8), Tag = SettingsPlaces.WatchedFolder };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _watchRow.ColumnDefinitions.Add(new() { Width = width });
        _watchRow.RowDefinitions.Add(new() { Height = GridLength.Auto }); _watchRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRowSpan(icon, 2); Grid.SetColumn(_watchTitle, 1); Grid.SetColumn(buttons, 3); Grid.SetRowSpan(buttons, 2); Grid.SetColumn(_watchSwitch, 4); Grid.SetRowSpan(_watchSwitch, 2);
        foreach (var part in new FrameworkElement[] { icon, _watchTitle, _watchHow, buttons, _watchSwitch }) _watchRow.Children.Add(part);

        _watchSentText = Look.Text("", 13); _watchSentText.VerticalAlignment = VerticalAlignment.Center;
        _watchSent = Strip("upload", _watchSentText, problem: false, Look.Button(Loc.T("Use a model on this PC…"), "SecondaryButtonStyle", () => ModelsRequested?.Invoke()), warning: true);
        _watchFailedText = Look.Text("", 13); _watchFailedText.VerticalAlignment = VerticalAlignment.Center;
        _watchFailed = Strip("info", _watchFailedText, problem: true, Look.Button(Loc.T("Try again"), "SecondaryButtonStyle", () => _ = RetryWatchedAsync(null)));
        _watchFolder = Look.Caption(""); _watchTexts = Look.Caption("");
        _watchFormat = Look.Button(Loc.T("Change…"), "SecondaryButtonStyle", ChooseWatchedTexts);
        _watchMore = new StackPanel { Spacing = 8, Padding = new Thickness(0, 2, 0, 14), Children =
        {
            _watchSent, _watchFailed,
            Detail(Loc.T("Folder"), _watchFolder, Look.Button(Loc.T("Change…"), "SecondaryButtonStyle", () => _ = ChooseWatchedAsync()), () => Watch?.Input),
            Detail(Loc.T("Texts"), _watchTexts, _watchFormat, () => Watch?.Output)
        } };
        return _watch = new StackPanel { Children = { _watchRow, _watchMore } };

        Grid Detail(string name, TextBlock about, HandCursorButton change, Func<string?> folder)
        {
            var row = new Grid { ColumnSpacing = 8, Padding = new Thickness(28, 0, 0, 0) };
            row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var open = Marked("folder", Loc.T("Open"), "SecondaryButtonStyle", () => _ = OpenWatchedAsync(folder()));
            AutomationProperties.SetName(open, Loc.T("Open") + ", " + name);
            AutomationProperties.SetName(change, Loc.T("Change…") + ", " + name);
            open.VerticalAlignment = change.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(change, 1); Grid.SetColumn(open, 2);
            row.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { Look.Text(name), about } }); row.Children.Add(change); row.Children.Add(open);
            return row;
        }
    }

    private void ShowWatch()
    {
        if (!_built || _libraryClosing) return;
        _watch.Visibility = _beforeWatch.Visibility = Visible(_watcher is not null && !_running);
        if (_watcher is not { } watcher || _running) return;
        var settings = watcher.Settings;
        var on = settings?.StartWithApp == true;
        var service = _session?.TranscriptionService;
        var sends = on && service is not null;
        var asks = sends && settings!.Service is not null && !MaySend(service);
        var files = settings is null ? [] : watcher.Files;
        var failed = files.Count(file => file.Status == "Failed");
        _showing = true; _watchSwitch.IsOn = on; _showing = false;
        _watchSwitch.Visibility = _watchOptions.Visibility = Visible(settings is not null);
        _watchChoose.Visibility = Visible(settings is null && watcher.Error is null);
        _watchAllow.Visibility = Visible(asks && watcher.Error is null);
        _watchRetry.Visibility = Visible(watcher.Error is not null);
        _watchTitle.Text = settings is null ? Loc.T("Watch a folder") : on ? Loc.T("Watching “{0}”", NameOfFolder(settings.Input)) : Loc.T("Watch “{0}”", NameOfFolder(settings.Input));
        AutomationProperties.SetName(_watchSwitch, _watchTitle.Text);
        var open = _watchOpen && settings is not null;
        _watchOptionsText.Text = open ? Loc.T("Less") : Loc.T("Folder options");
        AutomationProperties.SetName(_watchOptions, _watchOptionsText.Text);
        Unfold.Turn(_watchChevron, open);
        _watchMore.Visibility = Visible(open);

        var parts = new List<(string Text, string Brush, bool Strong)>();
        if (watcher.Error is { } error) parts.Add((error, "DangerBrush", false));
        else if (settings is null) parts.Add((Loc.T("New audio and video files in it become text by themselves"), "MutedBrush", false));
        else if (asks) parts.Add((Loc.T("Waits. Its files would be sent to {0}", service!.Value.Name), "WarningBrush", true));
        else
        {
            if (sends) parts.Add((Loc.T("Files are sent to {0}", service!.Value.Name), "WarningBrush", true));
            if (watcher.Unavailable && on) parts.Add((Loc.T("The folder is not available. It goes on when the folder is back."), "DangerBrush", false));
            else if (on && service is null && _session is { IsReady: false }) parts.Add((Loc.T("No model is ready"), "MutedBrush", false));
            else
            {
                var active = files.Count(file => watcher.Wanted && file.Status is "Processing" or "Queued");
                var today = files.Count(file => file is { Status: "Completed", DoneAt: { } done } && done.LocalDateTime.Date == DateTime.Today);
                if (active > 0) parts.Add((active == 1 ? Loc.T("1 file in progress") : Loc.T("{0} files in progress", active), "MutedBrush", false));
                if (today > 0) parts.Add((Loc.T("{0} done today", today), "MutedBrush", false));
                if (parts.Count == 0 && failed == 0) parts.Add((on ? Loc.T("Waiting for new files") : Loc.T("Off"), "MutedBrush", false));
            }
            if (failed > 0) parts.Add((Loc.T("{0} failed", failed), "DangerBrush", false));
        }
        var shown = string.Join('\n', parts) + Look.HighContrast + ActualTheme;
        if (shown != _watchShown)
        {
            _watchShown = shown;
            _watchHow.Inlines.Clear();
            foreach (var (text, brush, strong) in parts)
            {
                if (_watchHow.Inlines.Count > 0) _watchHow.Inlines.Add(new Run { Text = " · " });
                _watchHow.Inlines.Add(new Run { Text = text, Foreground = Look.Brush(brush), FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal });
            }
        }
        // Below the name when it is long or says where the files go.
        var below = _stacked || sends || watcher.Error is not null || settings is null;
        Grid.SetColumn(_watchHow, below ? 1 : 2); Grid.SetColumnSpan(_watchHow, below ? 2 : 1); Grid.SetRow(_watchHow, below ? 1 : 0); Grid.SetRowSpan(_watchHow, below ? 1 : 2);
        Grid.SetRowSpan(_watchTitle, below ? 1 : 2); Grid.SetColumnSpan(_watchTitle, below ? 2 : 1);

        if (!open) return;
        _watchSent.Visibility = Visible(sends);
        _watchSentText.Text = sends ? Loc.T("Every new file in this folder goes to {0} over the internet.", service!.Value.Name) : "";
        _watchFailed.Visibility = Visible(failed > 0);
        _watchFailedText.Text = failed == 1 ? Loc.T("1 file has no text in the folder.") : Loc.T("{0} files have no text in the folder.", failed);
        _watchFolder.Text = settings!.Input;
        var format = settings.Format switch { "srt" => Loc.T("Subtitles · SRT"), "vtt" => Loc.T("Subtitles · WebVTT"), _ => Loc.T("Plain text · TXT") };
        _watchTexts.Text = settings.Output == System.IO.Path.Combine(settings.Input, Subfolder) ? Loc.T("{0}, in the subfolder “{1}”", format, Subfolder) : Loc.T("{0}, in {1}", format, settings.Output);
    }

    // What the user does ----------------------------------------------------------------------

    private async Task SwitchWatchAsync(bool on)
    {
        if (_watcher is not { Settings: { } settings } watcher) return;
        if (!on) watcher.Switch(false);
        else if (Refusal(settings.Input) is { } refusal) Notify(refusal);
        else await StartWatchingAsync(settings);
        ShowWatch();
    }

    // Asks what has to be asked, saves it, and watches the folder. Says whether it is watched now.
    private async Task<bool> StartWatchingAsync(WatchedFolderSettings settings)
    {
        if (_watcher is not { } watcher || _session is not { } session || _watchAsking || _libraryClosing) return false;
        _watchAsking = true;
        try
        {
            var service = session.TranscriptionService;
            IReadOnlyList<WatchedRevision> there = [];
            try { there = await watcher.FindNewAsync(settings.Input); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // A folder that is away is watched as soon as it is back.
                if (settings.Input != watcher.Settings?.Input) { Notify(ex.Message); return false; }
            }
            var also = true;
            if (service is { } receiver && settings.Service != receiver.Id || there.Count > 0)
            {
                if (await AskAboutFolderAsync(settings.Input, service, there.Count) is not { } answer) return false;
                // Another service could have been chosen while the question was open. It is asked about then.
                also = answer;
            }
            if (_libraryClosing) return false;
            if (!also && !watcher.Skip(there) || !watcher.Configure(settings with { Service = service?.Id ?? "" }) || !watcher.Switch(true)) { Notify(watcher.Error ?? watcher.Status); return false; }
            AppDiagnostics.Write("recorder.watch.on");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.watch.start-failed", ex); Notify(Loc.T("The folder could not be changed.")); return false; }
        finally { _watchAsking = false; }
    }

    // Null when the user wants none of it, otherwise whether the files that are there are transcribed too.
    private async Task<bool?> AskAboutFolderAsync(string folder, (string Id, string Name)? service, int there)
    {
        var name = NameOfFolder(folder);
        var content = new StackPanel { Spacing = 12, Children = { new TextBlock { TextWrapping = TextWrapping.Wrap, Text = service is { } receiver
            ? Loc.T("{0} receives the sound of every new file in this folder, over the internet and without another question. Nothing is sent before you answer.", receiver.Name)
            : Loc.T("New audio and video files in it become text by themselves, on this PC.") } } };
        // What costs nothing and stays here is done for all of them.
        CheckBox? all = there == 0 ? null : new CheckBox { IsChecked = service is null, Content = there == 1 ? Loc.T("Also transcribe the file that is already there") : Loc.T("Also transcribe the {0} files that are already there", there) };
        if (all is not null) content.Children.Add(all);
        var models = false;
        var dialog = _confirmation = Dialogs.Confirmation(service is { } sent ? Loc.T("Send the files from “{0}” to {1}?", name, sent.Name) : Loc.T("Watch “{0}”?", name), content,
            service is null ? Loc.T("Watch") : Loc.T("Send and watch"));
        // Nothing leaves this PC, so there is nothing to hold back.
        if (service is null) dialog.DefaultButton = ContentDialogButton.Primary;
        if (service is not null)
        {
            content.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Look.Brush("MutedBrush"), Text = Loc.T("You are asked again when you choose another service.") });
            content.Children.Add(Look.Button(Loc.T("Use a model on this PC…"), "QuietButtonStyle", () => { models = true; dialog.Hide(); }));
        }
        try
        {
            var answer = await Dialogs.ShowAsync(this, dialog);
            if (models) ModelsRequested?.Invoke();
            return answer == ContentDialogResult.Primary ? all?.IsChecked == true || all is null : null;
        }
        finally { _confirmation = null; }
    }

    private string? Refusal(string folder) => _folders is { } folders && folders.Listed.Any(own => RecorderFolders.Same(own, folder))
        ? Loc.T("Your recordings are saved in this folder and have their own texts. Choose another one to watch.") : null;

    private async Task ChooseWatchedAsync()
    {
        if (_picking || _libraryClosing || XamlRoot is null || _watcher is not { } watcher) return;
        _picking = true;
        string? chosen = null;
        try
        {
            var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { Title = Loc.T("Watch a folder") };
            if (await picker.PickSingleFolderAsync() is { } folder) chosen = System.IO.Path.TrimEndingDirectorySeparator(folder.Path);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.watch.picker-failed", ex); Notify(Loc.T("The folder could not be opened.")); }
        finally { _picking = false; }
        if (chosen is null || _libraryClosing || watcher.Settings is { } current && RecorderFolders.Same(chosen, current.Input)) return;
        if (Refusal(chosen) is { } refusal) { Notify(refusal); return; }
        var before = watcher.Settings;
        // The texts stay beside the files unless the user chose a place for them.
        var output = before is null || before.Output == System.IO.Path.Combine(before.Input, Subfolder) || RecorderFolders.Same(before.Output, chosen) ? "" : before.Output;
        var settings = (before ?? new WatchedFolderSettings(chosen, "")) with { Input = chosen, Output = output };
        // Whoever chooses the first folder wants it watched. A folder that rests goes on resting.
        if (before is null or { StartWithApp: true }) await StartWatchingAsync(settings with { StartWithApp = before is not null });
        else if (!watcher.Configure(settings)) Notify(watcher.Error ?? watcher.Status);
        QueueList();
        ShowWatch();
    }

    private void ChooseWatchedTexts()
    {
        if (Watch is not { } settings) return;
        var beside = settings.Output == System.IO.Path.Combine(settings.Input, Subfolder);
        var picker = new ChoicePicker();
        picker.Configure(Loc.T("Texts"), "file", Loc.T("Watch folder output format"));
        picker.SetOptions([
            new("txt", Loc.T("Plain text · TXT"), Loc.T("Works with every model")),
            new("srt", Loc.T("Subtitles · SRT"), Loc.T("Requires actual provider timestamps")),
            new("vtt", Loc.T("Subtitles · WebVTT"), Loc.T("Requires actual provider timestamps")),
            new(OtherFolder, Loc.T("Another folder for the texts…"), beside ? Loc.T("Now in the subfolder “{0}”", Subfolder) : settings.Output),
            .. beside ? Array.Empty<Choice>() : [new Choice("", Loc.T("Use the subfolder “{0}”", Subfolder), Loc.T("Beside the files"))]
        ], settings.Format);
        picker.SelectionChanged += chosen => _ = UseTextsAsync(chosen);
        picker.OpenAt(_watchFormat, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }, keyboard: _watchFormat.FocusState == FocusState.Keyboard);
    }

    private async Task UseTextsAsync(string chosen)
    {
        if (_watcher is not { Settings: { } settings } watcher || _picking || _libraryClosing || XamlRoot is null) return;
        if (chosen is "txt" or "srt" or "vtt") settings = settings with { Format = chosen };
        else if (chosen.Length == 0) settings = settings with { Output = "" };
        else
        {
            _picking = true;
            try
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { Title = Loc.T("Save the texts in") };
                if (await picker.PickSingleFolderAsync() is not { } folder || _libraryClosing) return;
                settings = (watcher.Settings ?? settings) with { Output = folder.Path };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.watch.picker-failed", ex); Notify(Loc.T("The folder could not be opened.")); return; }
            finally { _picking = false; }
        }
        if (!watcher.Configure(settings)) Notify(watcher.Error ?? watcher.Status);
        ShowWatch();
    }

    private async Task OpenWatchedAsync(string? folder)
    {
        try { if (folder is null || !await global::Windows.System.Launcher.LaunchFolderPathAsync(folder)) Notify(Loc.T("The folder could not be opened.")); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notify(Loc.T("The folder could not be opened.")); }
    }

    // One file, or all that failed. The answer about the service counts here, too.
    private async Task RetryWatchedAsync(WatchedFile? file)
    {
        if (_watcher is not { Settings: { } settings } watcher || _session is not { } session || _watchAsking || _libraryClosing) return;
        if (session.TranscriptionService is { } service && settings.Service != service.Id && file?.Result is null)
        {
            _watchAsking = true;
            try { if (await AskAboutFolderAsync(settings.Input, service, 0) is null || !watcher.Configure(settings with { Service = service.Id })) return; }
            finally { _watchAsking = false; }
        }
        if (!(file is null ? watcher.RetryFailures() : watcher.Retry(file)) && watcher.Error is { } error) Notify(error);
    }
}
