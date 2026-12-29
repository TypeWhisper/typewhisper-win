using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What the start page needs from the app.</summary>
/// <param name="Values">The shortcuts as the pages with settings know them.</param>
/// <param name="CommitShortcut">Saves the main shortcut and returns why that did not work, or null.</param>
/// <param name="TakeStep">Does what is missing for a dictation, such as opening the microphone settings of Windows.</param>
/// <param name="ChooseDisplay">Shows dictations in another way from now on.</param>
/// <param name="Shown">Called whenever the page appears, so that its counts are read again.</param>
/// <param name="Problem">Why the saved shortcut of a setting does not work, or null.</param>
internal sealed record StartServices(LocalDictationSession Session, Dictionary<string, string> Values, Func<string, string?> CommitShortcut, Action<DictationReadiness> TakeStep,
    Action<OverlayMode> ChooseDisplay, Func<bool, Task<StartupPolicyOutcome?>> ChangeStartup, Func<Task<StartupPolicyOutcome?>> ApplyStartupPolicy, Action Shown, Func<string, ShortcutProblem?> Problem);

/// <summary>
/// The first page of the large window: four tiles with the content, and the few settings that most people change.
/// Everything else is one step further. The window places the tiles above its title and the rows below it.
/// </summary>
internal sealed class StartPage : UserControl
{
    private const string AllModels = "all";

    private sealed record Tile(string Page, HandCursorButton Button, TextBlock State);

    private readonly StartServices _services;
    private readonly List<Tile> _tiles = [];
    private readonly SettingsRow _shortcut = new("MainDictationHotkeys"), _microphone = new("SelectedMicrophoneDevice"), _language = new("Language"),
        _model = new("DictationModel"), _display = new("OverlayMode"), _startup = new("AutostartEnabled");
    private readonly ChoicePicker _microphones = new(), _models = new(), _displays = new();
    private readonly SpokenLanguageEditor _languages;
    private readonly TextBlock _languageHint = Look.Caption("");
    private readonly StageKeys _keys = new(13) { VerticalAlignment = VerticalAlignment.Center };
    private readonly Action _readStartup;
    private readonly HandCursorButton _change;
    private readonly Border _recorderPlace = new() { Visibility = Visibility.Collapsed, Background = Look.Brush("InkBrush"), CornerRadius = new CornerRadius(10), Padding = new Thickness(12) };
    private readonly HandCursorButton _allowMicrophone, _fixModel;
    private readonly LinkRow _more = new(new IconTile("sliders"), Loc.T("Advanced"));
    private ShortcutRecorder? _recorder;
    private bool _recording;
    private IReadOnlyList<Choice> _devices = [];
    private NavigationStatus? _status;
    private string? _microphoneError, _modelError;
    private bool _choosingModel, _modelErrorUnseen;

    private LocalDictationSession Session => _services.Session;

    /// <summary>Raised with the page to show.</summary>
    internal event Action<string>? Requested;
    /// <summary>The tiles that lead to the content.</summary>
    internal Grid Tiles { get; } = new() { ColumnSpacing = 10, RowSpacing = 10 };
    /// <summary>The choices of the rows, so that Esc closes an open one first.</summary>
    internal IReadOnlyList<ChoicePicker> Pickers { get; }

