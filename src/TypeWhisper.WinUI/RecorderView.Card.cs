using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The card on top: what is recorded, the button that starts it, and the recording while it runs.
public sealed partial class RecorderView
{
    private readonly ComputerSoundMeter _meter = new();
    private bool _built;
    // Whether the card shows a recording: one that runs, is being saved or could not be saved.
    private bool _running;
    private HandCursorButton? _record, _stop, _pause;
    private TextBox? _name;
    private Border _card = null!, _afterSession = null!, _beforeTexts = null!;
    private Grid _sessionRow = null!, _sources = null!, _textsRow = null!;
    private TextBlock _time = null!, _sessionState = null!;
    private StageWave _wave = null!;
    private StackPanel _notices = null!;
    private RecorderSourcePart _computer = null!, _microphone = null!;
    private TypeWhisperGlyph _textsIcon = null!;
    private TextBlock _textsTitle = null!, _textsHow = null!;
    private ToggleSwitch _textsSwitch = null!;
    private HandCursorButton _textsModels = null!;
    private Grid _textsAbout = null!;
    private Grid _rescue = null!;
    private TextBlock _rescueText = null!;
    private IReadOnlyList<(string Text, bool Problem)> _shownNotices = [];
    // The card sets its switches itself, which is no choice of the user.
    private bool _showing;
    private bool _stacked;

    /// <summary>Raised when the user wants to go to another page.</summary>
    internal event Action<string>? PageRequested;

    private void Build()
    {
        if (_built) return;
        _built = true;
        var page = new Grid { Padding = new Thickness(12, 0, 12, 0), Background = Look.Brush("InkBrush"), AllowDrop = true };
        page.RowDefinitions.Add(new() { Height = GridLength.Auto }); page.RowDefinitions.Add(new()); page.RowDefinitions.Add(new() { Height = GridLength.Auto });
        // A low window or large text leaves the list its room: then the card scrolls.
        var card = new ScrollViewer { Content = BuildCard(), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        page.Children.Add(card);
        BuildList(page);
        BuildDrop(page);
        Content = page;
        KeyDown += Page_KeyDown;
        SizeChanged += (_, _) => { card.MaxHeight = Math.Max(160, ActualHeight - 200); ArrangeCard(); };
    }

    private StackPanel BuildCard()
    {
        _computer = new RecorderSourcePart("desktop", Loc.T("Computer sound"));
        _microphone = new RecorderSourcePart("microphone", Loc.T("Microphone"));
        _computer.Switched += on => ChooseSource(on, computer: true);
        _microphone.Switched += on => ChooseSource(on, computer: false);
        _computer.DeviceRequested += (place, keyboard) => _ = ChooseOutputAsync(place, keyboard);
        _microphone.DeviceRequested += (place, keyboard) => _ = ChooseMicrophoneAsync(place, keyboard);
        _record = Marked("record", Loc.T("Record"), "PrimaryButtonStyle", () => _ = RunRecorderAsync());
        _stop = Marked("stop", Loc.T("Stop"), "PrimaryButtonStyle", () => _ = RunRecorderAsync());
        foreach (var button in new[] { _record, _stop })
        {
            // A contrast theme has no red of its own.
            if (!Look.HighContrast) button.Background = Look.Brush("RecordBrush");
            button.MinHeight = 40; button.Padding = new Thickness(18, 8, 18, 8);
            button.VerticalAlignment = VerticalAlignment.Center;
        }
        AutomationProperties.SetAutomationId(_record, "RecorderStart");
        AutomationProperties.SetAutomationId(_stop, "RecorderStop");
        _pause = Marked("pause", Loc.T("Pause"), "SecondaryButtonStyle", async () =>
        {
            using var focus = new FocusReturn(_pause!);
            await PauseOrResumeAsync();
            focus.Return();
        });
        _pause.MinHeight = 40; _pause.VerticalAlignment = VerticalAlignment.Center;

        _name = new TextBox { PlaceholderText = Loc.T("Name this recording"), MaxLength = 64, VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
        AutomationProperties.SetName(_name, Loc.T("Name of the recording"));
        _name.TextChanged += (_, _) => _recordingTitle = _name.Text;
        _time = Look.Text("0:00", 26); _time.TextWrapping = TextWrapping.NoWrap; _time.VerticalAlignment = VerticalAlignment.Center;
        // Digits of one width keep the wave beside them in its place.
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(_time, FontNumeralAlignment.Tabular);
        _wave = new StageWave { VerticalAlignment = VerticalAlignment.Center };
        _sessionState = Look.Text("", 13, "MutedBrush"); _sessionState.TextWrapping = TextWrapping.NoWrap; _sessionState.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(_sessionState, AutomationLiveSetting.Polite);
        _sessionRow = new Grid { ColumnSpacing = 16, Padding = new Thickness(0, 14, 0, 14), Visibility = Visibility.Collapsed };
        for (var column = 0; column < 4; column++) _sessionRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _sessionRow.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        _sessionRow.RowDefinitions.Add(new() { Height = GridLength.Auto }); _sessionRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var course = new Grid { Children = { _wave, _sessionState } };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _pause, _stop } };
        Grid.SetColumn(_time, 1); Grid.SetColumn(course, 2); Grid.SetColumn(buttons, 3);
        _sessionRow.Children.Add(_name); _sessionRow.Children.Add(_time); _sessionRow.Children.Add(course); _sessionRow.Children.Add(buttons);

        _sources = new Grid { ColumnSpacing = 24, Padding = new Thickness(0, 14, 0, 14) };
        _sources.ColumnDefinitions.Add(new()); _sources.ColumnDefinitions.Add(new()); _sources.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _sources.RowDefinitions.Add(new() { Height = GridLength.Auto }); _sources.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _sources.Children.Add(_computer); _sources.Children.Add(_microphone); _sources.Children.Add(_record);
        Grid.SetColumn(_record, 2);

        _notices = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 14), Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(_notices, AutomationLiveSetting.Polite);

