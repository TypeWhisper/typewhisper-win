using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.WinUI.Platform;
using global::Windows.Graphics;
using global::Windows.UI;

namespace TypeWhisper.WinUI;


public sealed partial class OverlayWindow : Window
{
    // The pill grows inside a window of one size. Everything around it lets clicks through to the app behind.
    private const int WindowWidth = 440;
    private const int WindowHeight = 300;
    private const int MinimalWidth = 112;
    private const int MinimalHeight = 22;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private readonly Stopwatch _duration = new();
    private readonly float[] _levels = new float[64];
    private readonly AudioLevelSource _audioLevelSource = new();
    private readonly Random _random = new(73);
    private readonly Func<float>? _externalLevel;
    private readonly Func<DictationOverlayState>? _runtimeState;
    private readonly Func<string>? _liveText;
    private uint _iconProcessId;
    private bool _closed;
    private int _iconRequest;
    private TranscriptPreviewWindow? _transcriptWindow;
    private long _lastCompositionTimestamp;
    private double _renderAccumulatorTicks;
    // CompositionTarget.Rendering runs once per display frame, and while it is attached XAML renders every frame, on a
    // 240 Hz display four for each step of the waveform (at most 60 a second, see OnFrame). Up to this rate the indicator
    // keeps it: each step lands on a display frame, evenly spaced on 60 and 120 Hz. Faster displays use a timer instead,
    // with one step per tick. It ticks once per Windows timer period of 15.6 ms, 64 times a second, so the waveform
    // scrolls about 7 % faster there. Limiting the ticks to 60 steps a second left every 16th tick without a step, which
    // showed as stutter.
    private const int FrameTimerAboveHz = 125;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _frameTimer;
    private bool _renderingAttached;
    private bool _stepPerTick;

