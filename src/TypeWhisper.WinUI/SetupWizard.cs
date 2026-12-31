using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>
/// Setup in four steps on the blue stage: welcome, speech recognition, shortcut and a first dictation. Each step has
/// one main button that does what is missing. Everything it changes are the settings that dictation uses anyway.
/// </summary>
public sealed partial class SetupWizard : UserControl
{
    // Below this width the stage goes above the sheet instead of beside it.
    private const double NarrowBelowWidth = 860;
    private readonly LocalDictationSession _session;
    private readonly Dictionary<string, string> _values;
    private readonly Action<string> _exit;
    private readonly Func<string, string?> _commitHotkeys;
    private readonly Func<ShortcutProblem?> _shortcutProblem;
    private readonly Action _toggleDictation;
    private readonly SetupState _state;
    private readonly List<ChoicePicker> _pickers = [];
    private readonly Grid _shell = new();
    private readonly Grid _stage = new();
    private readonly StackPanel _stageCopy = new() { Spacing = 10 };
    private LogoBars _bars = Bars(false);
    private readonly ContentControl _barsPlace = new() { IsTabStop = false };
    private readonly TextBlock _title = Look.Title("", 28, "OnStageBrush");
    private readonly TextBlock _subtitle = Look.Text("", 15, "OnStageBrush");
    private readonly TextBlock _progress = Look.Text("", 13, "OnStageBrush");
    private readonly StackPanel _segments = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Border _sheet = new();
    private readonly StackPanel _body = new() { Spacing = 18, MaxWidth = 620 };
    private readonly ScrollViewer _scroll;
    private readonly TextBlock _message = Look.Text("", 13, "DangerBrush");
    private readonly HandCursorButton _next, _back, _later;
    private string? _error;
    // Why the speech recognition on the page could not be set up. It is read anew each time, so it goes with the next try.
    private string? _failure;
    private string? _reported;
    private bool _closing;
    private bool _narrow;
    private volatile bool _refreshPending;
    private Action? _main, _quiet;

    /// <param name="exit">Closes setup and opens the named page.</param>
    /// <param name="shortcutProblem">Why the saved shortcut does not work, or null.</param>
    /// <param name="toggleDictation">Starts or stops a dictation like the shortcut.</param>
    /// <param name="step">The step to open, or null for the one the user got to.</param>
    internal SetupWizard(Dictionary<string, string> values, Action<string> exit, Func<string, string?> commitHotkeys, Func<ShortcutProblem?> shortcutProblem,
        LocalDictationSession session, Action toggleDictation, int? step = null)
    {
        _session = session; _values = values; _exit = exit; _commitHotkeys = commitHotkeys; _shortcutProblem = shortcutProblem; _toggleDictation = toggleDictation;
        var store = new SetupPreferencesStore(WinUIProfile.DataPath("setup.json"));
        _state = new(store, step);
        _error = store.Error;
        _language = StartLanguage();

        _shell.Background = Look.Brush("StageBrush");
        _shell.ColumnDefinitions.Add(new()); _shell.ColumnDefinitions.Add(new());
        _shell.RowDefinitions.Add(new()); _shell.RowDefinitions.Add(new());
        for (var i = 0; i < SetupState.Count; i++)
            _segments.Children.Add(new Border { Width = 28, Height = 4, CornerRadius = new CornerRadius(2), Background = Look.Brush("OnStageBrush") });

        _barsPlace.Content = _bars;
        _title.TextWrapping = TextWrapping.WrapWholeWords;
        _subtitle.Opacity = 0.92;
        AutomationProperties.SetLiveSetting(_progress, AutomationLiveSetting.Polite);
        _stageCopy.Children.Add(_title); _stageCopy.Children.Add(_subtitle); _stageCopy.Children.Add(_progress);
        _stage.Children.Add(_barsPlace); _stage.Children.Add(_stageCopy); _stage.Children.Add(_segments);
        _shell.Children.Add(_stage);

        _sheet.Background = Look.Brush("InkBrush");
        var sheet = new Grid();
        sheet.RowDefinitions.Add(new()); sheet.RowDefinitions.Add(new() { Height = GridLength.Auto });
        // A scroll viewer places content with a maximum width beside the middle after a resize, a grid does not.
        _scroll = new ScrollViewer { Content = new Grid { Children = { _body } }, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        sheet.Children.Add(_scroll);
        var footer = new Grid { ColumnSpacing = 8, RowSpacing = 12, Padding = new Thickness(28, 12, 28, 24) };
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); footer.ColumnDefinitions.Add(new());
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        footer.RowDefinitions.Add(new() { Height = GridLength.Auto }); footer.RowDefinitions.Add(new() { Height = GridLength.Auto });
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Polite);
        Grid.SetColumnSpan(_message, 4); footer.Children.Add(_message);
        _back = Look.Button(Loc.T("Back"), "QuietButtonStyle", () => Move(_state.Step - 1));
        _later = Look.Button(Loc.T("Later"), "QuietButtonStyle", () => { if (!_closing) _quiet?.Invoke(); });
        _next = Look.Button(Loc.T("Continue"), "MainButtonStyle", () => { if (!_closing) _main?.Invoke(); });
        foreach (var (button, column, id) in new[] { (_back, 0, "SetupBack"), (_later, 2, "SetupLater"), (_next, 3, "SetupNext") })
        {
            AutomationProperties.SetAutomationId(button, id);
            button.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(button, 1); Grid.SetColumn(button, column); footer.Children.Add(button);
        }
        Grid.SetRow(footer, 1); sheet.Children.Add(footer);
        _sheet.Child = sheet; _shell.Children.Add(_sheet);
        BuildWelcome();
        Content = _shell;