        _textsIcon = new TypeWhisperGlyph { Kind = "text", Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") };
        _textsTitle = Look.Text(Loc.T("Transcribe after stopping")); _textsTitle.VerticalAlignment = VerticalAlignment.Center;
        _textsHow = Look.Text("", 13, "MutedBrush"); _textsHow.VerticalAlignment = VerticalAlignment.Center;
        // The switch leaves room for a word beside it. Without one it ends where the button above it ends.
        _textsSwitch = AppToggleSwitch.Create(false); _textsSwitch.Margin = new Thickness(0, 0, -12, 0);
        AutomationProperties.SetName(_textsSwitch, Loc.T("Transcribe after stopping"));
        AutomationProperties.SetAutomationId(_textsSwitch, "RecorderTranscribeAfterStopping");
        _textsSwitch.Toggled += (_, _) => { if (!_showing) SwitchTexts(_textsSwitch.IsOn); };
        _textsModels = Look.Button(Loc.T("Choose a model"), "QuietButtonStyle", () => ModelsRequested?.Invoke());
        var how = new Grid { ColumnSpacing = 5, VerticalAlignment = VerticalAlignment.Center };
        how.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); how.ColumnDefinitions.Add(new());
        var model = BuildModelChoice(); Grid.SetColumn(model, 1);
        how.Children.Add(_textsHow); how.Children.Add(model); _textsAbout = how;
        _textsRow = new Grid { ColumnSpacing = 12, RowSpacing = 2, Padding = new Thickness(0, 8, 0, 8), Tag = "RecorderTranscribeAfterStopping" };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) _textsRow.ColumnDefinitions.Add(new() { Width = width });
        _textsRow.RowDefinitions.Add(new() { Height = GridLength.Auto }); _textsRow.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRowSpan(_textsIcon, 2); Grid.SetColumn(_textsTitle, 1);
        Grid.SetColumn(_textsModels, 3); Grid.SetRowSpan(_textsModels, 2); Grid.SetColumn(_textsSwitch, 4); Grid.SetRowSpan(_textsSwitch, 2);
        _textsRow.Children.Add(_textsIcon); _textsRow.Children.Add(_textsTitle); _textsRow.Children.Add(_textsAbout); _textsRow.Children.Add(_textsModels); _textsRow.Children.Add(_textsSwitch);

        _afterSession = Line(); _beforeTexts = Line(); _beforeLive = Line(); _beforeWatch = Line();
        var body = new StackPanel { Children = { _sessionRow, _afterSession, _sources, _notices, _beforeLive, BuildLive(), _beforeTexts, _textsRow, BuildOptions(), _beforeWatch, BuildWatch() } };
        _card = new Border { Child = body, Padding = new Thickness(16, 0, 16, 0), CornerRadius = Look.CardRadius, Background = Look.Brush("SurfaceBrush"), BorderThickness = new Thickness(1.5) };

        _rescueText = Look.Text("", 13); _rescueText.VerticalAlignment = VerticalAlignment.Center;
        _rescue = Strip("restore", _rescueText, problem: false, Look.Button(Loc.T("Rescue"), "SecondaryButtonStyle", () => PageRequested?.Invoke("Files & recovery")));
        _rescue.Visibility = Visibility.Collapsed;
        if (_session is { } session) session.Recovery.Changed += () => DispatcherQueue.Enqueue(() => { if (_presented) ShowRescue(); });
        _folderText = Look.Text("", 13); _folderText.VerticalAlignment = VerticalAlignment.Center;
        _folderStrip = Strip("info", _folderText, problem: true, Look.Button(Loc.T("Change…"), "SecondaryButtonStyle", ChooseFolder));
        _folderStrip.Visibility = Visibility.Collapsed;
        return new StackPanel { Spacing = 10, Tag = SettingsPlaces.RecorderSources, Children = { _card, _folderStrip, _rescue } };
    }

    private static Border Line() => new() { Height = 1, Background = Look.Brush("HairlineBrush") };

    // A button with a mark before its text. The dot to record and the square to stop have no icon in the font of Windows.
    private static HandCursorButton Marked(string mark, string text, string style, Action click)
    {
        var button = Look.Button("", style, click);
        Mark(button, mark, text);
        return button;
    }

    private static void Mark(HandCursorButton button, string mark, string text)
    {
        if (button.Tag as string == mark + text) return;
        button.Tag = mark + text;
        FrameworkElement icon = mark switch
        {
            "record" => new Border { Width = 13, Height = 13, CornerRadius = new CornerRadius(6.5), BorderThickness = new Thickness(3.5), BorderBrush = Look.Brush("OnSelectionBrush") },
            "stop" => new Border { Width = 11, Height = 11, CornerRadius = new CornerRadius(2), Background = Look.Brush("OnSelectionBrush") },
            _ => new TypeWhisperGlyph { Kind = mark, Width = 14, Height = 14, Inverse = ReferenceEquals(button.Style, Look.Style("PrimaryButtonStyle")) }
        };
        icon.VerticalAlignment = VerticalAlignment.Center;
        button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { icon, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = button.Foreground } } };
        AutomationProperties.SetName(button, text);
    }

    // News on a blue ground, sound that leaves this PC on an orange one, a problem on a red one.
    private static Grid Strip(string icon, TextBlock text, bool problem, FrameworkElement? action = null, bool warning = false)
    {
        var strip = new Grid { ColumnSpacing = 12, CornerRadius = Look.ControlRadius };
        strip.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); strip.ColumnDefinitions.Add(new()); strip.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var ground = new Border { CornerRadius = Look.ControlRadius, Background = Look.HighContrast ? null : Look.Brush(problem ? "DangerBrush" : warning ? "WarningBrush" : "SelectionSurfaceBrush"), Opacity = (problem || warning) && !Look.HighContrast ? 0.12 : 1,
            BorderBrush = Look.Brush(problem ? "DangerBrush" : warning ? "WarningBrush" : "AccentBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) };
        Grid.SetColumnSpan(ground, 3);
        var mark = new TypeWhisperGlyph { Kind = icon, Width = 15, Height = 15, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush(problem ? "DangerBrush" : warning ? "WarningBrush" : "AccentBrush") };
        text.Margin = new Thickness(0, 10, action is null ? 12 : 0, 10);
        Grid.SetColumn(text, 1);
        strip.Children.Add(ground); strip.Children.Add(mark); strip.Children.Add(text);
        if (action is null) return strip;
        action.Margin = new Thickness(0, 6, 8, 6); action.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(action, 2); strip.Children.Add(action);
        return strip;
    }

    // Side by side when there is room for both sources and the button, one below the other otherwise.
    private void ArrangeCard()
    {
        if (!_built || ActualWidth <= 0) return;
        var room = SettingsWindow.TextRoom(ActualWidth);
        _stacked = room < 780;
        Grid.SetRow(_microphone, _stacked ? 1 : 0); Grid.SetColumn(_microphone, _stacked ? 0 : 1);
        Grid.SetColumnSpan(_computer, _stacked ? 2 : 1); Grid.SetColumnSpan(_microphone, _stacked ? 2 : 1);
        Grid.SetRowSpan(_record!, _stacked ? 2 : 1);
        // Too narrow for the name beside the time: it gets a line of its own.
        var folded = room < 700;
        _sessionRow.RowSpacing = folded ? 12 : 0;
        _name!.Width = folded ? double.NaN : 240;
        Grid.SetColumnSpan(_name, folded ? 4 : 1);
        foreach (var part in _sessionRow.Children.OfType<FrameworkElement>().Skip(1)) Grid.SetRow(part, folded ? 1 : 0);
        Grid.SetColumn(_time, folded ? 0 : 1);
        RefreshCard();
    }

    private void ShowWave()
    {
        var state = _recorder?.State;
        var moves = state == RecorderState.Recording && SettingsWindow.TextRoom(ActualWidth) >= 520;
        _wave.Visibility = moves ? Visibility.Visible : Visibility.Collapsed;
        _wave.Running = state is RecorderState.Recording or RecorderState.Paused;
        _wave.Moving = moves && Seen;
    }

    private void RefreshCard()
    {
        if (!_built) return;
        var state = _recorder?.State ?? RecorderState.Ready;
        var busy = _recorder?.Busy == true;
        var active = state is RecorderState.Recording or RecorderState.Paused;
        var failed = state == RecorderState.SaveFailed;
        var preferences = _recorderPreferences?.Current ?? new RecorderPreferences();
        _running = active || failed || state == RecorderState.Saving;
        if (_running) preferences = _preferencesAtStart;
        _card.BorderBrush = Look.Brush(_running ? Look.HighContrast ? "DangerBrush" : "RecordBrush" : Look.HighContrast ? "HairlineBrush" : "SurfaceBrush");
        _sessionRow.Visibility = _afterSession.Visibility = Visible(_running);
        _record!.Visibility = _textsRow.Visibility = _beforeTexts.Visibility = Visible(!_running);
        _record.IsEnabled = _recorder is not null && !busy && (preferences.MicrophoneEnabled || preferences.SystemAudioEnabled);
        _stop!.IsEnabled = !busy;
        Mark(_stop, failed ? "restore" : "stop", failed ? Loc.T("Retry save") : Loc.T("Stop"));
        _pause!.Visibility = Visible(active);
        _pause.IsEnabled = active && !busy && !_automaticStop;
        Mark(_pause, state == RecorderState.Paused ? "play" : "pause", state == RecorderState.Paused ? Loc.T("Resume") : Loc.T("Pause"));
        _name!.IsEnabled = active || failed;
        _time.Text = RecordingList.Clock(active ? ActiveDuration : _recorder?.Duration ?? TimeSpan.Zero);
        var about = state switch { RecorderState.Paused => Loc.T("Paused"), RecorderState.Saving => Loc.T("Saving…"), _ => "" };
        if (_sessionState.Text != about) { _sessionState.Text = about; if (about.Length > 0) Look.Announce(_sessionState); }
        ShowWave();
        ShowSources(preferences, active, busy);
        ShowTexts();
        ShowNotices(active);
        FollowLiveText();
        ShowWatch();
        ShowRescue();
    }

    private static Visibility Visible(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private void ShowSources(RecorderPreferences preferences, bool active, bool busy)
    {
        _showing = true;
        _computer.Visibility = Visible(!_running || preferences.SystemAudioEnabled);
        _microphone.Visibility = Visible(!_running || preferences.MicrophoneEnabled);
        _computer.Show(preferences.SystemAudioEnabled, switchable: !_running, enabled: !busy);
        // The microphone stays closed until something is recorded, and a level that never moves would look broken.
        _microphone.Show(preferences.MicrophoneEnabled, switchable: !_running, enabled: !busy, listens: _running);
        _showing = false;
        _sources.RowSpacing = _stacked && _computer.Visibility == _microphone.Visibility ? 14 : 0;
        if (_recorder?.State == RecorderState.Recording && _capture is { } capture)
        {
            _computer.Say(capture.ComputerSound.Missing ? Loc.T("Not connected") : capture.ComputerSound.Moved ? Loc.T("Now from {0}", Device(capture.ComputerSound.Device)) : Device(capture.ComputerSound.Device),
                capture.ComputerSound.Missing, capture.ComputerSound.Moved);
            _microphone.Say(capture.Microphone.Missing ? Loc.T("Not connected") : capture.Microphone.Moved ? Loc.T("Now {0}", Device(capture.Microphone.Device)) : Device(capture.Microphone.Device),
                capture.Microphone.Missing, capture.Microphone.Moved);
        }
        // During a pause the devices are the ones it goes on with.
        else if (!_running || active)
        {
            if (preferences.SystemAudioEnabled) _computer.Say(_meter.Missing ? Loc.T("Not connected") : Device(_meter.Device), _meter.Missing);
            else _computer.Explain(Loc.T("What you hear, for example a call"));
            if (preferences.MicrophoneEnabled) _microphone.Say(_microphoneFound is { Name: null } ? Loc.T("Not connected") : Device(_microphoneFound?.Name), _microphoneFound is { Name: null });
            else _microphone.Explain(Loc.T("Add your own voice"));
        }

        // Until Windows says which device it is.
        static string Device(string? name) => string.IsNullOrWhiteSpace(name) ? "…" : name;
    }

    // Whether the page is on the screen. Behind a minimized window nothing has to move.
    private bool Seen => _built && _presented && XamlRoot?.IsHostVisible == true;

    private void ShowLevels()
    {
        if (!Seen) return;
        if (_recorder?.State == RecorderState.Recording && _capture is { } capture)
        {
            var (microphone, computer) = capture.TakeLevels();
            _computer.Level(computer); _microphone.Level(microphone);
            _wave.Add((float)LogoBars.PeakLoudness(Math.Max(microphone, computer)));
            return;
        }
        _computer.Level(_running ? 0 : _meter.Level); _microphone.Level(0);
        var paused = _recorder?.State == RecorderState.Paused;
        if ((!_running || paused) && (paused ? _preferencesAtStart : _recorderPreferences?.Current) is { SystemAudioEnabled: true } && _computer.Shown != (_meter.Device, _meter.Missing, _meter.Instead))
        {
            _computer.Shown = (_meter.Device, _meter.Missing, _meter.Instead);
            RefreshCard();
        }
    }

    private void ChooseSource(bool on, bool computer)
    {
        if (_showing || _recorderPreferences is not { } preferences) return;
        preferences.Save(computer ? preferences.Current with { SystemAudioEnabled = on } : preferences.Current with { MicrophoneEnabled = on });
        Refresh();
        if (on && !computer) FindMicrophone();
    }

    // Texts after the recording -----------------------------------------------------------

    private void ShowTexts()
    {
        if (!_built || _session is not { } session || _recorderPreferences is not { } preferences) return;
        var service = TextService;
        var current = preferences.Current;
        // A service the user said no to gets nothing, so the switch is off for it. Turning it on asks again.
        var on = current.TranscribeAfterStopping && !(service is { } refused && current.AskedService == refused.Id && !current.ServiceAllowed);
        _showing = true; _textsSwitch.IsOn = on; _showing = false;
        var cloud = on && service is not null;
        var missing = service is null && !session.IsReady && OwnModel is null;
        _textsIcon.Kind = cloud ? "upload" : "text";
        var (sentence, name) = !on ? (Loc.T("Recordings stay without text"), null) : service is { } sent ? (Loc.T("The sound is sent to {0}", sent.Name), sent.Name)
            : missing ? (Loc.T("No model is ready"), null) : (Loc.T("With {0}, on this PC", TextModelName(session)), TextModelName(session));
        SayModel(sentence, name);
        _textsHow.Foreground = Look.Brush(cloud ? "AccentBrush" : "MutedBrush");
        _textsHow.FontWeight = cloud ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        _textsModels.Visibility = Visible(on && missing);
        // Where the sound goes must not be overlooked, so it gets a line of its own.
        var below = cloud || _stacked;
        Grid.SetColumn(_textsAbout, below ? 1 : 2); Grid.SetColumnSpan(_textsAbout, below ? 2 : 1); Grid.SetRow(_textsAbout, below ? 1 : 0); Grid.SetRowSpan(_textsAbout, below ? 1 : 2);
        Grid.SetRowSpan(_textsTitle, below ? 1 : 2); Grid.SetColumnSpan(_textsTitle, below ? 2 : 1);
        ShowOptions();
    }

    private void SwitchTexts(bool on)
    {
        if (_recorderPreferences is not { } preferences) return;
        var current = preferences.Current;
        preferences.Save(current with { TranscribeAfterStopping = on, AskedService = on && !current.ServiceAllowed ? null : current.AskedService });
        ShowTexts();
    }

    // Notices -----------------------------------------------------------------------------

    private void ShowNotices(bool active)
    {
        var notices = new List<(string Text, bool Problem)>();
        if (_recorder?.Error is { Length: > 0 } error) notices.Add((error, true));
        else if (_recorder?.State == RecorderState.SaveFailed) notices.Add((Loc.T("Could not save. The sound is kept, so you can try again."), true));
        if (_recorderPreferences?.Error is { Length: > 0 } unsaved) notices.Add((unsaved, true));
        var remaining = RecorderController.MaximumDuration - ActiveDuration;
        if (active && remaining <= RecorderController.LimitWarning)
            notices.Add((Loc.T("This recording stops and is saved automatically in {0} min, at the {1}-hour limit.", Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)), (int)RecorderController.MaximumDuration.TotalHours), false));
        else if (LimitNotice() is { } limit) notices.Add((limit, false));
        if (_running && _capture is { } capture) notices.AddRange(capture.Notices);
        if (!_running && _recorderPreferences?.Current is { } chosen)
        {
            if (OwnModelNotice() is { } instead) notices.Add((instead, false));
            if (chosen.SystemAudioEnabled && _meter is { Instead: true, Missing: false, Device: { } output }) notices.Add((RecorderSourceMonitor.DescribeInstead(chosen.OutputDeviceName ?? "", output), false));
            if (chosen.MicrophoneEnabled && _microphoneFound is { InsteadOf: { } missing, Name: { } input }) notices.Add((RecorderSourceMonitor.DescribeInstead(missing, input), false));
        }
        if (_shownNotices.SequenceEqual(notices)) return;
        var news = notices.Any(notice => !_shownNotices.Contains(notice));
        _shownNotices = notices;
        _notices.Children.Clear();
        foreach (var (text, problem) in notices) _notices.Children.Add(Strip("info", Look.Text(text, 13), problem));
        _notices.Visibility = Visible(notices.Count > 0);
        AutomationProperties.SetName(_notices, string.Join(" ", notices.Select(notice => notice.Text)));
        if (news) Look.Announce(_notices);
    }

    // Dictations that ended before their text was there. Their sound is only kept if the user wanted that.
    private void ShowRescue()
    {
        var kept = _session?.Recovery.Recordings;
        _rescue.Visibility = Visible(!_running && kept is { Count: > 0 });
        if (kept is not { Count: > 0 }) return;
        var latest = kept.MaxBy(recording => recording.CreatedAt)!;
        _rescueText.Text = kept.Count == 1
            ? Loc.T("A dictation did not finish. Its sound is still here: {0}, {1} min.", FlyoutContents.When(latest.CreatedAt.UtcDateTime, DateTimeOffset.Now, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.CultureInfo.CurrentUICulture),
                RecordingList.Clock(TimeSpan.FromSeconds(latest.DurationSeconds)))
            : Loc.T("{0} dictations did not finish. Their sound is still here.", kept.Count);
    }
}