    // Picks the frame source for the display the indicator is on; called again when it moves to another display.
    private void StartFrameLoop()
    {
        if (Resting)
        {
            StopFrameLoop();
            // Only follows the user to another display.
            _restTimer ??= RestTimer();
            _restTimer.Start();
            return;
        }
        _restTimer?.Stop();
        _stepPerTick = NativeMethods.RefreshRateOf(WinRT.Interop.WindowNative.GetWindowHandle(this)) > FrameTimerAboveHz;
        if (_stepPerTick)
        {
            DetachRendering();
            if (_frameTimer is null)
            {
                _frameTimer = DispatcherQueue.CreateTimer();
                // An interval well below one timer period gives a tick in each of them. At 15 ms about every fifth tick
                // slipped to the next period, and at 16.7 ms every one.
                _frameTimer.Interval = TimeSpan.FromMilliseconds(10);
                _frameTimer.IsRepeating = true;
                _frameTimer.Tick += (_, _) => OnFrame();
            }
            if (!_frameTimer.IsRunning)
            {
                _lastCompositionTimestamp = 0;
                _frameTimer.Start();
            }
        }
        else
        {
            _frameTimer?.Stop();
            if (!_renderingAttached) CompositionTarget.Rendering += CompositionTarget_Rendering;
            _renderingAttached = true;
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _restTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer RestTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += (_, _) => FollowDisplay();
        return timer;
    }

    private void StopFrameLoop()
    {
        _restTimer?.Stop();
        _frameTimer?.Stop();
        DetachRendering();
    }

    private void DetachRendering()
    {
        if (_renderingAttached) CompositionTarget.Rendering -= CompositionTarget_Rendering;
        _renderingAttached = false;
    }

    private void CompositionTarget_Rendering(object? sender, object e) => OnFrame();
    private double _phase;
    private bool _useMicrophone;
    private bool _isLoaded;
    private bool _transcriptPreviewEnabled;
    private OverlayMode _mode;
    private bool _previewVisible;
    private bool _sessionStarted;
    private bool _paused;
    private bool _technicalDetails;
    private int _diagnosticDrawCount;
    private long _diagnosticSampleStart = Stopwatch.GetTimestamp();
    private double _scale = 1;
    private OverlayPreferences _layout = OverlayPreferences.Default;
    private readonly OverlayPanel _panel = new();
    internal void SetLayout(OverlayPreferences preferences)
    {
        var floating = _layout.FloatingLiveText != preferences.FloatingLiveText;
        _layout = preferences;
        _transcriptWindow?.SetTextSize(preferences.LiveTranscriptionFontSize);
        _panel.TextSize = preferences.LiveTranscriptionFontSize;
        _panel.ApplyDesign(preferences.Design);
        NativeWindowAppearance.ShowInCaptures(this, preferences.ShowInCaptures);
        if (_transcriptWindow is { } transcript) NativeWindowAppearance.ShowInCaptures(transcript, preferences.ShowInCaptures);
        if (floating) SetTranscriptPreviewEnabled(_transcriptPreviewEnabled);
    }

    /// <summary>How far a notice has to stay away from its usual place, so it does not cover the overlay.</summary>
    internal double NoticeOffset => _mode == OverlayMode.Minimal ? MinimalHeight + 8 : OverlayPanel.Edge + _panel.ShownHeight + 8 - NoticeWindow.EdgeMargin;

    internal LiveTextPreviewFrame? FloatingPlacement => _transcriptWindow?.FloatingPlacement;
    internal event Action<LiveTextPreviewFrame>? FloatingPlacementChanged;

    internal void SetFloatingTextSize(double width, double height)
    {
        if (_previewVisible) _transcriptWindow?.SetFloatingSize(width, height);
    }

    private readonly Stopwatch _feedbackClock = new();
    internal bool IsCorrectionFeedbackVisible { get; private set; }
    internal void ShowCorrectionFeedback(IReadOnlyList<TypeWhisper.Core.Models.LearnedDictionaryCorrection> corrections, DisplayArea area)
    {
        if (corrections.Count == 0 || _closed) return;
        HidePreview();
        SetTranscriptPreviewEnabled(false);
        // The same place and look, also for someone who chose Minimal, whose line has no room for words.
        SetMode(OverlayMode.Overlay, area);
        _panel.ShowSaved(corrections.Count == 1 ? Loc.T("Saved to Dictionary") : Loc.T("Saved {0} corrections to Dictionary", corrections.Count),
            string.Join(" · ", corrections.Select(c => $"{c.Original} → {c.Replacement}")));
        IsCorrectionFeedbackVisible = true;
        _previewVisible = _sessionStarted = true;
        _feedbackClock.Restart();
        ConfigureNativeWindow();
        AppWindow.Show(activateWindow: false);
        NativeWindowAppearance.RemoveOverlayFrame(this);
        StartFrameLoop();
        FadeIn();
    }
    /// <summary>Whether the overlay only waits for the next dictation. Then nothing moves and nothing is drawn.</summary>
    internal bool Resting { get; set { if (field == value) return; field = _panel.Still = value; Array.Clear(_levels); if (_sessionStarted) StartFrameLoop(); } }
    /// <summary>What the overlay says while it waits: ready, or why no dictation would start now.</summary>
    internal string RestingText { get; set { if (field == value) return; field = value; if (Resting && _previewVisible) UpdateStateAppearance(); } } = Loc.T("Ready");
    /// <summary>The notice about learned words is over.</summary>
    internal event Action? CorrectionFeedbackEnded;
    internal bool IsPaused => _paused;
    internal bool IsPreviewVisible => _previewVisible;

    internal OverlayWindow(bool transcriptPreviewEnabled = true, Func<float>? externalLevel = null, Func<DictationOverlayState>? runtimeState = null, Func<string>? liveText = null)
    {
        this.Track();
        _liveText = liveText;
        _externalLevel = externalLevel;
        _runtimeState = runtimeState;
        _transcriptPreviewEnabled = transcriptPreviewEnabled;
        InitializeComponent();
        OverlayRoot.Children.Add(_panel);
        Title = Loc.T("TypeWhisper Recording Overlay");
        NativeWindowAppearance.ApplyAppTitleBar(this);
        SystemBackdrop = new WinUIEx.TransparentTintBackdrop();
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
        NativeWindowAppearance.RemoveOverlayFrame(this);
        AppWindow.Resize(new SizeInt32(WindowWidth, WindowHeight));

        OverlayRoot.Loaded += (_, _) =>
        {
            NativeWindowAppearance.RemoveOverlayFrame(this);
            DispatcherQueue.TryEnqueue(
                Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => NativeWindowAppearance.RemoveOverlayFrame(this));
            _isLoaded = true;
            if (_previewVisible)
                BeginPreview();
            WaveformCanvas.Invalidate();
        };

        this.WhenClosed(() =>
        {
            _closed = true;
            _iconRequest++;
            StopFrameLoop();
            _audioLevelSource.Dispose();
            WaveformCanvas.RemoveFromVisualTree();
            _transcriptWindow?.Close();
            _transcriptWindow = null;
            SystemBackdrop = null;
        });
    }

    internal void ActivateWithoutTakingFocus()
    {
        var starting = !_previewVisible;
        _previewVisible = true;
        ConfigureNativeWindow();
        AppWindow.Show(activateWindow: false);
        NativeWindowAppearance.RemoveOverlayFrame(this);
        DispatcherQueue.TryEnqueue(
            Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => NativeWindowAppearance.RemoveOverlayFrame(this));
        if (starting && _isLoaded)
            BeginPreview();
    }

    private void BeginPreview()
    {
        if (_sessionStarted) return;
        _sessionStarted = true;
        _paused = false;
        _useMicrophone = _externalLevel is null && _audioLevelSource.TryStart();
        _duration.Restart();
        Array.Clear(_levels);
        StartFrameLoop();
        UpdateStateAppearance();
        FadeIn();
        SetTranscriptPreviewEnabled(_transcriptPreviewEnabled);
    }

    internal void HidePreview()
    {
        IsCorrectionFeedbackVisible = false;
        _feedbackClock.Reset();
        NoticeText.Visibility = Visibility.Collapsed;
        _previewVisible = false;
        _sessionStarted = false;
        _paused = false;
        _duration.Stop();
        _audioLevelSource.Dispose();
        StopFrameLoop();
        _transcriptWindow?.HideImmediately();
        AppWindow.Hide();
        _panel.Open = false;
    }

    internal void TogglePaused()
    {
        if (!_previewVisible) return;
        _paused = !_paused;
        if (_paused)
        {
            _duration.Stop();
            _audioLevelSource.Dispose();
            Array.Clear(_levels);
        }
        else
        {
            _duration.Start();
            _useMicrophone = _audioLevelSource.TryStart();
        }
        _transcriptWindow?.SetPaused(_paused);
        UpdateStateAppearance();
        WaveformCanvas.Invalidate();
    }

    private static bool HasNotice(DictationOverlayState state) => state.ShowsCancelWarning || state.ShowsCancelled;

    private void UpdateStateAppearance()
    {
        if (IsCorrectionFeedbackVisible) return;
        if (_runtimeState is not null)
        {
            var state = _runtimeState();
            LoadIcon(Resting ? (uint)Environment.ProcessId : state.TargetProcessId);
            var notice = !Resting && HasNotice(state);
            WaveformCanvas.Visibility = notice ? Visibility.Collapsed : Visibility.Visible;
            NoticeText.Visibility = notice ? Visibility.Visible : Visibility.Collapsed;
            NoticeText.Text = notice ? state.AccessibleMessage : "";
            NoticeText.Foreground = state.ShowsCancelWarning
                ? new SolidColorBrush(Color.FromArgb(255, 244, 188, 106)) : (Brush)Application.Current.Resources["TextBrush"];
            ShowPanel();
            AutomationProperties.SetName(OverlayRoot, $"{ModeLabel()} · {(Resting ? RestingText : state.AccessibleMessage)}");
            ToolTipService.SetToolTip(MinimalRoot, Resting ? RestingText : state.AccessibleMessage);
            return;
        }
        LoadIcon((uint)Environment.ProcessId);
        ShowPanel();
        AutomationProperties.SetName(OverlayRoot, Loc.T("{0} recording preview · {1}", ModeLabel(), _paused ? Loc.T("Paused") : Loc.T("Recording")));
        _diagnosticSampleStart = Stopwatch.GetTimestamp();
        _diagnosticDrawCount = 0;
    }

    // What the pill says about the dictation now.
    private void ShowPanel()
    {
        if (_mode == OverlayMode.Minimal || IsCorrectionFeedbackVisible) return;
        if (Resting)
        {
            _panel.Show(new(OverlayMark.App, Status: RestingText));
            _panel.Listening = false;
            return;
        }
        var state = _runtimeState?.Invoke() ?? new DictationOverlayState(DictationPhase.Recording, _duration.Elapsed, "", "");
        var recording = state.Phase == DictationPhase.Recording && !HasNotice(state);
        ShowSlots(state);
        _panel.Show(OverlayContents.For(state, _layout, _paused, _transcriptPreviewEnabled && !_layout.FloatingLiveText ? LiveText() : ""));
        _panel.Listening = recording && !_paused;
        if (!recording) _panel.Details = "";
    }

    private string LiveText() => _liveText?.Invoke() ?? TranscriptPreviewWindow.DemoText(_duration.Elapsed);

    private string ModeLabel() => _mode == OverlayMode.Minimal ? Loc.T("Minimal") : Loc.T("Overlay");

    internal void SetMode(OverlayMode mode, DisplayArea area)
    {
        if (IsCorrectionFeedbackVisible) HidePreview();
        _mode = mode;
        var minimal = mode == OverlayMode.Minimal;
        MinimalRoot.Visibility = minimal ? Visibility.Visible : Visibility.Collapsed;
        _panel.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
        MinimalRoot.CornerRadius = _layout.AtTop ? new CornerRadius(0, 0, 9, 9) : new CornerRadius(9, 9, 0, 0);
        var logicalWidth = !minimal ? WindowWidth : !Resting && _runtimeState?.Invoke() is { } state && HasNotice(state) ? 280 : MinimalWidth;
        var logicalHeight = minimal ? MinimalHeight : WindowHeight;

        var work = area.WorkArea;
        var currentArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (currentArea?.DisplayId != area.DisplayId)
            AppWindow.Move(new PointInt32(work.X + work.Width / 2, work.Y + work.Height / 2));
        var dpi = NativeMethods.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        _scale = dpi == 0 ? 1 : dpi / 96d;
        // The pill keeps its distance from the edges itself, because its shadow needs the room around it.
        var width = Math.Min((int)Math.Round(logicalWidth * _scale), Math.Max(1, work.Width - (minimal ? (int)(32 * _scale) : 0)));
        var height = Math.Min((int)Math.Round(logicalHeight * _scale), work.Height);
        var sideMargin = minimal ? (int)Math.Round(24 * _scale) : 0;
        var x = _layout.HorizontalIndex switch { 0 => work.X + sideMargin, 2 => work.X + work.Width - width - sideMargin, _ => work.X + (work.Width - width) / 2 };
        AppWindow.MoveAndResize(new RectInt32(x, _layout.AtTop ? work.Y : work.Y + work.Height - height, width, height));
        _panel.Place(_layout.AtTop, _layout.HorizontalIndex);
        ConfigureNativeWindow();

        if (minimal) _transcriptWindow?.HideImmediately();
        else
        {
            AnchorTranscript();
            SetTranscriptPreviewEnabled(_transcriptPreviewEnabled);
        }
        UpdateStateAppearance();
        if (minimal) WaveformCanvas.Invalidate();
        // The indicator can be on another display now, so a running loop picks its source again.
        if (_renderingAttached || _frameTimer?.IsRunning == true || _restTimer?.IsRunning == true) StartFrameLoop();
    }

    internal void SetTranscriptPreviewEnabled(bool enabled)
    {
        _transcriptPreviewEnabled = enabled;
        if (!_isLoaded || !_previewVisible || _mode == OverlayMode.Minimal)
            return;

        if (enabled && _layout.FloatingLiveText)
            ShowTranscriptPreview();
        else
            _transcriptWindow?.SetExpanded(false, AppWindow.Position);
        ShowPanel();
    }

    internal void SetTechnicalDetailsEnabled(bool enabled)
    {
        _technicalDetails = enabled;
        _diagnosticSampleStart = Stopwatch.GetTimestamp();
        _diagnosticDrawCount = 0;
        _panel.Details = enabled && !IsCorrectionFeedbackVisible ? "- dBFS · - fps" : "";
    }

    // The text in a window of its own, which the user can move and resize.
    private void ShowTranscriptPreview()
    {
        if (_transcriptWindow is null)
        {
            _transcriptWindow = new TranscriptPreviewWindow(_liveText);
            _transcriptWindow.FloatingPlacementChanged += frame => FloatingPlacementChanged?.Invoke(frame);
            _transcriptWindow.SetTextSize(_layout.LiveTranscriptionFontSize);
            _transcriptWindow.WhenClosed(() => _transcriptWindow = null);
            NativeWindowAppearance.ShowInCaptures(_transcriptWindow, _layout.ShowInCaptures);
            AnchorTranscript();
            _transcriptWindow.ShowWithoutTakingFocus(AppWindow.Position);
        }

        AnchorTranscript();
        _transcriptWindow.SetPaused(_paused);
        _transcriptWindow.SetExpanded(true, AppWindow.Position);
    }

    // Before the user moves it, the window opens beside the pill.
    private void AnchorTranscript()
    {
        var bar = (int)Math.Round((OverlayPanel.Edge + OverlayPanel.BarHeight) * _scale);
        var (position, size) = (AppWindow.Position, AppWindow.Size);
        _transcriptWindow?.SetAnchor(new PointInt32(position.X + (int)Math.Round(OverlayPanel.Edge * _scale), _layout.AtTop ? position.Y : position.Y + size.Height - bar), _scale, _layout.AtTop, bar);
    }

    private void ShowSlots(DictationOverlayState state) => _panel.ShowSlots(SlotText(_layout.Left, state), SlotText(_layout.Right, state));

    private string SlotText(OverlayWidget widget, DictationOverlayState state) => widget switch
    {
        OverlayWidget.Timer => $"{(int)state.Duration.TotalMinutes}:{state.Duration.Seconds:00}",
        // The regional short time, so 12-hour regions read "10:05 PM".
        OverlayWidget.Clock => DateTime.Now.ToString("t", CultureInfo.CurrentCulture),
        OverlayWidget.Profile => _runtimeState is null ? Loc.T("Workflow") : state.Workflow,
        OverlayWidget.HotkeyMode => _runtimeState is null ? Loc.T("Toggle") : state.RecordingModeLabel,
        OverlayWidget.AppName => state.TargetApp.Length > 0 ? Loc.T(state.TargetApp) : "Notepad",
        OverlayWidget.Indicator => _paused ? Loc.T("Paused") : Loc.T("Recording"),
        _ => ""
    };

    private void LoadIcon(uint processId)
    {
        if (_iconProcessId == processId) return;
        _iconProcessId = processId;
        _ = UpdateTargetIconAsync(processId, ++_iconRequest);
    }

    private async Task UpdateTargetIconAsync(uint processId, int request)
    {
        _panel.Icon = null;
        var icon = await TargetAppIcon.LoadAsync(processId);
        if (!_closed && request == _iconRequest) _panel.Icon = icon;
    }

    internal Func<DisplayArea>? DisplayProvider { get; set; }
    private readonly Stopwatch _displayCheck = Stopwatch.StartNew();

    private void FollowDisplay()
    {
        if (!_previewVisible || IsCorrectionFeedbackVisible || DisplayProvider is null) return;
        _displayCheck.Restart();
        var area = DisplayProvider();
        if (DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.None)?.DisplayId != area.DisplayId) SetMode(_mode, area);
    }

