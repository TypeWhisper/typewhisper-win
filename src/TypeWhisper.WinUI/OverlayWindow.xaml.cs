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
    internal const int WindowWidth = 458;
    internal const int WindowHeight = 72;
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

    private void StopFrameLoop()
    {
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
    private int _logicalWidth = WindowWidth;
    private int _logicalHeight = WindowHeight;
    private OverlayPreferences _layout = new(OverlayMode.Standard, true, false);
    internal void SetLayout(OverlayPreferences preferences)
    {
        _layout = preferences;
        _transcriptWindow?.SetTextSize(preferences.LiveTranscriptionFontSize);
        _transcriptWindow?.SetFloating(preferences.FloatingLiveText);
        SetJoinedShape(_transcriptPreviewEnabled && _mode != OverlayMode.Minimal);
    }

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
        SetTechnicalDetailsEnabled(false);
        // Use the same anchor and shell, with enough room for a readable acknowledgement even in Minimal mode.
        SetMode(OverlayMode.Standard, area);
        CorrectionHeading.Text = corrections.Count == 1 ? Loc.T("Saved to Dictionary") : Loc.T("Saved {0} corrections to Dictionary", corrections.Count);
        CorrectionText.Text = string.Join(" · ", corrections.Select(c => $"{c.Original} → {c.Replacement}"));
        RecordingLayout.Visibility = NoticeText.Visibility = DiagnosticsText.Visibility = Visibility.Collapsed;
        CorrectionFeedback.Visibility = Visibility.Visible;
        CorrectionCountdown.ScaleX = 1;
        IsCorrectionFeedbackVisible = true;
        _previewVisible = _sessionStarted = true;
        _feedbackClock.Restart();
        ConfigureNativeWindow();
        AppWindow.Show(activateWindow: false);
        NativeWindowAppearance.RemoveOverlayFrame(this);
        StartFrameLoop();
        FadeIn();
    }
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
        Title = Loc.T("TypeWhisper Recording Overlay");
        StatusText.Text = Loc.T("RECORDING");
        CorrectionHeading.Text = Loc.T("Saved to Dictionary");
        DiagnosticsText.Text = Loc.T("Measuring…");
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
        PositionBottomCenter();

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
        CorrectionFeedback.Visibility = Visibility.Collapsed;
        RecordingLayout.Visibility = Visibility.Visible;
        NoticeText.Visibility = Visibility.Collapsed;
        _previewVisible = false;
        _sessionStarted = false;
        _paused = false;
        _duration.Stop();
        _audioLevelSource.Dispose();
        StopFrameLoop();
        _transcriptWindow?.HideImmediately();
        AppWindow.Hide();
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
        if (_runtimeState is not null)
        {
            var state = _runtimeState();
            if (_iconProcessId != state.TargetProcessId)
            {
                _iconProcessId = state.TargetProcessId;
                _ = UpdateTargetIconAsync(state.TargetProcessId, ++_iconRequest);
            }
            StatusText.Text = state.Label;
            StatusText.Foreground = new SolidColorBrush(state.Phase == DictationPhase.Error ? Color.FromArgb(255, 255, 120, 130)
                : state.Phase == DictationPhase.Copied ? Color.FromArgb(255, 244, 188, 106) : Color.FromArgb(255, 10, 132, 255));
            var notice = HasNotice(state);
            if (!IsCorrectionFeedbackVisible)
            {
                RecordingLayout.Visibility = notice ? Visibility.Collapsed : Visibility.Visible;
                NoticeText.Visibility = notice ? Visibility.Visible : Visibility.Collapsed;
            }
            NoticeText.Text = notice ? state.AccessibleMessage : "";
            NoticeText.FontSize = _mode == OverlayMode.Minimal ? 11 : _mode == OverlayMode.Compact ? 12 : 14;
            NoticeText.Foreground = state.ShowsCancelWarning
                ? new SolidColorBrush(Color.FromArgb(255, 244, 188, 106)) : (Brush)Application.Current.Resources["TextBrush"];
            RecordingDot.Visibility = state.Phase == DictationPhase.Recording ? Visibility.Visible : Visibility.Collapsed;
            PauseMark.Visibility = Visibility.Collapsed;
            AutomationProperties.SetName(OverlayRoot, $"{ModeLabel()} · {state.AccessibleMessage}");
            ToolTipService.SetToolTip(OverlayRoot, state.AccessibleMessage);
            return;
        }
        StatusText.Text = _paused ? Loc.T("PAUSED") : Loc.T("RECORDING");
        StatusText.Foreground = new SolidColorBrush(_paused
            ? Color.FromArgb(255, 244, 188, 106) : Color.FromArgb(255, 10, 132, 255));
        RecordingDot.Visibility = _paused ? Visibility.Collapsed : Visibility.Visible;
        if (_mode != OverlayMode.Minimal)
        {
            UpdateWidgetText(LeftWidgetText, _layout.Left);
            UpdateWidgetText(RightWidgetText, _layout.Right);
        }
        PauseMark.Visibility = _paused ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(OverlayRoot, Loc.T("{0} recording preview · {1}", ModeLabel(), _paused ? Loc.T("Paused") : Loc.T("Recording")));
        DiagnosticsText.Text = _paused ? Loc.T("Paused") : Loc.T("Measuring…");
        _diagnosticSampleStart = Stopwatch.GetTimestamp();
        _diagnosticDrawCount = 0;
    }

    private string ModeLabel() => _mode switch
    {
        OverlayMode.Compact => Loc.T("Compact"),
        OverlayMode.Minimal => Loc.T("Minimal"),
        OverlayMode.Stage => Loc.T("Dictation view"),
        _ => Loc.T("Standard")
    };

    internal void SetMode(OverlayMode mode, DisplayArea area)
    {
        if (IsCorrectionFeedbackVisible) HidePreview();
        _mode = mode;
        var minimal = mode == OverlayMode.Minimal;
        var compact = mode == OverlayMode.Compact;
        _logicalWidth = minimal ? (_runtimeState?.Invoke() is { } state && HasNotice(state) ? 280 : 112) : compact ? 280 : WindowWidth;
        _logicalHeight = minimal ? 22 : compact ? 36 : WindowHeight;
        OverlayRoot.Padding = minimal ? new Thickness(16, 4, 16, 4) : compact ? new Thickness(12, 6, 12, 6) : new Thickness(14, 10, 14, 10);
        DotHost.Visibility = minimal || compact ? Visibility.Collapsed : Visibility.Visible;
        DotHost.Width = DotHost.Height = compact ? 28 : 34;
        StatusHost.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
        StatusHost.Width = compact ? 42 : 104;
        StatusText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        DiagnosticsText.Visibility = _technicalDetails && mode == OverlayMode.Standard ? Visibility.Visible : Visibility.Collapsed;
        DurationText.Margin = compact ? new Thickness(0) : new Thickness(0, 2, 0, 0);
        StatusText.FontSize = compact ? 8 : 9;
        WaveformHost.Height = minimal ? 14 : compact ? 24 : 42;
        RecordingLayout.ColumnSpacing = minimal ? 0 : 12;
        ApplyWidgets();

        var work = area.WorkArea;
        var currentArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (currentArea?.DisplayId != area.DisplayId)
            AppWindow.Move(new PointInt32(work.X + work.Width / 2, work.Y + work.Height / 2));
        var dpi = NativeMethods.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        _scale = dpi == 0 ? 1 : dpi / 96d;
        var width = Math.Min((int)Math.Round(_logicalWidth * _scale), Math.Max(1, work.Width - (int)(32 * _scale)));
        var height = (int)Math.Round(_logicalHeight * _scale);
        var edgeMargin = minimal ? 0 : (int)Math.Round(38 * _scale);
        var sideMargin = (int)Math.Round(24 * _scale);
        var x = _layout.HorizontalIndex switch { 0 => work.X + sideMargin, 2 => work.X + work.Width - width - sideMargin, _ => work.X + (work.Width - width) / 2 };
        AppWindow.MoveAndResize(new RectInt32(x,
            _layout.AtTop ? work.Y + edgeMargin : work.Y + work.Height - height - edgeMargin, width, height));
        NativeWindowAppearance.RemoveOverlayFrame(this);

        if (minimal)
        {
            _transcriptWindow?.HideImmediately();
            SetJoinedShape(false);
        }
        else
        {
            AnchorTranscript();
            SetTranscriptPreviewEnabled(_transcriptPreviewEnabled);
            if (!_transcriptPreviewEnabled) SetJoinedShape(false);
        }
        UpdateStateAppearance();
        WaveformCanvas.Invalidate();
        // The indicator can be on another display now, so a running loop picks its source again.
        if (_renderingAttached || _frameTimer?.IsRunning == true) StartFrameLoop();
    }

    internal void SetTranscriptPreviewEnabled(bool enabled)
    {
        _transcriptPreviewEnabled = enabled;
        if (!_isLoaded || !_previewVisible || _mode == OverlayMode.Minimal)
            return;

        if (enabled)
            ShowTranscriptPreview();
        else
            _transcriptWindow?.SetExpanded(false, AppWindow.Position);
    }

    internal void SetTechnicalDetailsEnabled(bool enabled)
    {
        _technicalDetails = enabled;
        DiagnosticsText.Visibility = enabled && _mode == OverlayMode.Standard ? Visibility.Visible : Visibility.Collapsed;
        _diagnosticSampleStart = Stopwatch.GetTimestamp();
        _diagnosticDrawCount = 0;
        DiagnosticsText.Text = _paused ? Loc.T("Paused") : Loc.T("Measuring…");
    }

    private void ShowTranscriptPreview()
    {
        SetJoinedShape(true);
        if (_transcriptWindow is null)
        {
            _transcriptWindow = new TranscriptPreviewWindow(_liveText);
            _transcriptWindow.FloatingPlacementChanged += frame => FloatingPlacementChanged?.Invoke(frame);
            _transcriptWindow.SetTextSize(_layout.LiveTranscriptionFontSize);
            _transcriptWindow.SetFloating(_layout.FloatingLiveText);
            _transcriptWindow.Collapsed += (_, _) => SetJoinedShape(false);
            _transcriptWindow.WhenClosed(() =>
            {
                _transcriptWindow = null;
                SetJoinedShape(false);
            });
            AnchorTranscript();
            _transcriptWindow.ShowWithoutTakingFocus(AppWindow.Position);
        }

        AnchorTranscript();
        _transcriptWindow.SetPaused(_paused);
        _transcriptWindow.SetExpanded(true, AppWindow.Position);
    }

    private void SetJoinedShape(bool joined)
    {
        joined &= !_layout.FloatingLiveText;
        OverlayRoot.CornerRadius = _mode == OverlayMode.Minimal
            ? (_layout.AtTop ? new CornerRadius(0, 0, 9, 9) : new CornerRadius(9, 9, 0, 0)) : joined
            ? (_layout.AtTop ? new CornerRadius(14, 14, 0, 0) : new CornerRadius(0, 0, 14, 14))
            : new CornerRadius(14);
    }

    private void AnchorTranscript() => _transcriptWindow?.SetAnchor(AppWindow.Position, AppWindow.Size.Width, _scale, _layout.AtTop, AppWindow.Size.Height);

    private void ApplyWidgets()
    {
        var minimal = _mode == OverlayMode.Minimal;
        var left = minimal ? OverlayWidget.Waveform : _layout.Left;
        var right = minimal ? OverlayWidget.None : _layout.Right;
        WaveformHost.Visibility = left == OverlayWidget.Waveform || right == OverlayWidget.Waveform ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(WaveformHost, right == OverlayWidget.Waveform ? 2 : 1);
        StatusHost.Visibility = left == OverlayWidget.Timer || right == OverlayWidget.Timer ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(StatusHost, left == OverlayWidget.Timer ? 1 : 2);
        StatusHost.Width = _mode == OverlayMode.Compact ? 42 : 104;
        RecordingLayout.ColumnDefinitions[1].Width = left == OverlayWidget.None ? GridLength.Auto : right == OverlayWidget.Waveform ? new GridLength(1, GridUnitType.Auto) : new GridLength(1, GridUnitType.Star);
        RecordingLayout.ColumnDefinitions[2].Width = right == OverlayWidget.Waveform ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        RightWidgetHost.MaxWidth = _mode == OverlayMode.Compact ? 122 : 172;
        // Without a name beside it the icon carries the widget alone, so Standard shows it a little larger.
        var iconSize = _mode == OverlayMode.Compact ? 16 : 22;
        LeftAppIconHost.Width = LeftAppIconHost.Height = RightAppIconHost.Width = RightAppIconHost.Height = iconSize;
        LeftAppFallback.FontSize = RightAppFallback.FontSize = iconSize;
        UpdateWidgetText(LeftWidgetText, left);
        UpdateWidgetText(RightWidgetText, right);
        // A mandatory status dot remains even when both configurable slots are empty.
        DotHost.Visibility = minimal ? Visibility.Collapsed : Visibility.Visible;
        DotHost.Width = DotHost.Height = _mode == OverlayMode.Compact ? 18 : 34;
    }

    private void UpdateWidgetText(TextBlock text, OverlayWidget widget)
    {
        var host = text == LeftWidgetText ? LeftWidgetHost : RightWidgetHost;
        var iconHost = text == LeftWidgetText ? LeftAppIconHost : RightAppIconHost;
        host.Visibility = widget is OverlayWidget.None or OverlayWidget.Timer or OverlayWidget.Waveform ? Visibility.Collapsed : Visibility.Visible;
        iconHost.Visibility = widget == OverlayWidget.AppIcon ? Visibility.Visible : Visibility.Collapsed;
        text.Visibility = widget == OverlayWidget.AppIcon ? Visibility.Collapsed : Visibility.Visible;
        var appName = widget is OverlayWidget.AppName or OverlayWidget.AppIcon
            ? (_runtimeState?.Invoke().TargetApp is { } app ? Loc.T(app) : null) ?? "Notepad" : "";
        AutomationProperties.SetName(iconHost, widget == OverlayWidget.AppIcon ? appName : "");
        text.Text = widget switch
        {
            // The regional short time, so 12-hour regions read "10:05 PM". The host trims at 122/172 px, which holds it at 12 px.
            OverlayWidget.Clock => DateTime.Now.ToString("t", CultureInfo.CurrentCulture),
            OverlayWidget.Profile => _runtimeState is null ? Loc.T("Default profile") : "Parakeet",
            OverlayWidget.HotkeyMode => _runtimeState?.Invoke().RecordingModeLabel ?? Loc.T("Toggle"),
            OverlayWidget.AppName => appName,
            OverlayWidget.Indicator => _runtimeState?.Invoke().Label ?? (_paused ? Loc.T("Paused") : Loc.T("Recording")),
            _ => ""
        };
    }

    private async Task UpdateTargetIconAsync(uint processId, int request)
    {
        LeftAppIcon.Source = RightAppIcon.Source = null;
        LeftAppFallback.Visibility = RightAppFallback.Visibility = Visibility.Visible;
        var icon = await TargetAppIcon.LoadAsync(processId);
        if (_closed || request != _iconRequest) return;
        LeftAppIcon.Source = RightAppIcon.Source = icon;
        LeftAppFallback.Visibility = RightAppFallback.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PositionBottomCenter()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        if (area is null)
            return;

        var work = area.WorkArea;
        AppWindow.Move(new PointInt32(
            work.X + (work.Width - WindowWidth) / 2,
            work.Y + work.Height - WindowHeight - 38));
    }

    internal Func<DisplayArea>? DisplayProvider { get; set; }
    private readonly Stopwatch _displayCheck = Stopwatch.StartNew();

    private void OnFrame()
    {
        if (_previewVisible && !IsCorrectionFeedbackVisible && DisplayProvider is not null && _displayCheck.ElapsedMilliseconds >= 250)
        {
            _displayCheck.Restart();
            var area = DisplayProvider();
            var current = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.None);
            if (current?.DisplayId != area.DisplayId)
            {
                SetMode(_mode, area);
                AnchorTranscript();
            }
        }
        if (IsCorrectionFeedbackVisible)
        {
            var remaining = Math.Clamp(1 - _feedbackClock.Elapsed.TotalSeconds / 12, 0, 1);
            CorrectionCountdown.ScaleX = remaining;
            if (remaining == 0) HidePreview();
            return;
        }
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
        if (sampleSeconds >= 1)
        {
            if (_technicalDetails && _mode == OverlayMode.Standard)
                DiagnosticsText.Text = $"{dbfs:0} dBFS · {_diagnosticDrawCount / sampleSeconds:0} fps";
            _diagnosticSampleStart = timestamp;
            _diagnosticDrawCount = 0;
        }
        var normalized = (float)Math.Clamp((dbfs + 60) / 60, 0, 1);

        Array.Copy(_levels, 1, _levels, 0, _levels.Length - 1);
        var previous = _levels[^2];
        _levels[^1] = normalized > previous
            ? previous + (normalized - previous) * 0.68f
            : previous + (normalized - previous) * 0.20f;

        DurationText.Text = (_runtimeState?.Invoke().Duration ?? _duration.Elapsed).ToString(@"mm\:ss");
        if (_mode != OverlayMode.Minimal)
        {
            UpdateWidgetText(LeftWidgetText, _layout.Left);
            UpdateWidgetText(RightWidgetText, _layout.Right);
        }
        WaveformCanvas.Invalidate();
    }

    private void WaveformCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_runtimeState?.Invoke() is { Phase: DictationPhase.Processing or DictationPhase.Error or DictationPhase.Copied or DictationPhase.Completed or DictationPhase.LoadingModel } state)
        {
            var color = state.Phase == DictationPhase.Error ? Color.FromArgb(255, 255, 120, 130)
                : state.Phase == DictationPhase.Completed ? Color.FromArgb(255, 96, 210, 140) : Color.FromArgb(255, 244, 188, 106);
            var centerY = (float)sender.Size.Height / 2;
            for (var i = -1; i <= 1; i++) args.DrawingSession.FillCircle((float)sender.Size.Width / 2 + i * 10, centerY, 2.5f, color);
            return;
        }
        _diagnosticDrawCount++;
        var size = sender.Size;
        if (size.Width <= 1 || size.Height <= 1)
            return;

        if (_paused && _mode == OverlayMode.Minimal)
        {
            var pauseColor = Color.FromArgb(255, 244, 188, 106);
            args.DrawingSession.FillRoundedRectangle((float)size.Width / 2 - 5, 2, 3, 10, 1, 1, pauseColor);
            args.DrawingSession.FillRoundedRectangle((float)size.Width / 2 + 2, 2, 3, 10, 1, 1, pauseColor);
            return;
        }
        var barCount = _mode == OverlayMode.Minimal ? 16 : _mode == OverlayMode.Compact ? 28 : 44;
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
        var visual = ElementCompositionPreview.GetElementVisual(OverlayRoot);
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
        NativeWindowAppearance.MakeNonActivatingToolWindow(this);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var preference = DwmwcpRound;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
        NativeWindowAppearance.RemoveOverlayFrame(this);
    }
}