        PageKeyboardNavigation.Attach(_scroll);
        PreviewKeyDown += (_, e) =>
        {
            if (_shortcutRecorder is { IsEditing: true } recorder && (recorder.IsCapturing || e.Key == global::Windows.System.VirtualKey.Escape))
                recorder.CaptureKeyDown(e);
        };
        KeyUp += (_, e) => { if (_shortcutRecorder?.IsCapturing == true) _shortcutRecorder.CaptureKeyUp(e); };
        SizeChanged += (_, e) => Arrange(e.NewSize);
        Loaded += (_, _) =>
        {
            _closing = false;
            _session.Changed += Changed; _session.ActionsAvailable += Changed; _session.Models.Changed += Changed; _session.RegistryModelDownload.Changed += Changed;
            Watch(SetupInstallation.Latest);
            _session.SetupTestTarget = CaptureTestTarget;
            Refresh(); FocusMain();
        };
        Unloaded += (_, _) =>
        {
            _closing = true; _ = ShutdownImportAsync(); StopListening(); _microphoneCheck?.Stop();
            Watch(null);
            _session.Changed -= Changed; _session.ActionsAvailable -= Changed; _session.Models.Changed -= Changed; _session.RegistryModelDownload.Changed -= Changed;
            _session.SetupTestTarget = null;
        };
        Render();
    }

    private static LogoBars Bars(bool narrow) => new(narrow ? 64 : 132, Look.Color("OnStageBrush"));
    private bool Ready => _session.IsReady && _session.TranscriptionPolicyRefusal() is null;
    private bool HasShortcut => !string.IsNullOrWhiteSpace(_session.Shortcut) && _session.Shortcut != "No shortcut assigned";

    internal bool CloseOpenPicker()
    {
        if (_appImportTask is { IsCompleted: false }) { _appImportFlow?.Cancel(); return true; }
        var picker = _pickers.FirstOrDefault(item => item.IsPopupOpen);
        if (picker is null) return false;
        picker.ClosePopup(); return true;
    }

    // Leaves setup as it is. A download goes on, and setup returns with the next start until it is finished.
    private void Later() { if (!_closing) _exit("Home"); }

    private void Move(int step)
    {
        if (_closing) return;
        var forward = step > _state.Step;
        _error = _state.MoveTo(step);
        if (_error is not null) { Refresh(); return; }
        Render();
        Enter(forward);
        FocusMain();
    }

    // What is missing for a dictation, or null. The list of microphones stays filled after Windows took the access away.
    private string? Missing()
    {
        var blocked = MicrophoneAccessBlocked;
        return SetupReadiness.Validate(false, HasShortcut, Ready, blocked || MicrophoneConnected) ?? (blocked ? AccessBlockedText : null);
    }

    private void Finish()
    {
        _error = Missing() ?? _state.Complete();
        if (_error is not null) { Refresh(); return; }
        _exit("Home");
    }

    // Without a microphone the first dictation can wait: setup closes and returns with the next start.
    private void SkipDictation() { if (Missing() is null) Finish(); else Later(); }

    // The session and a download report often and from other threads; the page follows once per frame at most.
    private void Changed()
    {
        if (_refreshPending) return;
        _refreshPending = true;
        DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _refreshPending = false;
            if (!_closing && IsLoaded) Refresh();
        });
    }

    private void Render()
    {
        foreach (var picker in _pickers) if (picker.IsPopupOpen) picker.ClosePopup();
        StopListening();
        _body.Children.Clear(); _pickers.Clear();
        _shortcutRecorder = null; _testBox = null; _keys = null; _engineRow = null; _enginePicker = null; _languagePicker = null;
        _providerSettings = null; _renderedProvider = null;
        var welcome = _state.Step == SetupState.Welcome;
        _welcome.Visibility = welcome ? Visibility.Visible : Visibility.Collapsed;
        _sheet.Visibility = _stageCopy.Visibility = _barsPlace.Visibility = welcome ? Visibility.Collapsed : Visibility.Visible;
        for (var i = 0; i < _segments.Children.Count; i++) _segments.Children[i].Opacity = i <= _state.Step ? 1 : 0.35;
        AutomationProperties.SetName(_segments, Loc.T("Step {0} of {1}", _state.Step + 1, SetupState.Count));
        switch (_state.Step)
        {
            case SetupState.Engine: RenderEngine(); break;
            case SetupState.Shortcut: RenderShortcut(); break;
            case SetupState.Dictation: RenderDictation(); break;
        }
        _scroll.ChangeView(null, 0, null, true);
        Arrange(new(ActualWidth, ActualHeight));
        Refresh();
    }

    private void Refresh()
    {
        Quiet(Loc.T("Later"), Later);
        _failure = null;
        switch (_state.Step)
        {
            case SetupState.Welcome: RefreshWelcome(); break;
            case SetupState.Engine: RefreshEngine(); break;
            case SetupState.Shortcut: RefreshShortcut(); break;
            case SetupState.Dictation: RefreshDictation(); break;
        }
        RefreshBars();
        // The welcome page has no sheet, so it shows its own message.
        var error = _error ?? _failure;
        foreach (var message in new[] { _message, _welcomeMessage })
        {
            message.Text = error ?? "";
            message.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (error is not null && error != _reported) Look.Announce(_state.Step == SetupState.Welcome ? _welcomeMessage : _message);
        _reported = error;
    }

    // Says in the main button what is missing, and does it.
    private void Main(string text, Action? action, string? hint = null)
    {
        if (_next.Content as string != text) _next.Content = text;
        _main = action;
        _next.IsEnabled = action is not null;
        AutomationProperties.SetHelpText(_next, hint ?? "");
    }

    private void Quiet(string text, Action action)
    {
        if (_later.Content as string != text) _later.Content = text;
        _later.Visibility = Visibility.Visible;
        _quiet = action;
    }

    // While a model downloads, the bars fill on every step, so the wait stays visible without holding the user up.
    private void RefreshBars()
    {
        var installation = SetupInstallation.Latest is { Running: true } running ? running : null;
        if (_state.Step == SetupState.Engine && installation is not null && EnginePrefix + installation.Engine.PluginId != _shownOption) installation = null;
        var processing = _state.Step == SetupState.Dictation && _session.OverlayState.Phase == DictationPhase.Processing;
        _bars.Progress = installation?.Progress;
        _bars.Working = processing || installation is { Progress: null };
        _progress.Text = installation is null || _state.Step == SetupState.Engine ? "" : InstallationText(installation);
        _progress.Visibility = _progress.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FocusMain() => DispatcherQueue.Enqueue(() =>
    {
        if (_closing || !IsLoaded) return;
        if (_state.Step == SetupState.Welcome) _start.Focus(FocusState.Programmatic);
        else if (_testBox is not null) _testBox.Focus(FocusState.Programmatic);
        else (_next.IsEnabled ? _next : _back).Focus(FocusState.Programmatic);
    });

    private void Arrange(global::Windows.Foundation.Size size)
    {
        if (size.Width <= 0) return;
        ArrangeWelcome(size);
        if (_narrow != size.Width < NarrowBelowWidth)
        {
            _narrow = !_narrow;
            _barsPlace.Content = _bars = Bars(_narrow);
            RefreshBars();
        }
        var welcome = _state.Step == SetupState.Welcome;
        Grid.SetColumnSpan(_stage, _narrow || welcome ? 2 : 1); Grid.SetRowSpan(_stage, _narrow && !welcome ? 1 : 2);
        Grid.SetColumn(_sheet, _narrow ? 0 : 1); Grid.SetColumnSpan(_sheet, _narrow ? 2 : 1);
        Grid.SetRow(_sheet, _narrow ? 1 : 0); Grid.SetRowSpan(_sheet, _narrow ? 1 : 2);
        _shell.ColumnDefinitions[0].Width = _narrow ? new(1, GridUnitType.Star) : new(Math.Clamp(size.Width * 0.36, 320, 460));
        _shell.RowDefinitions[0].Height = _narrow ? GridLength.Auto : new(1, GridUnitType.Star);
        _shell.RowDefinitions[1].Height = _narrow ? new(1, GridUnitType.Star) : new(0);
        _sheet.Margin = _narrow ? new Thickness(0) : new Thickness(0, 44, 12, 12);
        _sheet.CornerRadius = _narrow ? Look.SheetRadius : new CornerRadius(28);
        _body.Margin = _narrow ? new Thickness(24, 22, 24, 12) : new Thickness(36, 36, 36, 12);

        _segments.HorizontalAlignment = HorizontalAlignment.Center;
        _segments.VerticalAlignment = VerticalAlignment.Top;
        _segments.Margin = new Thickness(0, 18, 0, 0);
        if (_narrow)
        {
            _barsPlace.HorizontalAlignment = HorizontalAlignment.Left; _barsPlace.VerticalAlignment = VerticalAlignment.Center;
            _barsPlace.Margin = new Thickness(30, 44, 0, 20);
            _stageCopy.Margin = new Thickness(30 + _bars.Width + 26, 44, 28, 20);
            _stageCopy.VerticalAlignment = VerticalAlignment.Center;
            _title.FontSize = 22; _subtitle.FontSize = 14;
            Align(TextAlignment.Left);
        }
        else
        {
            // Fixed places, so nothing jumps when a step has a longer text.
            var middle = Math.Max(size.Height * 0.4, 170);
            _barsPlace.HorizontalAlignment = HorizontalAlignment.Center; _barsPlace.VerticalAlignment = VerticalAlignment.Top;
            _barsPlace.Margin = new Thickness(0, middle - _bars.Height / 2, 0, 0);
            _stageCopy.Margin = new Thickness(32, middle + _bars.Height / 2 + 40, 32, 0);
            _stageCopy.VerticalAlignment = VerticalAlignment.Top;
            _title.FontSize = 28; _subtitle.FontSize = 15;
            Align(TextAlignment.Center);
        }

        void Align(TextAlignment alignment)
        {
            foreach (var text in new[] { _title, _subtitle, _progress }) text.TextAlignment = alignment;
        }
    }

    // The next step comes in from the side it lies on. Only the compositor moves.
    private void Enter(bool forward)
    {
        if (!Look.Motion || _state.Step == SetupState.Welcome) return;
        foreach (var element in new FrameworkElement[] { _body, _stageCopy })
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new(0.1f, 0.9f), new(0.2f, 1));
            var move = compositor.CreateScalarKeyFrameAnimation();
            move.Duration = TimeSpan.FromMilliseconds(Unfold.Milliseconds);
            move.InsertKeyFrame(0, forward ? 36 : -36); move.InsertKeyFrame(1, 0, ease);
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = TimeSpan.FromMilliseconds(180);
            fade.InsertKeyFrame(0, 0); fade.InsertKeyFrame(1, 1);
            visual.StartAnimation("Translation.X", move);
            visual.StartAnimation("Opacity", fade);
        }
    }

    private void Stage(string title, string subtitle)
    {
        _title.Text = title; _subtitle.Text = subtitle;
    }
}