    internal StartPage(StartServices services)
    {
        _services = services;
        IsTabStop = false; HorizontalContentAlignment = HorizontalAlignment.Stretch;
        foreach (var place in SettingsPlaces.Tiles) AddTile(place);
        Tiles.SizeChanged += (_, e) => ArrangeTiles(e.NewSize.Width);
        ArrangeTiles(double.MaxValue);

        _change = Look.Button(Loc.T("Change"), "SecondaryButtonStyle", ChangeShortcut);
        _change.VerticalAlignment = VerticalAlignment.Center; _change.MinHeight = 32; _change.Padding = new Thickness(12, 4, 12, 5);
        AutomationProperties.SetAutomationId(_change, "ChangeShortcut");
        var keys = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        keys.Children.Add(_keys); keys.Children.Add(_change);
        _shortcut.Set(Loc.T("Shortcut"), control: keys).Icon("keyboard").Below(_recorderPlace);

        _microphones.Configure(Loc.T("Microphone"), "microphone", Loc.T("Microphone"));
        _microphones.SelectionChanged += id => { _microphoneError = Session.SelectMicrophone(id); ShowMicrophone(); ListMicrophones(); };
        _allowMicrophone = Look.Button(Loc.T("Allow microphone"), "SecondaryButtonStyle", () => _services.TakeStep(DictationReadiness.MicrophoneBlocked));
        _microphone.Set(Loc.T("Microphone"), control: _microphones).Icon("microphone").Below(Step(_allowMicrophone));

        _languages = new SpokenLanguageEditor(Session, "language", Loc.T("Spoken language"), () => true, error => ShowLanguage(error));
        _languageHint.Margin = new Thickness(12, 6, 12, 6);
        _languages.Picker.Footer(new StackPanel { Children = { _languageHint, _languages.Order } });
        _language.Set(Loc.T("Language"), control: _languages.Picker).Icon("language");

        _models.Configure(Loc.T("Model"), "packs", Loc.T("Dictation model"));
        _models.SelectionChanged += ChooseModel;
        _fixModel = Look.Button("", "SecondaryButtonStyle", () => _services.TakeStep(DictationReadiness.NoSpeechRecognition));
        _model.Set(Loc.T("Model"), control: _models).Icon("packs").Below(Step(_fixModel));

        _displays.Configure(Loc.T("Display while dictating"), "desktop", Loc.T("Display while dictating"));
        _displays.SelectionChanged += id => { if (Enum.TryParse<OverlayMode>(id, out var mode)) _services.ChooseDisplay(mode); };
        _display.Set(Loc.T("Display while dictating"), control: _displays).Icon("desktop");

        _startup.Icon("power");
        _readStartup = LiveStartupSettings.Configure(_startup, _services.ChangeStartup, _services.ApplyStartupPolicy);
        Pickers = [_microphones, _languages.Picker, _models, _displays];

        var settings = new SettingsCard();
        foreach (var row in new[] { _shortcut, _microphone, _language, _model, _display, _startup }) settings.Add(row);
        AutomationProperties.SetAutomationId(_more, "Start." + SettingsPlaces.More);
        _more.Click += (_, _) => Requested?.Invoke(SettingsPlaces.More);
        var more = new SettingsCard();
        more.Add(_more);
        var page = new StackPanel { MaxWidth = 768, Spacing = 12, Margin = new Thickness(32, 0, 32, 28), Children = { settings, more } };
        // A scroll viewer places content with a maximum width beside the middle after a resize, a grid does not.
        Content = new Grid { Children = { page } };
        ViewSubscriptions.Attach(this, Subscribe, Unsubscribe);
    }

    // A button under the text of a row, for what is missing there. The icon stands before the text.
    private static HandCursorButton Step(HandCursorButton button)
    {
        button.Margin = new Thickness(46, 0, 0, 0); button.HorizontalAlignment = HorizontalAlignment.Left; button.Visibility = Visibility.Collapsed;
        return button;
    }

    private void Subscribe()
    {
        // Everything else that changes comes with the status.
        Session.MicrophonesChanged += MicrophonesChanged; Session.ActionsAvailable += ModelsFree; WinUIManagedPolicy.Changed += PolicyChanged;
    }

    private void Unsubscribe()
    {
        Session.MicrophonesChanged -= MicrophonesChanged; Session.ActionsAvailable -= ModelsFree; WinUIManagedPolicy.Changed -= PolicyChanged;
    }

    private void PolicyChanged(TypeWhisper.Core.Models.ManagedPolicySnapshot _) => DispatcherQueue.Enqueue(() => { if (ViewSubscriptions.IsShown(this)) Refresh(); });
    // The list of models was off while something held them.
    private void ModelsFree() { if (!_models.IsEnabled && ViewSubscriptions.IsShown(this)) ShowModel(); }
    private void MicrophonesChanged() => DispatcherQueue.Enqueue(() => { if (ViewSubscriptions.IsShown(this)) { ShowMicrophone(); ListMicrophones(); } });