    private void OnFrame()
    {
        if (_displayCheck.ElapsedMilliseconds >= 250) FollowDisplay();
        if (IsCorrectionFeedbackVisible)
        {
            var remaining = Math.Clamp(1 - _feedbackClock.Elapsed.TotalSeconds / 12, 0, 1);
            _panel.SavedTimeLeft = remaining;
            _panel.Step();
            if (remaining == 0) { HidePreview(); CorrectionFeedbackEnded?.Invoke(); }
            return;
        }
        if (_mode != OverlayMode.Minimal) _panel.Step();
        if (_paused || !_previewVisible) return;
        var timestamp = Stopwatch.GetTimestamp();
        var targetTicks = Stopwatch.Frequency / 60d;
        if (_lastCompositionTimestamp == 0)
            _lastCompositionTimestamp = timestamp - (long)targetTicks;

        var elapsedTicks = Math.Min(timestamp - _lastCompositionTimestamp, targetTicks * 4);
        // On the timer every tick is a step (see StartFrameLoop), unless it comes less than 12 ms after the last one: if
        // something in this process asks Windows for a finer timer resolution, the 10 ms interval really ticks every
        // 10 ms (96 times a second in a probe). Every second tick then waits, so the waveform keeps a steady pace.
        if (_stepPerTick && elapsedTicks < Stopwatch.Frequency * 12 / 1000d) return;
        _lastCompositionTimestamp = timestamp;
        // Display frames are limited to 60 steps a second.
        if (!_stepPerTick)
        {
            _renderAccumulatorTicks += elapsedTicks;
            if (_renderAccumulatorTicks < targetTicks)
                return;
            _renderAccumulatorTicks %= targetTicks;
        }

        _phase += 0.19;
        var carrier = (Math.Sin(_phase) + 1) * 0.5;
        var phrase = (Math.Sin(_phase * 0.16) + 1) * 0.5;
        var demoRms = Math.Clamp((carrier * 0.56 + _random.NextDouble() * 0.16) * phrase, 0.025, 0.94);
        var dbfs = _externalLevel is not null ? 20 * Math.Log10(Math.Max(0.000001f, _externalLevel()))
            : _useMicrophone ? _audioLevelSource.LatestDbfs : 20 * Math.Log10(demoRms);
        var sampleSeconds = (timestamp - _diagnosticSampleStart) / (double)Stopwatch.Frequency;
        _diagnosticDrawCount++;
        if (sampleSeconds >= 1)
        {
            if (_technicalDetails && _mode == OverlayMode.Overlay)
                _panel.Details = $"{dbfs:0} dBFS · {_diagnosticDrawCount / sampleSeconds:0} fps";
            _diagnosticSampleStart = timestamp;
            _diagnosticDrawCount = 0;
        }
        if (_mode == OverlayMode.Overlay)
        {
            _panel.Level(Math.Clamp((float)(dbfs + 50) / 32, 0, 1));
            // Words and the time change a few times a second at most.
            if (++_steps % 6 == 0) ShowPanel();
            return;
        }
        var normalized = (float)Math.Clamp((dbfs + 60) / 60, 0, 1);

        Array.Copy(_levels, 1, _levels, 0, _levels.Length - 1);
        var previous = _levels[^2];
        _levels[^1] = normalized > previous
            ? previous + (normalized - previous) * 0.68f
            : previous + (normalized - previous) * 0.20f;
        WaveformCanvas.Invalidate();
    }
    private int _steps;

