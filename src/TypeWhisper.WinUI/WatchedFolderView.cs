using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>The page for the watched folder: new files there become texts in another folder without a click.</summary>
internal sealed partial class WatchedFolderView : UserControl
{
    private const int MostFiles = 40;
    private readonly WatchedFolderProcessor _watcher = new(WinUIProfile.DataPath("watched-folder.json"));
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly StackPanel _files = new() { Spacing = 8 };
    private readonly TextBox _input, _output;
    private readonly HandCursorButton _browseInput, _browseOutput, _start, _retry, _open;
    private readonly ChoicePicker _format = new();
    private readonly ToggleSwitch _withApp = AppToggleSwitch.Create(false);
    private readonly SettingsRow _folderRow;
    private readonly TextBlock _state = Look.Text("", 13, "MutedBrush"), _sent = Look.Text("", 13, "AccentBrush");
    private LocalDictationSession? _session;
    private string _shown = "";
    private bool _picking, _closing;

    internal WatchedFolderView()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch; VerticalContentAlignment = VerticalAlignment.Stretch;
        _input = Field(Loc.T("Watch folder"), Loc.T("Choose a folder…"));
        _output = Field(Loc.T("Save transcripts to (optional)"), Loc.T("Subfolder “Transcripts”"));
        _browseInput = Browse(_input, Loc.T("Watch folder"));
        _browseOutput = Browse(_output, Loc.T("Save transcripts to (optional)"));
        _format.Configure(Loc.T("Output format"), "file", Loc.T("Watch folder output format"));
        _format.Width = 220; _format.UseRowHeight();
        AutomationProperties.SetName(_withApp, Loc.T("Resume watching when TypeWhisper starts"));
        _start = Look.Button("", "PrimaryButtonStyle", StartOrPause);
        _retry = Look.Button(Loc.T("Retry failed"), "SecondaryButtonStyle", () => { if (_watcher.Error is not null) _watcher.RetrySavingProgress(); else _watcher.RetryFailures(); });
        _open = Look.Button(Loc.T("Open the texts"), "SecondaryButtonStyle", () => _ = OpenTextsAsync());
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        _state.VerticalAlignment = VerticalAlignment.Center;

