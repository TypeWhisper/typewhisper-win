using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class SetupWizard
{
    private ShortcutRecorder? _shortcutRecorder;
    private KeyCaps? _keys;
    private TextBlock? _keysHint;
    private ChoicePicker? _modePicker, _microphonePicker;
    private bool _shortcutWorked;
    private static WeakReference<SetupWizard>? _practicing;
    private string? _shownShortcut;
    private TextBox? _testBox;
    private string _testText = "";
    private bool _testSucceeded;
    private DispatcherQueueTimer? _levelTimer;

    /// <summary>Whether the shortcut only lights up its keys on the page: while the user tries it out, and on the last
    /// step as long as the model still loads.</summary>
    internal static bool PracticingShortcut => _practicing?.TryGetTarget(out var setup) == true && !setup._closing && setup._keys is { InFront: true }
        && (setup._state.Step == SetupState.Shortcut || setup._state.Step == SetupState.Dictation && setup.StillLoading);

    private bool StillLoading => !Ready && SetupInstallation.Latest is { Running: true };

    private void RenderShortcut()
    {
        _practicing = new(this);
        var practice = new StackPanel { Spacing = 18, Margin = new Thickness(0, 30, 0, 26) };
        _keys = new KeyCaps { HorizontalAlignment = HorizontalAlignment.Center, Listening = true };
        _keys.Pressed += () => { _shortcutWorked = true; RefreshShortcut(); if (_keysHint is not null) Look.Announce(_keysHint); };
        _keysHint = Look.Text("", 15, "MutedBrush"); _keysHint.TextAlignment = TextAlignment.Center;
        AutomationProperties.SetLiveSetting(_keysHint, AutomationLiveSetting.Polite);
        practice.Children.Add(_keys); practice.Children.Add(_keysHint);
        _body.Children.Add(practice);
        _shownShortcut = null;

        var card = new SettingsCard();
        _modePicker = new ChoicePicker();
        _modePicker.Configure(Loc.T("How do you want to record?"), "microphone", Loc.T("How do you want to record?"));
        _modePicker.SelectionChanged += id => { _error = _session.SelectRecordingMode(Enum.Parse<RecordingMode>(id)); Refresh(); };
        _pickers.Add(_modePicker);
        card.Add(new SettingsRow().Set(Loc.T("How do you want to record?"), "", _modePicker).Icon("microphone"));
        _shortcutRecorder = new ShortcutRecorder("MainDictationHotkeys", Loc.T("Dictation hotkey"), LocalDictationSession.DefaultShortcut, _values,
            () => SettingsCatalog.ShortcutBindings(_values), value =>
            {
                if (_closing) return Loc.T("Setup is closed.");
                var error = _commitHotkeys(value);
                Changed();
                return error;
            }, compact: true);
        card.Add(new SettingsRow().Fold(Loc.T("Change the shortcut"), "", _shortcutRecorder, open => { if (_keys is not null) _keys.Listening = !open; }).Icon("keyboard"));
        _body.Children.Add(card);
    }

    private void RefreshShortcut()
    {
        if (_keys is null || _keysHint is null || _modePicker is null) return;
        var mode = _session.RecordingModePreferences.Current;
        Stage(Loc.T("Dictate in any app"), mode switch
        {
            RecordingMode.Hold => Loc.T("Click into a text field, hold the shortcut and speak."),
            RecordingMode.Toggle => Loc.T("Click into a text field, press the shortcut and speak. Press it again to stop."),
            _ => Loc.T("Click into a text field, hold the shortcut and speak. Or press it briefly to start and stop.")
        });
        _modePicker.SetOptions([
            new(nameof(RecordingMode.Hybrid), Loc.T("Hold or press"), Loc.T("Hold while you speak, or press briefly to start and stop.")),
            new(nameof(RecordingMode.Hold), Loc.T("Hold"), Loc.T("Records as long as you hold the shortcut.")),
            new(nameof(RecordingMode.Toggle), Loc.T("Press"), Loc.T("Press once to start and again to stop."))], mode.ToString());
        if (_shownShortcut != _session.Shortcut)
        {
            if (_shownShortcut is not null) _shortcutWorked = false;
            _shownShortcut = _session.Shortcut;
            _keys.Show(HasShortcut ? _shownShortcut : "");
        }
        // The keys of a saved shortcut another app has would not do anything here, so the hint names them.
        var problem = HasShortcut ? null : _shortcutProblem()?.Reason;
        _keysHint.Text = problem ?? (!HasShortcut ? Loc.T("Choose a shortcut to dictate with.") : _shortcutWorked ? Loc.T("That works.") : Loc.T("Press it once to try it."));
        _keysHint.Foreground = Look.Brush(problem is not null ? "DangerBrush" : _shortcutWorked ? "SuccessBrush" : "MutedBrush");
        Main(Loc.T("Continue"), HasShortcut ? () => Move(SetupState.Dictation) : null, HasShortcut ? null : _keysHint.Text);
    }

    private void RenderDictation()
    {
        var sample = Look.Text(Loc.T("“I speak, and the text appears all by itself.”"), 20);
        sample.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        _practicing = new(this);
        var keys = _keys = new KeyCaps(38) { HorizontalAlignment = HorizontalAlignment.Left, Listening = true };
        keys.Pressed += () => { if (StillLoading) Look.Announce(_progress); };
        keys.Show(_session.Shortcut);
        var say = new StackPanel { Spacing = 14 };
        say.Children.Add(keys); say.Children.Add(sample);
        _body.Children.Add(say);
        _testBox = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 150, FontSize = 17, Padding = new Thickness(18, 14, 18, 14),
            CornerRadius = Look.CardRadius, BorderThickness = new Thickness(1), Background = Look.Brush("SurfaceBrush"), Text = _testText, PlaceholderText = Loc.T("Your dictation appears here…")
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_testBox, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_testBox, Loc.T("Try dictation"));
        _testBox.TextChanged += (_, _) => { if (_testBox is not null) _testText = _testBox.Text; };
        _body.Children.Add(_testBox);
        var card = new SettingsCard();
        _microphonePicker = new ChoicePicker();
        _microphonePicker.Configure(Loc.T("Microphone"), "microphone", Loc.T("Microphone"));
        _microphonePicker.SelectionChanged += id => { _error = _session.SelectMicrophone(id); Refresh(); _testBox?.Focus(FocusState.Programmatic); };
        _pickers.Add(_microphonePicker);
        card.Add(new SettingsRow().Set(Loc.T("Microphone"), "", _microphonePicker).Icon("microphone"));
        _body.Children.Add(card);
    }

    private void RefreshDictation()
    {
        if (_testBox is null || _microphonePicker is null) return;
        var phase = _session.OverlayState.Phase;
        var recording = _session.IsRecording;
        var installation = SetupInstallation.Latest;
        Stage(_testSucceeded && !recording ? Loc.T("It works") : Loc.T("Your first dictation"),
            _testSucceeded && !recording ? Loc.T("Use the shortcut in any app. Click the icon in the taskbar corner to see your last dictations.")
            : recording ? Loc.T("Speak now.") : phase == DictationPhase.Processing ? Loc.T("Writing…")
            : StillLoading ? Loc.T("The speech model is still loading. You can start as soon as it is ready.") : Loc.T("Use your shortcut and read the sentence aloud."));
        var devices = _session.GetMicrophones();
        _microphonePicker.SetOptions(devices.Select(device => new Choice(device.Id, device.Name, "")).Prepend(new("default", Loc.T("System default"), "")).ToArray(),
            _session.SelectedMicrophoneId, _session.SelectedMicrophoneName);
        _microphonePicker.IsEnabled = !recording;
        Listen(recording);

        if (!Ready)
        {
            if (phase is DictationPhase.LoadingModel or DictationPhase.Configuring && installation is not { Running: true }) { Main(Loc.T("Getting ready…"), null); return; }
            var failed = installation?.State is SetupInstallation.Stage.Failed or SetupInstallation.Stage.Canceled;
            _failure = failed ? installation!.Error : null;
            if (failed || installation is null) Main(Loc.T("Back to speech recognition"), () => Move(SetupState.Engine));
            // The stage says how far it is. The button keeps its words, so it does not change its width with every megabyte.
            else Main(Loc.T("Start speaking"), null, InstallationText(installation));
            return;
        }
        if (recording) Main(Loc.T("Stop"), ToggleTest);
        else if (phase == DictationPhase.Processing) Main(Loc.T("Writing…"), null);
        else if (_testSucceeded)
        {
            Main(Loc.T("Finish"), Finish);
            _later.Visibility = Visibility.Collapsed;
        }
        else
        {
            Main(Loc.T("Start speaking"), ToggleTest);
            Quiet(Loc.T("Skip"), Finish);
        }
    }

    // For someone whose shortcut does not work yet. The text field has to have focus to receive the text.
    private void ToggleTest()
    {
        _error = null;
        _testBox?.Focus(FocusState.Programmatic);
        _toggleDictation();
    }

    private void Listen(bool recording)
    {
        _bars.Listening = recording;
        if (!recording) { _levelTimer?.Stop(); return; }
        if (_levelTimer is null)
        {
            _levelTimer = DispatcherQueue.CreateTimer();
            _levelTimer.Interval = TimeSpan.FromMilliseconds(30);
            _levelTimer.Tick += (_, _) => { if (_session.IsRecording) _bars.Level(LogoBars.Loudness(_session.CurrentLevel)); else Listen(false); };
        }
        _levelTimer.Start();
    }

    private void StopListening() => Listen(false);

    private Action<string>? CaptureTestTarget(IntPtr window)
    {
        if (_closing || _state.Step != SetupState.Dictation || _testBox is null || !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), _testBox)) return null;
        if (Microsoft.UI.Win32Interop.GetWindowIdFromWindow(window).Value != XamlRoot.ContentIslandEnvironment.AppWindowId.Value) return null;
        var target = _testBox;
        return text => DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing || _testBox != target || !target.IsLoaded) return;
            var at = target.SelectionStart;
            target.SelectedText = at > 0 && !char.IsWhiteSpace(target.Text[at - 1]) ? " " + text : text; _testText = target.Text;
            // The next dictation adds to this one instead of replacing it.
            target.Select(target.SelectionStart + target.SelectionLength, 0);
            _testSucceeded |= !string.IsNullOrWhiteSpace(text);
            Refresh();
            if (_testSucceeded) Look.Announce(_title);
        });
    }
}
