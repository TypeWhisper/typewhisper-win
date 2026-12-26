using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using global::Windows.Graphics;
using System.Numerics;

namespace TypeWhisper.WinUI;

/// <summary>What the dictation view shows. The functions are asked while it is on the screen.</summary>
internal sealed class DictationStageSource
{
    internal required Func<DictationOverlayState> State { get; init; }
    internal required Func<float> Level { get; init; }
    internal required Func<string> Text { get; init; }
    /// <summary>The workflow that will handle the text, and the ones that can take over.</summary>
    internal required Func<StageWorkflowView> Workflows { get; init; }
    /// <summary>Hands the text to a workflow, or with null back to the rule from the start.</summary>
    internal required Action<string?> ChooseWorkflow { get; init; }
    /// <summary>Whether Esc reaches TypeWhisper now and cancels.</summary>
    internal required Func<bool> EscapeCancels { get; init; }
    internal required Action Stop { get; init; }
    /// <summary>Cancels the transcription; null when there is nothing to cancel.</summary>
    internal required Func<Action?> Cancel { get; init; }
}

/// <summary>
/// The blue view beside the tray icon while a dictation runs. It never takes the focus from the app the text goes to,
/// also not when its buttons are clicked.
/// </summary>
internal sealed class DictationStageWindow : Window
{
    internal const double LogicalWidth = 456;
    private const double TextLines = 2;
    private readonly DictationStageSource _source;
    private readonly Border _root = new() { Background = Look.Brush("StageBrush"), CornerRadius = new CornerRadius(8), BorderBrush = Look.Brush("OnStageBrush") };
    private readonly TextBlock _title = Look.Text("", 19, "OnStageBrush");
    private readonly StackPanel _escape = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _text = Look.Text("", 18, "OnStageBrush");
    private readonly ScrollViewer _textScroll;
    private readonly StageWave _wave = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly LogoBars _working = new(38, Look.Color("OnStageBrush")) { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _controls = new() { ColumnSpacing = 16, Height = 44 };
    private readonly HandCursorButton _button = Look.Button("", "StageButtonStyle");
    private readonly Border _stopMark = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(2), Background = Look.Brush("RecordBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _buttonText = Look.Text("", 15, "OnStageButtonBrush");
    private readonly Grid _strip = new() { ColumnSpacing = 10, Padding = new Thickness(20, 11, 20, 11) };
    private readonly StageWorkflowStrip _workflows = new();
    private readonly DispatcherQueueTimer _timer;
    private Func<double, double, ScreenRect>? _bounds;
    private bool _transcript, _closed;
    private DictationPhase? _spoken;
    private string _spokenMessage = "";
    private int _ticks;

    internal bool IsShown { get; private set; }
    /// <summary>The height on the screen in device-independent pixels.</summary>
    internal double ShownHeight { get; private set; }

    internal DictationStageWindow(DictationStageSource source)
    {
        this.Track();
        _source = source;
        // The colors here are those of the contrast theme, so Windows need not put boxes behind the text.
        _root.HighContrastAdjustment = ElementHighContrastAdjustment.None;
        Title = Loc.T("TypeWhisper Recording Overlay");
        _title.FontWeight = _buttonText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        // A translation places the key where its sentence needs it.
        var sentence = Loc.T("{0} cancels").Split("{0}");
        var key = new StageKeys(12); key.Show("Esc");
        foreach (var part in new FrameworkElement?[] { Words(sentence[0]), key, Words(sentence.Length > 1 ? sentence[1] : "") }) if (part is not null) _escape.Children.Add(part);
        var head = new Grid { ColumnSpacing = 12, MinHeight = 28 };
        head.ColumnDefinitions.Add(new()); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        head.Children.Add(_title); Grid.SetColumn(_escape, 1); head.Children.Add(_escape);
        _textScroll = new ScrollViewer { Content = _text, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };
        _text.SizeChanged += (_, _) => _textScroll.ChangeView(null, _textScroll.ScrollableHeight, null, true);
        var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        words.Children.Add(_stopMark); words.Children.Add(_buttonText);
        _button.Content = words; _button.MinHeight = 42; _button.Height = 42; _button.Padding = new Thickness(22, 0, 22, 0); _button.CornerRadius = new CornerRadius(6);
        _button.IsTabStop = false;
        _button.Click += (_, _) => { if (_source.State().Phase == DictationPhase.Recording) _source.Stop(); else _source.Cancel()?.Invoke(); };
        _controls.ColumnDefinitions.Add(new()); _controls.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _controls.Children.Add(_wave); _controls.Children.Add(_working); Grid.SetColumn(_button, 1); _controls.Children.Add(_button);
        var body = new StackPanel { Spacing = 14, Padding = new Thickness(20, 17, 20, 18) };
        body.Children.Add(head); body.Children.Add(_textScroll); body.Children.Add(_controls);

        _strip.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); _strip.ColumnDefinitions.Add(new());
        _strip.Children.Add(new TypeWhisperGlyph { Kind = "workflow", Width = 17, Height = 17, Margin = new Thickness(0, 7, 0, 0), VerticalAlignment = VerticalAlignment.Top, Foreground = Look.Brush("OnStageBrush") });
        Grid.SetColumn(_workflows, 1); _strip.Children.Add(_workflows);
        _workflows.Chosen += id => { _source.ChooseWorkflow(id); ShowWorkflows(); };
        _workflows.Resized += Arrange;
        var strip = new Border { Child = _strip, CornerRadius = new CornerRadius(0, 0, 8, 8),
            Background = Look.HighContrast ? null : new Microsoft.UI.Xaml.Media.SolidColorBrush(global::Windows.UI.Color.FromArgb(51, 0, 0, 0)) };
        var shell = new StackPanel();
        shell.Children.Add(body); shell.Children.Add(strip);
        _root.Child = shell; _root.BorderThickness = new Thickness(Look.HighContrast ? 1 : 0);
        Content = _root;
        NativeWindowAppearance.MakeFloatingPanel(this);
        NativeWindowAppearance.MakeNonActivatingToolWindow(this);
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(60);
        _timer.Tick += (_, _) => Tick();
        this.WhenClosed(() => { _closed = true; IsShown = false; _timer.Stop(); });

        static TextBlock? Words(string text) => text.Trim().Length == 0 ? null : Look.Text(text.Trim(), "OnStageBrush");
    }

    /// <summary>Shows how the dictation stands now.</summary>
    /// <param name="transcript">Whether the recognized text shows.</param>
    /// <param name="fontSize">The text size the user chose for live text.</param>
    /// <param name="place">Where a view of this width and height goes, both in device-independent pixels.</param>
    internal void Update(bool transcript, double fontSize, Func<double, double, ScreenRect> place)
    {
        if (_closed) return;
        _bounds = place;
        var state = _source.State();
        var notice = state.ShowsCancelWarning || state.ShowsCancelled || state.Phase is DictationPhase.Error or DictationPhase.Copied;
        var recording = state.Phase == DictationPhase.Recording && !notice;
        _transcript = transcript && !notice;
        // The setting is the size in the narrow overlay; this view has room for half as much again.
        _text.FontSize = Math.Round(fontSize * 1.5); _text.LineHeight = Math.Round(fontSize * 1.5 * 1.55);
        // The place for the text is there from the start, so the view does not jump with the first words.
        _textScroll.Height = _text.LineHeight * TextLines;
        _textScroll.Visibility = _transcript ? Visibility.Visible : Visibility.Collapsed;
        _title.Text = notice ? state.AccessibleMessage : recording ? Clock(state.Duration) : state.Phase switch
        {
            DictationPhase.LoadingModel => Loc.T("Getting ready…"),
            DictationPhase.Completed => state.CopyChosen ? Loc.T("Copied") : Loc.T("Done"),
            _ => Loc.T("Writing…")
        };
        _title.FontSize = notice ? 16 : 19;
        _escape.Visibility = !notice && _source.EscapeCancels() ? Visibility.Visible : Visibility.Collapsed;
        var working = !notice && state.Phase is DictationPhase.Processing or DictationPhase.LoadingModel;
        _wave.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        _working.Visibility = working ? Visibility.Visible : Visibility.Collapsed; _working.Working = working;
        var cancel = working && _source.Cancel() is not null;
        _stopMark.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        _buttonText.Text = recording ? Loc.T("Stop") : Loc.T("Cancel");
        AutomationProperties.SetName(_button, _buttonText.Text);
        _button.Visibility = recording || cancel ? Visibility.Visible : Visibility.Collapsed;
        _controls.Visibility = recording || working ? Visibility.Visible : Visibility.Collapsed;
        ShowWorkflows();
        ShowText();
        Present();
        if (recording) { _wave.Running = true; _timer.Start(); } else { _timer.Stop(); _wave.Running = false; }
        Announce(state, notice);
    }

    internal void Hide()
    {
        if (!IsShown) return;
        IsShown = false; ShownHeight = 0;
        _timer.Stop(); _wave.Running = false; _working.Working = false;
        _text.Text = ""; _spoken = null; _spokenMessage = "";
        _workflows.Fold();
        AppWindow.Hide();
    }

    // The workflow can change while the recording runs. Afterwards the view keeps the one that got the text.
    private void ShowWorkflows()
    {
        var phase = _source.State().Phase;
        if (phase is DictationPhase.Recording or DictationPhase.LoadingModel or DictationPhase.Processing) _workflows.Show(_source.Workflows(), phase == DictationPhase.Recording);
    }

    private void ShowText()
    {
        if (!_transcript) return;
        var text = _source.Text();
        if (_text.Text != text) _text.Text = text;
    }

    private void Tick()
    {
        var state = _source.State();
        if (state.Phase != DictationPhase.Recording) return;
        _wave.Add((float)LogoBars.Loudness(_source.Level()));
        if (++_ticks % 4 != 0) return;
        if (!state.ShowsCancelWarning && _title.Text != Clock(state.Duration)) _title.Text = Clock(state.Duration);
        ShowText();
        // The workflow is only known once the app in front was looked at, and the user can go to another display.
        if (_ticks % 8 == 0) { ShowWorkflows(); Arrange(); }
    }

    private static string Clock(TimeSpan duration) => $"{(int)duration.TotalMinutes}:{duration.Seconds:00}";

    private void Present()
    {
        if (_bounds is null) return;
        Place(_bounds);
        if (IsShown) return;
        IsShown = true;
        AppWindow.Show(activateWindow: false);
        NativeWindowAppearance.RemoveSystemBorder(this);
    }

    // Only a new state shows the view. Hiding folds the workflows, and their new height must not bring it back.
    private void Arrange() { if (IsShown && _bounds is not null) Place(_bounds); }

    private void Place(Func<double, double, ScreenRect> place)
    {
        _root.Measure(new(LogicalWidth, double.PositiveInfinity));
        ShownHeight = _root.DesiredSize.Height;
        // First on the display, because the size in pixels depends on its scaling.
        var bounds = place(LogicalWidth, ShownHeight);
        if (AppWindow.Position.X != bounds.X || AppWindow.Position.Y != bounds.Y || AppWindow.Size.Width != bounds.Width || AppWindow.Size.Height != bounds.Height)
            AppWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
    }

    // The view has no focus a screen reader could follow, so it says itself what changed.
    private void Announce(DictationOverlayState state, bool notice)
    {
        var message = notice ? state.AccessibleMessage : "";
        if (_spoken == state.Phase && _spokenMessage == message) return;
        (_spoken, _spokenMessage) = (state.Phase, message);
        var text = notice ? message : state.Phase == DictationPhase.Recording ? Loc.T("Listening…") : _title.Text;
        AutomationProperties.SetName(_root, text);
        (FrameworkElementAutomationPeer.FromElement(_button) ?? FrameworkElementAutomationPeer.CreatePeerForElement(_button))
            ?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.ImportantMostRecent, text, "dictation-state");
    }
}