        var card = new SettingsCard();
        card.Children.Add(_folderRow = new SettingsRow("WatchFolderPath").Set(Loc.T("Watch folder"), Loc.T("Audio and video files in it are transcribed, new ones and those already there. Subfolders are left out, and the originals stay."), Line(_input, _browseInput)));
        card.Children.Add(new SettingsRow("WatchFolderOutputPath").Set(Loc.T("Save the texts in"), Loc.T("Without a choice they go to the subfolder “Transcripts”."), Line(_output, _browseOutput)));
        card.Children.Add(new SettingsRow("WatchFolderOutputFormat").Set(Loc.T("Output format"), Loc.T("Subtitles need a model that returns times."), _format));
        card.Children.Add(new SettingsRow("WatchFolderAutoStart").Set(Loc.T("Resume watching when TypeWhisper starts"), "", _withApp));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _start, _open, _retry } };
        var body = new StackPanel { Spacing = 16, MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Stretch, Children = { card, actions, new StackPanel { Spacing = 4, Children = { _state, _sent } }, _files } };
        Content = new ScrollViewer { Content = body, Padding = new Thickness(12, 4, 12, 16), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        _watcher.Changed += () =>
        {
            FollowTimer();
            if (DispatcherQueue.HasThreadAccess) Show(); else DispatcherQueue.Enqueue(Show);
        };
        _timer.Tick += async (_, _) =>
        {
            if (_session is { } session && !_closing) await _watcher.PollAsync(session.CanTranscribeFile, (path, stage, ct) => session.TranscribeMediaFileAsync(path, stage, null, ct));
        };
        Loaded += (_, _) => Show();
        FollowTimer();
        Fill();

        static Grid Line(TextBox field, Button browse)
        {
            var line = new Grid { ColumnSpacing = 8, Width = 380 };
            line.ColumnDefinitions.Add(new()); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(browse, 1); line.Children.Add(field); line.Children.Add(browse);
            return line;
        }

        static TextBox Field(string name, string hint)
        {
            var field = new TextBox { PlaceholderText = hint, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(field, name);
            return field;
        }
    }

    internal void Connect(LocalDictationSession session)
    {
        _session = session;
        if (_watcher.Settings?.StartWithApp == true) _watcher.Start();
        session.Changed += () => DispatcherQueue.Enqueue(() => { if (IsLoaded) Show(); });
    }

    internal void Present() { if (!_watcher.Watching && !_watcher.Busy) Fill(); }

    internal Task ShutdownAsync()
    {
        _closing = true;
        IsEnabled = false;
        _timer.Stop();
        return _watcher.ShutdownAsync();
    }

    // Polling does nothing while paused, so the timer only runs while watching instead of waking the app every 3 seconds
    // all day. Every change of Watching raises Changed.
    private void FollowTimer()
    {
        if (!_watcher.Watching) _timer.Stop();
        else if (!_timer.IsEnabled) _timer.Start();
    }

    private void Fill()
    {
        var settings = _watcher.Settings ?? new("", "");
        _input.Text = settings.Input;
        // The folder nobody chose is shown as such.
        _output.Text = settings.Output == System.IO.Path.Combine(settings.Input, "Transcripts") ? "" : settings.Output;
        _format.SetOptions([new("txt", Loc.T("Plain text · TXT"), Loc.T("Works with every model")),
            new("srt", Loc.T("Subtitles · SRT"), Loc.T("Requires actual provider timestamps")),
            new("vtt", Loc.T("Subtitles · WebVTT"), Loc.T("Requires actual provider timestamps"))], settings.Format);
        _withApp.IsOn = settings.StartWithApp;
    }

    private void Show()
    {
        if (_closing || !IsLoaded) return;
        var active = _watcher.Watching || _watcher.Busy;
        foreach (var control in new Control[] { _input, _output, _browseInput, _browseOutput, _format, _withApp }) control.IsEnabled = !active;
        _start.Content = active ? Loc.T("Pause watching") : Loc.T("Start watching");
        _start.IsEnabled = active ? _watcher.Watching : _watcher.Error is null;
        _open.Visibility = _watcher.Settings is null ? Visibility.Collapsed : Visibility.Visible;
        var state = _watcher.Error ?? _watcher.Status;
        if (_state.Text != state) { _state.Text = state; Look.Announce(_state); }
        _state.Foreground = Look.Brush(_watcher.Error is null ? "MutedBrush" : "DangerBrush");
        _sent.Text = _session?.TranscriptionService is { } service ? Loc.T("The sound of every file in the folder is sent to {0} while watching is on.", service.Name) : "";
        _sent.Visibility = _sent.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var files = _watcher.Files;
        _retry.Content = _watcher.Error is not null ? Loc.T("Retry saving") : Loc.T("Retry failed");
        _retry.Visibility = _watcher.Error is not null || files.Any(file => file.Status == "Failed") ? Visibility.Visible : Visibility.Collapsed;
        _retry.IsEnabled = !_watcher.Busy;
        var shown = string.Join("|", files.Select(file => file.Id + file.Status + file.Message));
        if (shown == _shown) return;
        _shown = shown;
        _files.Children.Clear();
        foreach (var file in files.Reverse().OrderByDescending(file => file.Status == "Failed").Take(MostFiles)) _files.Children.Add(FileCard(file));
        if (files.Count > MostFiles) _files.Children.Add(Look.Caption(Loc.T("Showing 40 recent files, with failures first. All exported transcripts remain in the output folder.")));
    }

    private FrameworkElement FileCard(WatchedFile file)
    {
        var name = Look.Text(System.IO.Path.GetFileName(file.Path)); name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis;
        var words = new StackPanel { Spacing = 2, Children = { name, Look.Caption(Loc.T(file.Status) + (file.Message is null ? "" : " · " + file.Message), file.Status == "Failed" ? "DangerBrush" : "MutedBrush") } };
        if (file.Result is not { } result) return new Border { Child = words, Padding = new Thickness(16, 12, 16, 12), CornerRadius = Look.CardRadius, Background = Look.Brush("SurfaceBrush") };
        // The text is only laid out for a file the user opens.
        var fold = new Expander { Style = Look.Style("FoldOutStyle"), Header = words, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(fold, Loc.T("Open transcript for {0}", System.IO.Path.GetFileName(file.Path)));
        fold.Expanding += (_, _) =>
        {
            if (fold.Content is not null) return;
            var text = Look.Text(result.Text); text.IsTextSelectionEnabled = true;
            var copy = Look.Button(Loc.T("Copy text"), "SecondaryButtonStyle", () => _state.Text = ClipboardText.TrySet(result.Text) ? Loc.T("Transcript copied.") : Loc.T("Clipboard is unavailable. Select the text to copy it."));
            fold.Content = new StackPanel { Spacing = 12, Children = { text, Look.Caption(result.DisplayName ?? result.Model), copy } };
        };
        return fold;
    }

    private void StartOrPause()
    {
        if (_watcher.Watching) { _watcher.Stop(); return; }
        // New recordings would be transcribed here a second time.
        if (_session?.RecorderPreferences.Current.Folder is { } recordings && System.IO.Path.IsPathFullyQualified(_input.Text.Trim()) && RecorderFolders.Same(_input.Text.Trim(), recordings))
        {
            _state.Text = Loc.T("New recordings are saved in this folder. Choose another one to watch.");
            _state.Foreground = Look.Brush("DangerBrush");
            Look.Announce(_state);
            return;
        }
        if (_watcher.Configure(new(_input.Text.Trim(), _output.Text.Trim(), _format.SelectedId, _withApp.IsOn))) _watcher.Start();
        Show();
        // The buttons that were pressed are still there, only the fields are locked.
        _start.Focus(FocusState.Programmatic);
    }

    private HandCursorButton Browse(TextBox field, string name)
    {
        var browse = Look.Button(Loc.T("Browse…"), "SecondaryButtonStyle", async () =>
        {
            if (_picking || XamlRoot is null) return;
            _picking = true;
            try
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { Title = name };
                if (await picker.PickSingleFolderAsync() is { } folder && !_closing) field.Text = folder.Path;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _state.Text = Loc.T("The folder picker could not be opened. You can enter the path directly."); }
            finally { _picking = false; }
        });
        AutomationProperties.SetName(browse, Loc.T("Browse {0}", name));
        return browse;
    }

    private async Task OpenTextsAsync()
    {
        if (_watcher.Settings is not { } settings) return;
        try { await Launcher.LaunchFolderPathAsync(settings.Output); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _state.Text = Loc.T("The export folder could not be opened."); }
    }
}