    /// <summary>Shows what is known now. What Windows and the files have to be asked for follows.</summary>
    internal void Present(NavigationStatus? status)
    {
        _status = status ?? _status;
        _microphoneError = null;
        // A model can take longer to fail than the user stays here.
        if (!_modelErrorUnseen) _modelError = null;
        _modelErrorUnseen = false;
        Refresh();
        ReadStartup();
        ListMicrophones();
        _services.Shown();
    }

    /// <summary>Asks again whether TypeWhisper starts with Windows. The small window and Windows can change it, too.</summary>
    internal void ReadStartup() => _readStartup();

    internal void Show(NavigationStatus status) { _status = status; Refresh(); }

    private void Refresh()
    {
        ShowShortcut(); ShowMicrophone(); ShowModel();
        _languages.Refresh(); ShowLanguage(null);
        var (text, mood) = PlaceNotices.Summary(_status?.Notices ?? []);
        _more.State(text, mood == NoticeMood.Problem, mood == NoticeMood.News);
    }

    internal void FocusFirst(FocusState state) => _tiles[0].Button.Focus(state);

    // Tiles ------------------------------------------------------------------------------------

    private void AddTile(SettingsPlace place)
    {
        var name = Look.Text(Loc.T(place.Name)); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        // An empty line keeps the place of a count that is still being read.
        var state = Look.Caption(place.Detail.Length == 0 ? "\u00A0" : Loc.T(place.Detail)); state.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { name, state } };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new());
        row.Children.Add(new TypeWhisperGlyph { Kind = place.Icon, Width = 20, Height = 20, Foreground = Look.Brush("AccentBrush"), VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(words, 1); row.Children.Add(words);
        var button = new HandCursorButton { Content = row, Style = Look.Style("SecondaryButtonStyle"), MinHeight = 60, Padding = new Thickness(14, 9, 12, 10), CornerRadius = Look.CardRadius,
            Background = Look.Brush("SurfaceBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(button, name.Text);
        Look.SetStatus(button, place.Detail.Length == 0 ? "" : state.Text);
        AutomationProperties.SetAutomationId(button, "Start." + place.Pages[0]);
        button.Click += (_, _) => Requested?.Invoke(place.Pages[0]);
        _tiles.Add(new(place.Pages[0], button, state)); Tiles.Children.Add(button);
    }

    // Four side by side, or two and two when the words need the room.
    private void ArrangeTiles(double width)
    {
        var columns = SettingsWindow.TextRoom(width) < 640 ? 2 : 4;
        if (Tiles.ColumnDefinitions.Count == columns) return;
        Tiles.ColumnDefinitions.Clear(); Tiles.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) Tiles.ColumnDefinitions.Add(new());
        for (var i = 0; i < _tiles.Count / columns; i++) Tiles.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var i = 0; i < _tiles.Count; i++) { Grid.SetColumn(_tiles[i].Button, i % columns); Grid.SetRow(_tiles[i].Button, i / columns); }
    }

    /// <summary>Shows how much there is behind the tiles.</summary>
    internal void ShowCounts(IReadOnlyDictionary<string, string> counts)
    {
        foreach (var tile in _tiles)
        {
            if (!counts.TryGetValue(tile.Page, out var text) || tile.State.Text == text) continue;
            tile.State.Text = text;
            Look.SetStatus(tile.Button, text);
        }
    }

    // Shortcut ---------------------------------------------------------------------------------

    private DictationFacts Facts => _status?.Facts ?? new() { Busy = true, HasMicrophone = true, HasShortcut = true };

    // Only a shortcut for one way of recording starts a dictation; that one is changed with the others.
    private bool OnlyOther => _status is { MainShortcut.Length: 0, Facts.HasShortcut: true, Problem: null };

    // While all shortcuts are paused, one of several that does not work is not what matters.
    private ShortcutProblem? Problem => _status is { Facts.Paused: true, Problem.Working.Length: > 0 } ? null : _status?.Problem;

    private void ShowShortcut()
    {
        var facts = Facts;
        // A saved shortcut that does not work stays visible, with the reason below it. Of several, one that works is shown.
        var problem = Problem;
        _keys.Show(problem is { Working.Length: 0 } ? problem.Chord : _status?.Readiness.Shortcut ?? "", "TextBrush");
        // Opened, the row shows the shortcuts themselves.
        _keys.Visibility = _recording ? Visibility.Collapsed : Visibility.Visible;
        // Startup reads the shortcut; until then nothing is known to be missing.
        var missing = _status is not null && !facts.HasShortcut && !facts.Busy;
        if (problem is not null) _shortcut.State(problem.Reason, problem: true);
        else if (missing) _shortcut.State(Loc.T("No shortcut yet"), problem: true);
        else if (facts.Paused) _shortcut.State(Loc.T("Shortcut paused"));
        else _shortcut.State(OnlyOther ? "" : Session.RecordingModePreferences.Current switch
        {
            RecordingMode.Hold => Loc.T("Hold it while you speak"),
            RecordingMode.Hybrid => Loc.T("Press it, or hold it while you speak"),
            _ => Loc.T("Press once to start, once more to stop")
        });
        _change.Content = _recording ? Loc.T("Done") : problem is not null ? Loc.T("Choose another") : facts.Paused ? Loc.T("Turn on again") : missing ? Loc.T("Choose") : Loc.T("Change");
        AutomationProperties.SetName(_change, _recording || facts.Paused && problem is null ? (string)_change.Content : Loc.T("Change the shortcut"));
    }

    private void ChangeShortcut()
    {
        if (_recording) { ShowRecorder(false); return; }
        if (Problem is { } problem)
        {
            if (problem.Key == "MainDictationHotkeys") ShowRecorder(true); else Requested?.Invoke("Shortcuts");
            return;
        }
        if (Facts.Paused) { _services.TakeStep(DictationReadiness.Paused); return; }
        if (OnlyOther) { Requested?.Invoke("Shortcuts"); return; }
        ShowRecorder(true);
    }

    /// <summary>Folds the field for the shortcut away. Returns false when it is not open.</summary>
    internal bool CloseShortcut()
    {
        if (!_recording) return false;
        ShowRecorder(false);
        _change.Focus(FocusState.Keyboard);
        return true;
    }

    private void ShowRecorder(bool open)
    {
        _recorder?.Cancel(false);
        // Made anew, because the shortcuts can also be changed elsewhere.
        if (open) _recorderPlace.Child = _recorder = SettingsCatalog.MainShortcut(_services.Values, _services.CommitShortcut, _services.Problem);
        _recording = open;
        // Without a shortcut that works, the keys can be pressed right away. Otherwise the shortcuts are shown first, so that
        // no key is taken for a new one by accident.
        var record = open && (Problem is not null || !Facts.HasShortcut);
        Unfold.Run(open ? _recorderPlace : null, open ? null : _recorderPlace, () => { if (record && _recording && _recorder is { IsLoaded: true }) _recorder.StartEditing(); });
        ShowShortcut();
    }

    // Microphone -------------------------------------------------------------------------------

    private void ShowMicrophone()
    {
        var facts = Facts;
        var name = _status?.Microphone;
        var selected = Session.SelectedMicrophoneId;
        _microphones.SetOptions([new("default", Loc.T("System default"), name ?? ""), .. _devices], selected, Session.SelectedMicrophoneName);
        _microphones.IsEnabled = !Session.IsRecording;
        if (facts.MicrophoneBlocked) _microphone.State(Loc.T("Windows does not let TypeWhisper use the microphone."), problem: true);
        else if (!facts.HasMicrophone) _microphone.State(Loc.T("Not connected"), problem: true);
        // What is used, when the choice does not say it.
        else _microphone.State(name is { Length: > 0 } && name != Session.SelectedMicrophoneName ? name : "");
        _allowMicrophone.Visibility = facts.MicrophoneBlocked ? Visibility.Visible : Visibility.Collapsed;
        _microphone.Problem(_microphoneError ?? "");
    }

    // Asking Windows takes a moment, longer than the page takes to open.
    private void ListMicrophones() => _ = Task.Run(() =>
    {
        try
        {
            var found = Session.GetMicrophones().Select(device => new Choice(device.Id, device.Name, "")).ToArray();
            DispatcherQueue.Enqueue(() => { if (found.SequenceEqual(_devices)) return; _devices = found; ShowMicrophone(); });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("start.microphones.failed", ex); }
    });

    // Language ---------------------------------------------------------------------------------

    private void ShowLanguage(string? error)
    {
        _languageHint.Text = _languages.Description;
        _languageHint.Visibility = _languages.Description.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Session.AcceptsLanguageHints && Session.SpokenLanguages is [var first, var second])
            _languages.Picker.ShowValue(Loc.T("{0} and {1}", SpokenLanguageEditor.LanguageName(first), SpokenLanguageEditor.LanguageName(second)));
        _language.Status = error ?? _languages.Notice;
    }

    // Model ------------------------------------------------------------------------------------

    private void ShowModel()
    {
        var facts = Facts;
        var locked = LocalDictationSession.TranscriptionSelectionLocked;
        var used = SpeechModels.Used(Session);
        var choices = SpeechModels.Choices(Session);
        var working = facts.Installing || _choosingModel || used is null && facts.Busy;
        // Without a model the button leads on, and the list still leads to those that can be downloaded.
        var missing = _status is not null && used is null && !facts.ModelReady && !working;
        _models.SetOptions([.. choices, new Choice(AllModels, Loc.T("All models…"), Loc.T("Download, cloud keys, rewriting")) { Icon = "packs" }], used ?? "",
            working ? Loc.T("Getting ready…") : used is null ? Loc.T("None") : Session.ActiveModelName);
        _models.IsEnabled = !locked && !working && Session.CanChangeProvider;
        var provider = Session.DictationProviders.FirstOrDefault(item => item.Id == Session.ActiveProviderId);
        var key = missing && provider is { Cloud: true, Enabled: true, Configured: false };
        if (locked) _model.State(Session.SelectionLockReason() ?? Loc.T("Managed by your organization"));
        else if (facts.Installing && _status!.Readiness.Detail.Length > 0) _model.State(_status.Readiness.Detail);
        else if (key) _model.State(Loc.T("The key for {0} is missing.", PluginTexts.Name(provider!.PluginId, provider.Name)), problem: true);
        else if (missing) _model.State(Loc.T("No model is ready."), problem: true);
        else if (used is null || provider is null) _model.State("");
        else _model.State(SpeechModels.LocalityOf(provider, SpeechModels.Registered(Session, provider)) switch
        {
            TypeWhisper.Core.Models.ContentLocality.Local => Session.DeviceInsteadOfChosen ?? Loc.T("On this PC. Cloud services are in the same list."),
            TypeWhisper.Core.Models.ContentLocality.Cloud => Loc.T("In the cloud, from {0}", PluginTexts.Name(provider.PluginId, provider.Name)),
            _ => PluginTexts.Name(provider.PluginId, provider.Name)
        });
        _fixModel.Content = key ? Loc.T("Enter the key") : Loc.T("Set up now");
        _fixModel.Visibility = missing && !locked ? Visibility.Visible : Visibility.Collapsed;
        _model.Problem(_modelError ?? "");
    }

    private async void ChooseModel(string id)
    {
        if (id == AllModels) { ShowModel(); Requested?.Invoke("Models"); return; }
        if (_choosingModel || id.Split('\n', 3) is not [_, var provider, var model]) return;
        _modelError = null; _choosingModel = true;
        ShowModel();
        try { _modelError = ModelTexts.Note(await SpeechModels.UseAsync(Session, provider, model), false, ModelState.Loading); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("start.model.failed", ex); _modelError = ModelTexts.Failure(ModelTexts.Reason(ex)); }
        finally { _choosingModel = false; }
        _modelErrorUnseen = _modelError is not null && !ViewSubscriptions.IsShown(this);
        ShowModel();
    }

    // Display ----------------------------------------------------------------------------------

    internal void ShowDisplay(OverlayMode mode) =>
        _displays.SetOptions([.. DictationDisplays.All.Select(display => new Choice(display.Mode.ToString(), display.Name, display.Detail))], mode.ToString());
}