/// <summary>One source of a recording: what it is, the device behind it, how loud it is, and its switch.</summary>
internal sealed partial class RecorderSourcePart : UserControl
{
    private const int Bars = 10;
    // The name of the device opens the list to choose another one. A source that is off explains itself in its place.
    private readonly TextBlock _device = Look.Caption(""), _about = Look.Caption("");
    private readonly HandCursorButton _choose = Look.Button("", "QuietButtonStyle");
    private readonly TypeWhisperGlyph _chevron = new() { Kind = "chevron-down", Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly string _name;
    private const double Wide = Bars * 3 + (Bars - 1) * 3;
    // The lit bars lie on top of the others, and how far they are uncovered is how loud it is.
    private readonly StackPanel _lit = Row("AccentBrush");
    private readonly Grid _level = new() { Width = Wide, VerticalAlignment = VerticalAlignment.Center };
    private Microsoft.UI.Composition.InsetClip? _cover;
    private readonly ToggleSwitch _switch = AppToggleSwitch.Create(false);
    private double _loudness;

    /// <summary>The user switched the source on or off.</summary>
    internal event Action<bool>? Switched;
    /// <summary>What the meter said when the device was last shown.</summary>
    internal (string? Device, bool Missing, bool Instead) Shown { get; set; }
    /// <summary>The user wants to choose the device: where the list belongs, and whether the keyboard asked for it.</summary>
    internal event Action<FrameworkElement, bool>? DeviceRequested;

    internal RecorderSourcePart(string icon, string name)
    {
        _name = name;
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = Look.Text(name); title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.TextWrapping = _device.TextWrapping = _about.TextWrapping = TextWrapping.NoWrap;
        title.TextTrimming = _device.TextTrimming = _about.TextTrimming = TextTrimming.CharacterEllipsis;
        // The name takes the room it needs and gives way to the arrow when there is not enough.
        var line = new Grid { ColumnSpacing = 5 };
        line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(_chevron, 1); line.Children.Add(_device); line.Children.Add(_chevron);
        _choose.Content = line; _choose.MinHeight = 24; _choose.MinWidth = 0;
        // The name begins where the title begins; only its ground reaches further.
        _choose.Padding = new Thickness(6, 2, 6, 3); _choose.Margin = new Thickness(-6, -2, 0, -4); _choose.CornerRadius = new CornerRadius(6);
        _choose.HorizontalAlignment = HorizontalAlignment.Left; _choose.Visibility = Visibility.Collapsed;
        _choose.Click += (_, _) => DeviceRequested?.Invoke(_choose, _choose.FocusState == FocusState.Keyboard);
        AutomationProperties.SetAutomationId(_choose, icon == "microphone" ? "RecorderMicrophoneDevice" : "RecorderOutputDevice");
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { title, _about, _choose } };
        _level.Children.Add(Row("ControlBorderBrush")); _level.Children.Add(_lit);
        AutomationProperties.SetAccessibilityView(_level, AccessibilityView.Raw);
        AutomationProperties.SetName(_switch, name);
        AutomationProperties.SetAutomationId(_switch, icon == "microphone" ? "RecorderMicEnabled" : "RecorderSystemAudioEnabled");
        _switch.Toggled += (_, _) => Switched?.Invoke(_switch.IsOn);
        Grid.SetColumn(words, 1); Grid.SetColumn(_level, 2); Grid.SetColumn(_switch, 3);
        row.Children.Add(IconTile.Quiet(icon, 36)); row.Children.Add(words); row.Children.Add(_level); row.Children.Add(_switch);
        Content = row;
    }