    private void WaveformCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (!Resting && _runtimeState?.Invoke() is { Phase: DictationPhase.Processing or DictationPhase.Error or DictationPhase.Copied or DictationPhase.Completed or DictationPhase.LoadingModel } state)
        {
            var color = state.Phase == DictationPhase.Error ? Color.FromArgb(255, 255, 120, 130)
                : state.Phase == DictationPhase.Completed ? Color.FromArgb(255, 96, 210, 140) : Color.FromArgb(255, 244, 188, 106);
            var centerY = (float)sender.Size.Height / 2;
            for (var i = -1; i <= 1; i++) args.DrawingSession.FillCircle((float)sender.Size.Width / 2 + i * 10, centerY, 2.5f, color);
            return;
        }
        var size = sender.Size;
        if (size.Width <= 1 || size.Height <= 1)
            return;

        if (_paused)
        {
            var pauseColor = Color.FromArgb(255, 244, 188, 106);
            args.DrawingSession.FillRoundedRectangle((float)size.Width / 2 - 5, 2, 3, 10, 1, 1, pauseColor);
            args.DrawingSession.FillRoundedRectangle((float)size.Width / 2 + 2, 2, 3, 10, 1, 1, pauseColor);
            return;
        }
        const int barCount = 16;
        var center = (float)size.Height / 2;
        var width = (float)size.Width;
        var slotWidth = width / barCount;
        var barWidth = MathF.Max(2, slotWidth * 0.54f);
        for (var index = 0; index < barCount; index++)
        {
            var historyIndex = (int)MathF.Round(index / (float)(barCount - 1) * (_levels.Length - 1));
            var envelope = MathF.Sin(index / (float)(barCount - 1) * MathF.PI);
            var barHeight = MathF.Max(2.5f, _levels[historyIndex] * envelope * ((float)size.Height - 7));
            var x = index * slotWidth + (slotWidth - barWidth) / 2;
            var y = center - barHeight / 2;
            var alpha = (byte)(150 + envelope * 105);
            args.DrawingSession.FillRoundedRectangle(
                x, y, barWidth, barHeight, barWidth / 2, barWidth / 2,
                _paused ? Color.FromArgb(alpha, 244, 188, 106) : Color.FromArgb(alpha, 10, 132, 255));
        }
    }

    private void FadeIn()
    {
        if (_mode != OverlayMode.Minimal) { _panel.Open = true; return; }
        var visual = ElementCompositionPreview.GetElementVisual(MinimalRoot);
        visual.Scale = Vector3.One;
        if (!new global::Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            visual.Opacity = 1;
            return;
        }

        var compositor = visual.Compositor;
        visual.Opacity = 0;
        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = TimeSpan.FromMilliseconds(140);
        opacity.InsertKeyFrame(0, 0);
        opacity.InsertKeyFrame(1, 1, compositor.CreateCubicBezierEasingFunction(new Vector2(0, 0), new Vector2(0, 1)));
        visual.StartAnimation(nameof(visual.Opacity), opacity);

    }

    private void ConfigureNativeWindow()
    {
        NativeWindowAppearance.MakeNonActivatingToolWindow(this, clicksPassThrough: _mode != OverlayMode.Minimal);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var preference = DwmwcpRound;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        NativeWindowAppearance.RemoveOverlayFrame(this);
    }
}