/// <summary>The voice of the last seconds as bars that move to the left and fade there.</summary>
internal sealed class StageWave : UserControl
{
    private const int Bars = 36;
    private const float Thickness = 4, Step = 7, Tall = 44;
    private readonly float[] _levels = new float[Bars];
    private readonly CompositionRoundedRectangleGeometry[] _bars = new CompositionRoundedRectangleGeometry[Bars];
    private ShapeVisual? _visual;

    internal StageWave()
    {
        Width = Bars * Step - (Step - Thickness); Height = Tall; HorizontalAlignment = HorizontalAlignment.Left;
        IsHitTestVisible = false; IsTabStop = false;
        // Content of its own keeps the element in the tree with this size; the bars hang on its visual.
        Content = new Grid();
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) => Build();
    }

    /// <summary>Starting over forgets the voice of the last dictation.</summary>
    internal bool Running
    {
        set
        {
            if (field == value) return;
            field = value;
            Array.Clear(_levels);
            Draw();
        }
    }

    internal void Add(float level)
    {
        Array.Copy(_levels, 1, _levels, 0, Bars - 1);
        _levels[^1] = Math.Clamp(level, 0, 1);
        Draw();
    }

    private void Build()
    {
        if (_visual is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        _visual = compositor.CreateShapeVisual();
        _visual.Size = new Vector2((float)Width, Tall);
        var color = Look.Color("OnStageBrush");
        for (var i = 0; i < Bars; i++)
        {
            _bars[i] = compositor.CreateRoundedRectangleGeometry();
            _bars[i].CornerRadius = new Vector2(Thickness / 2);
            var shape = compositor.CreateSpriteShape(_bars[i]);
            shape.FillBrush = compositor.CreateColorBrush(color with { A = (byte)(90 + 165 * i / (Bars - 1)) });
            _visual.Shapes.Add(shape);
        }
        ElementCompositionPreview.SetElementChildVisual(this, _visual);
        Draw();
    }

    private void Draw()
    {
        if (_visual is null) return;
        for (var i = 0; i < Bars; i++)
        {
            var height = Math.Max(Thickness, Tall * _levels[i]);
            _bars[i].Size = new Vector2(Thickness, height);
            _bars[i].Offset = new Vector2(i * Step, (Tall - height) / 2);
        }
    }
}