    internal void Show(bool on, bool switchable, bool enabled, bool listens = true)
    {
        _switch.IsOn = on; _switch.IsEnabled = enabled;
        _switch.Visibility = switchable ? Visibility.Visible : Visibility.Collapsed;
        _level.Visibility = on && listens ? Visibility.Visible : Visibility.Collapsed;
        if (!on) Level(0);
    }

    /// <summary>Says what a source that is off would add.</summary>
    internal void Explain(string about)
    {
        _about.Visibility = Visibility.Visible; _choose.Visibility = Visibility.Collapsed;
        if (_about.Text == about) return;
        _about.Text = about;
        ToolTipService.SetToolTip(_about, about);
        AutomationProperties.SetHelpText(_switch, about);
    }

    /// <summary>Names the device, which can be changed here.</summary>
    internal void Say(string device, bool problem = false, bool news = false)
    {
        _about.Visibility = Visibility.Collapsed; _choose.Visibility = Visibility.Visible;
        if (_device.Text == device && _device.Tag is ValueTuple<bool, bool> shown && shown == (problem, news)) return;
        _device.Text = device; _device.Tag = (problem, news);
        _device.Foreground = Look.Brush(problem ? "DangerBrush" : news ? "AccentBrush" : "MutedBrush");
        _chevron.Foreground = _device.Foreground;
        ToolTipService.SetToolTip(_choose, device);
        AutomationProperties.SetName(_choose, Loc.T("Device for {0}: {1}", _name, device));
        AutomationProperties.SetHelpText(_switch, device);
    }

    /// <summary>Shows the loudest sample of the last moment, from 0 to 1.</summary>
    internal void Level(float peak)
    {
        var loudness = LogoBars.PeakLoudness(peak);
        if (_cover is not null && Math.Abs(loudness - _loudness) < 0.005) return;
        _loudness = loudness;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(_lit);
        if (_cover is null) visual.Clip = _cover = visual.Compositor.CreateInsetClip(0, 0, (float)Wide, 0);
        var covered = (float)(Wide * (1 - loudness));
        if (!Look.Motion) { _cover.RightInset = covered; return; }
        // Straight and longer than the time between two values, as in LogoBars.
        var move = visual.Compositor.CreateScalarKeyFrameAnimation();
        move.Duration = TimeSpan.FromMilliseconds(70);
        move.InsertKeyFrame(1, covered, visual.Compositor.CreateLinearEasingFunction());
        _cover.StartAnimation("RightInset", move);
    }

    private static StackPanel Row(string brush)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        for (var index = 0; index < Bars; index++)
            row.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 3, Height = 10, RadiusX = 1.5, RadiusY = 1.5, Fill = Look.Brush(brush) });
        return row;
    }
}
