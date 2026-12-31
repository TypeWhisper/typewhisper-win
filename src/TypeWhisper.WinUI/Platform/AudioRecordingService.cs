using NAudio;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.WinUI.Platform;

/// <summary>
/// Provides audio recording service behavior.
/// </summary>
public sealed partial class AudioRecordingService : IStreamingAudioSource, IDisposable
{
    private enum CaptureDisposalClassification
    {
        Routine,
        Failure,
        FallbackRecreated
    }

    private const int SampleRate = 16000;
    private const int BitsPerSample = 16;
    private const int Channels = 1;

    private const float AgcTargetRms = 0.1f;
    private const float AgcMaxGain = 20f;
    private const float AgcMinGain = 1f;
    private const float NormalizationTarget = 0.707f;
    private static readonly TimeSpan FallbackDevicePollInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Minimum per-chunk RMS level to consider as containing speech.
    /// Below this threshold, audio is treated as silence.
    /// </summary>
    public const float SpeechEnergyThreshold = 0.01f;

    private readonly IAudioInputDeviceProvider _deviceProvider;
    private readonly IAudioInputCaptureFactory _captureFactory;
    private readonly IAudioInputDeviceChangeNotifier? _deviceChangeNotifier;
    private readonly DictationRecoveryAudioStore? _recoveryStore;
    private readonly TimeSpan _devicePollInterval;
    private readonly object _deviceInfoCacheLock = new();
    private readonly object _deviceChangeCheckLock = new();
    private readonly object _captureLifecycleLock = new();
    private IAudioInputCapture? _waveIn;
    private IAudioInputCapture? _previewWaveIn;
    private MicrophoneTestDiagnostics? _previewDiagnostics;
    internal MicrophoneTestSnapshot? MicrophoneTest => _previewDiagnostics?.Snapshot();
    private readonly TypeWhisper.Presentation.RecoverySampleLimit _recoveryLimit = new();
    private List<float>? _sampleBuffer;
    // Samples of a recording that lost its microphone, until TakeRecordedSamples returns them.
    private float[]? _interruptedSamples;
    private bool _normalizeRecording = true;
    private readonly object _bufferLock = new();
    private bool _isRecording;
    private bool _isWarmedUp;
    private bool _isPreviewing;
    private bool _disposed;
    private DateTime _recordingStartTime;
    private int? _configuredDeviceNumber;
    private string? _configuredDeviceName;
    private IReadOnlyList<MicrophonePriorityItem> _microphonePriorityList = [];
    private int _activeDeviceNumber = -1;
    private string? _activeDeviceId;
    private string? _activeDeviceName;
    private float _peakRmsLevel;
    private float _preGainPeakRms;
    private IAudioInputCapture? _failedCaptureCleanup;
    private Exception? _lastCaptureFailure;
    private string? _lastCaptureFailureDeviceId;
    /// <summary>Whether a capture whose release failed is retained for an explicit retry.</summary>
    public bool HasUnreleasedCapture => _failedCaptureCleanup is not null;
    /// <summary>Retries a previously failed native release without creating another capture.</summary>
    public void RetryFailedCaptureCleanup()
    {
        lock (_captureLifecycleLock)
        {
            _failedCaptureCleanup?.Dispose();
            _failedCaptureCleanup = null;
        }
    }
    private float _currentRmsLevel;
    private System.Timers.Timer? _devicePollTimer;
    private IReadOnlyList<AudioInputDeviceInfo> _cachedDeviceInfos = [];
    private bool _hasDeviceInfoCache;
    // Endpoint notifications advance the topology generation; a cache read at the current
    // generation lets a recording start without enumerating endpoints (~40 ms per name read).
    private long _deviceTopologyGeneration;
    private long _deviceInfoCacheGeneration = -1;
    private volatile bool _deviceNotificationsStarted;
    private int _deviceChangeRefreshQueued;
    private string _lastKnownDeviceSignature = "";
    private bool _lastKnownHasDevices;
    private bool _lastKnownPreferredDeviceAvailable;
    private bool _lastKnownSnapshotInitialized;
    private bool _deviceLossReported;
    private const int TailDiagnosticChunkLimit = 8;
    private readonly Queue<AudioChunkTelemetry> _recentChunks = new();
    private DateTime? _lastSamplesAvailableUtc;
    private int _diagnosticDataAvailableCount;
    private long _recordingStartTimestamp;
    private long _recordingSequence;
    private long _activeRecordingSequence;
    private long _captureGeneration;
    private long _activeCaptureGeneration;
    private Guid? _activeRecoveryRecordingId;
    private bool _keepAfterLoss;
    // What a dictation recorded before its microphone went away, until the stop takes it. Kept apart from _sampleBuffer
    // because another microphone may already be open by then. Guarded by _bufferLock.
    private float[]? _keptSamples;

    /// <summary>
    /// Initializes a new instance of the AudioRecordingService class.
    /// </summary>
    public AudioRecordingService()
        : this(
            new WaveInAudioInputDeviceProvider(),
            new FallbackAudioInputCaptureFactory(
                new WasapiAudioInputCaptureFactory(),
                new WaveInAudioInputCaptureFactory()),
            FallbackDevicePollInterval,
            new WasapiAudioInputDeviceChangeNotifier(),
            recoveryStore: null)
    {
    }

    /// <summary>
    /// Initializes an audio recording service with durable dictation recovery.
    /// </summary>
    public AudioRecordingService(DictationRecoveryAudioStore recoveryStore)
        : this(
            new WaveInAudioInputDeviceProvider(),
            new FallbackAudioInputCaptureFactory(
                new WasapiAudioInputCaptureFactory(),
                new WaveInAudioInputCaptureFactory()),
            FallbackDevicePollInterval,
            new WasapiAudioInputDeviceChangeNotifier(),
            recoveryStore)
    {
    }

    internal AudioRecordingService(
        IAudioInputDeviceProvider deviceProvider,
        IAudioInputCaptureFactory captureFactory,
        TimeSpan devicePollInterval)
        : this(
            deviceProvider,
            captureFactory,
            devicePollInterval,
            deviceChangeNotifier: null,
            recoveryStore: null)
    {
    }

    internal AudioRecordingService(
        IAudioInputDeviceProvider deviceProvider,
        IAudioInputCaptureFactory captureFactory,
        TimeSpan devicePollInterval,
        IAudioInputDeviceChangeNotifier? deviceChangeNotifier,
        DictationRecoveryAudioStore? recoveryStore = null)
    {
        _deviceProvider = deviceProvider;
        _captureFactory = captureFactory;
        _devicePollInterval = devicePollInterval;
        _deviceChangeNotifier = deviceChangeNotifier;
        _recoveryStore = recoveryStore;
    }

    /// <summary>
    /// Raised when audio level changes.
    /// </summary>
    public event EventHandler<AudioLevelEventArgs>? AudioLevelChanged;
    /// <summary>
    /// Raised when preview level changes.
    /// </summary>
    public event EventHandler<AudioLevelEventArgs>? PreviewLevelChanged;
    /// <summary>
    /// Raised when samples available.
    /// </summary>
    public event EventHandler<SamplesAvailableEventArgs>? SamplesAvailable;
    /// <summary>
    /// Raised when the device list changes or a default-device migration changes the capture
    /// outcome, after the capture has reacted to the change.
    /// </summary>
    public event EventHandler? DevicesChanged;
    /// <summary>
    /// Raised when device lost.
    /// </summary>
    public event EventHandler? DeviceLost;
    /// <summary>
    /// Raised when device available.
    /// </summary>
    public event EventHandler? DeviceAvailable;

    /// <summary>
    /// Gets whether has device.
    /// </summary>
    public bool HasDevice => _deviceProvider.DeviceCount > 0;
    /// <summary>
    /// Gets an actionable message for the last failed prepare or start, or null after a success.
    /// </summary>
    public string? CaptureFailure => _lastCaptureFailure is { } error ? MicrophoneFailure.Describe(error) : null;
    /// <summary>The name of the microphone in use, when known.</summary>
    public string? ActiveDeviceName => _activeDeviceName;
    /// <summary>
    /// Gets the active device id.
    /// </summary>
    public string? ActiveDeviceId => _activeDeviceId;
    /// <summary>
    /// Gets or sets the whisper mode enabled value.
    /// </summary>
    public bool WhisperModeEnabled { get; set; }
    /// <summary>
    /// Gets or sets the normalization enabled value.
    /// </summary>
    public bool NormalizationEnabled { get; set; } = true;
    /// <summary>
    /// Gets whether recording is currently active.
    /// </summary>
    public bool IsRecording => _isRecording;
    /// <summary>
    /// Gets whether the microphone of a recording that keeps its samples went away. The recording stays active until
    /// the stop takes them.
    /// </summary>
    internal bool HasKeptRecording { get { lock (_bufferLock) return _keptSamples is not null; } }
    /// <summary>
    /// Gets the peak rms level.
    /// </summary>
    public float PeakRmsLevel => _peakRmsLevel;
    /// <summary>
    /// Gets the pre gain peak rms level.
    /// </summary>
    public float PreGainPeakRmsLevel => _preGainPeakRms;
    /// <summary>
    /// Gets the current rms level.
    /// </summary>
    public float CurrentRmsLevel => _currentRmsLevel;
    /// <summary>
    /// Gets whether has speech energy.
    /// </summary>
    public bool HasSpeechEnergy => _preGainPeakRms >= SpeechEnergyThreshold;
    /// <summary>
    /// Gets the recording duration.
    /// </summary>
    public TimeSpan RecordingDuration => _isRecording ? DateTime.UtcNow - _recordingStartTime : TimeSpan.Zero;
    internal int LimitRecoveryAfterStopDrain()
    {
        lock (_bufferLock)
        {
            var end = (_keptSamples?.Length ?? _sampleBuffer?.Count ?? 0) + (int)(SpeechDrainDuration.TotalSeconds * SampleRate);
            _recoveryLimit.StopAt(end);
            return end;
        }
    }

    /// <summary>
    /// Sets microphone device.
    /// </summary>
    public void SetMicrophoneDevice(int? deviceNumber)
    {
        var previousDeviceNumber = _configuredDeviceNumber;
        _configuredDeviceNumber = deviceNumber;

        if (deviceNumber is int explicitDeviceNumber)
        {
            var deviceName = TryGetDeviceName(explicitDeviceNumber);
            if (deviceName is not null
                && (previousDeviceNumber != explicitDeviceNumber || string.IsNullOrWhiteSpace(_configuredDeviceName)))
            {
                _configuredDeviceName = deviceName;
            }
        }
        else
        {
            _configuredDeviceName = null;
        }

        ApplyPreferredDeviceChange();
    }

    /// <summary>
    /// Sets preferred microphone devices in fallback order.
    /// </summary>
    public void SetMicrophonePriorityList(IReadOnlyList<MicrophonePriorityItem>? priorityList)
    {
        var normalized = NormalizeMicrophonePriorityList(priorityList ?? []);
        if (MicrophonePriorityListsEqual(_microphonePriorityList, normalized))
            return;

        _microphonePriorityList = normalized;
        ApplyPreferredDeviceChange();
        lock (_captureLifecycleLock)
            ForgetCaptureFailureUnlessTarget(ResolvePreferredDeviceSelection()?.Id);
    }

    private void RecordCaptureFailure(Exception error, string? deviceId)
    {
        // A failing endpoint may have changed without a notification; enumerate on the next start.
        MarkDeviceTopologyChanged();
        _lastCaptureFailure = error;
        _lastCaptureFailureDeviceId = deviceId;
    }

    // A failure describes the microphone it happened on; forget it once another one is targeted.
    private void ForgetCaptureFailureUnlessTarget(string? targetDeviceId)
    {
        if (!string.Equals(targetDeviceId, _lastCaptureFailureDeviceId, StringComparison.OrdinalIgnoreCase))
            _lastCaptureFailure = null;
    }

    /// <summary>
    /// When true, the capture client is closed after each recording and not prepared while idle.
    /// Remote Desktop microphone redirection keeps the client's microphone in use for as long as
    /// a prepared capture client exists, even while it is stopped (#524).
    /// </summary>
    public Func<bool> ReleaseCaptureBetweenRecordings { get; init; } = static () => false;

    /// <summary>
    /// Performs warm up.
    /// </summary>
    public bool WarmUp() => WarmUp(openCapture: !ReleaseCaptureBetweenRecordings() && !(_prerollEnabled && _prerollSuspended));

    private bool WarmUp(bool openCapture)
    {
        lock (_captureLifecycleLock)
        {
            AudioCaptureDiagnostics.Log(
                $"WarmUp enter warmed={_isWarmedUp} openCapture={openCapture} disposed={_disposed} deviceCount={SafeDeviceCount()} sync={SynchronizationContext.Current?.GetType().FullName ?? "<null>"}");
            if (_disposed) return false;
            if (_isWarmedUp && (_waveIn is not null || !openCapture))
            {
                TryArmPreroll();
                return true;
            }

            if (_deviceProvider.DeviceCount == 0)
            {
                AudioCaptureDiagnostics.Log("WarmUp no devices");
                System.Diagnostics.Debug.WriteLine("WarmUp: No audio input devices available.");
                // No microphone is left to fail, so an earlier failure no longer applies.
                _lastCaptureFailure = null;
                StartDevicePolling();
                return false;
            }

            var captureSelection = ResolvePreferredDeviceSelection();
            if (captureSelection is null)
            {
                AudioCaptureDiagnostics.Log("WarmUp no active device after resolve");
                // The failed microphone is no longer the target; the priority notice explains the state.
                _lastCaptureFailure = null;
                StartDevicePolling();
                return false;
            }

            _activeDeviceNumber = captureSelection.LastKnownDeviceNumber;
            if (!openCapture)
            {
                // Track the device for change handling; StartRecording opens the capture.
                SetActiveDeviceIdentity(captureSelection);
                ForgetCaptureFailureUnlessTarget(captureSelection.Id);
                _isWarmedUp = true;
                AudioCaptureDiagnostics.Log(
                    $"WarmUp deferred capture until recording active={captureSelection.LastKnownDeviceNumber}:{captureSelection.Name}");
                StartDevicePolling();
                return true;
            }

            try
            {
                AudioCaptureDiagnostics.Log(
                    $"WarmUp creating capture active={captureSelection.LastKnownDeviceNumber}:{captureSelection.Name} id={captureSelection.Id}");
                _waveIn = _captureFactory.Create(
                    captureSelection,
                    new WaveFormat(SampleRate, BitsPerSample, Channels),
                    bufferMilliseconds: 30);
                _waveIn.Prepare();
                _waveIn.DataAvailable += OnDataAvailable;
                _waveIn.RecordingStopped += OnRecordingStopped;

                SetActiveDeviceIdentity(captureSelection);
                _isWarmedUp = true;
                _lastCaptureFailure = null;
                _activeCaptureGeneration = ++_captureGeneration;
                TryArmPreroll();
                AudioCaptureDiagnostics.Log(
                    $"WarmUp prepared captureGeneration={_activeCaptureGeneration} reusable={_waveIn.CanRestartAfterStop} active={_activeDeviceNumber}:{_activeDeviceName ?? "<unknown>"} format={DescribeWaveFormat(_waveIn.WaveFormat)}");
            }
            catch (Exception ex) when (IsNonFatalAudioException(ex))
            {
                AudioCaptureDiagnostics.Log($"WarmUp failed {ex.GetType().Name}: {ex.Message}");
                RecordCaptureFailure(ex, captureSelection.Id);
                System.Diagnostics.Debug.WriteLine($"WarmUp failed: {ex.Message}");
                DisposeWaveIn(
                    stopRecording: false,
                    reason: "prepare failure",
                    classification: CaptureDisposalClassification.Failure);
            }

            StartDevicePolling();
            return _isWarmedUp;
        }
    }

    /// <summary>
    /// Returns available devices.
    /// </summary>
    public static IReadOnlyList<(int DeviceNumber, string Name)> GetAvailableDevices() =>
        GetAvailableDevices(new WaveInAudioInputDeviceProvider());

    /// <summary>
    /// Returns available input devices.
    /// </summary>
    public IReadOnlyList<(int DeviceNumber, string Name)> GetAvailableInputDevices() =>
        TryGetDeviceInfos()
            .Select(device => (device.DeviceNumber, device.Name))
            .ToList();

    /// <summary>
    /// Returns available input devices with stable ids when available.
    /// </summary>
    /// <param name="refresh">Whether to ask Windows again instead of trusting the last answer.</param>
    internal IReadOnlyList<AudioInputDeviceInfo> GetAvailableInputDeviceInfos(bool refresh = false) =>
        TryGetDeviceInfos(refresh);

    internal bool TryGetCachedAvailableInputDeviceInfos(
        out IReadOnlyList<AudioInputDeviceInfo> deviceInfos)
    {
        lock (_deviceInfoCacheLock)
        {
            deviceInfos = _cachedDeviceInfos;
            return _hasDeviceInfoCache;
        }
    }

    internal IReadOnlyList<AudioInputDeviceInfo> RefreshAvailableInputDeviceInfos() =>
        TryGetDeviceInfos(refresh: true);

    /// <summary>
    /// Returns the device the next recording would open, resolved like warm-up; null when none is available.
    /// </summary>
    internal AudioInputDeviceSelection? PreferredInputDevice
    {
        get { lock (_captureLifecycleLock) return ResolvePreferredDeviceSelection(); }
    }

    /// <summary>
    /// Starts recording.
    /// </summary>
    public void StartRecording()
    {
        StartRecording(enableRecovery: true);
    }

    /// <summary>
    /// Starts recording and optionally writes normalized chunks to durable recovery storage.
    /// </summary>
    /// <param name="enableRecovery">Whether chunks also go to durable recovery storage.</param>
    /// <param name="normalize">Whether the stop raises a quiet recording to the normalization peak; the recorder
    /// drains samples while it runs and normalizes its whole track itself.</param>
    /// <param name="keepAfterLoss">Whether the recording stays active with its samples when the microphone goes away, so
    /// that the stop still returns them. Without it <see cref="IsRecording"/> turns false at once, which is how the
    /// recorder and modules notice the loss.</param>
    public void StartRecording(bool enableRecovery, bool normalize = true, bool keepAfterLoss = false)
    {
        if (HasUnreleasedCapture) throw new InvalidOperationException("The previous audio capture could not be released. Retry stopping it before starting another recording.");
        var startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_captureLifecycleLock)
        {
            AudioCaptureDiagnostics.Log(
                $"StartRecording enter serviceRecording={_isRecording} warmed={_isWarmedUp} previewing={_isPreviewing} waveIn={_waveIn is not null}");
            if (_isRecording) return;
            lock (_bufferLock) _interruptedSamples = null;

            // The settings microphone preview uses its own WaveIn instance and can
            // block real capture while the settings window stays open on Dictation.
            // Always stop preview before entering recording mode.
            if (_previewWaveIn is not null)
                StopPreview();

            var verifyDevicesAfterStart = RefreshPreparedCaptureSelection();

            if ((!_isWarmedUp || _waveIn is null) && !WarmUp(openCapture: true))
            {
                AudioCaptureDiagnostics.Log("StartRecording warmup failed");
                return;
            }

            if (_waveIn is null)
            {
                AudioCaptureDiagnostics.Log("StartRecording no capture");
                return;
            }

            _sampleBuffer = new List<float>(SampleRate * 60); // Pre-alloc ~1 min
            _normalizeRecording = normalize;
            _keepAfterLoss = keepAfterLoss;
            _peakRmsLevel = 0;
            _preGainPeakRms = 0;
            _currentRmsLevel = 0;
            lock (_bufferLock)
            {
                _recoveryLimit.Reset();
                _recentChunks.Clear();
                _lastSamplesAvailableUtc = null;
                ResetStopDrain();
            }
            _recordingStartTime = DateTime.UtcNow;
            _recordingStartTimestamp = startTimestamp;
            _activeRecordingSequence = ++_recordingSequence;
            Interlocked.Exchange(ref _diagnosticDataAvailableCount, 0);

            try
            {
                _activeRecoveryRecordingId = enableRecovery
                    ? _recoveryStore?.BeginRecording()
                    : null;
                lock (_bufferLock)
                {
                    AppendPrerollToRecording();
                    _isRecording = true;
                }
                if (!_prerollArmed) _waveIn.StartRecording();
                _lastCaptureFailure = null;
                AudioCaptureDiagnostics.Log(
                    $"StartRecording active sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} isRecording={_isRecording} format={DescribeWaveFormat(_waveIn.WaveFormat)}");
                // Safety net for a missed endpoint notification: recheck the devices off the
                // capture path, so a stale microphone is replaced before the next recording.
                if (verifyDevicesAfterStart)
                    QueueDeviceChangeCheck();
            }
            catch (Exception ex) when (IsNonFatalAudioException(ex))
            {
                AudioCaptureDiagnostics.Log(
                    $"StartRecording failed sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} {ex.GetType().Name}: {ex.Message}");
                RecordCaptureFailure(ex, _activeDeviceId);
                System.Diagnostics.Debug.WriteLine($"StartRecording failed: {ex.Message}");
                DiscardActiveRecoveryRecording();
                ClearRecordingState();
                DisposeWaveIn(
                    reason: "start failure",
                    classification: CaptureDisposalClassification.Failure);
            }
        }
    }

    /// <summary>
    /// Returns current buffer.
    /// </summary>
    public float[]? GetCurrentBuffer() => GetCurrentBuffer(int.MaxValue);

    /// <summary>Copies only the newest samples for a bounded live preview; the recording remains complete.</summary>
    public float[]? GetCurrentBuffer(int maximumSamples)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSamples);
        if (!_isRecording || _sampleBuffer is null) return null;
        // The live preview calls this on the UI thread while the stop clears the buffer on a worker
        // thread, so the buffer is read once under the lock instead of trusting the check above.
        lock (_bufferLock)
        {
            if (_sampleBuffer is null) return null;
            var count = Math.Min(_sampleBuffer.Count, maximumSamples);
            var samples = new float[count];
            _sampleBuffer.CopyTo(_sampleBuffer.Count - count, samples, 0, count);
            return samples;
        }
    }

    /// <summary>
    /// Takes the samples recorded since the start or the previous call while recording continues; the stop then
    /// returns only what came after. A long recording drained this way does not grow in memory.
    /// </summary>
    public float[] TakeRecordedSamples() => TakeRecordedSamples(out _);

    /// <inheritdoc cref="TakeRecordedSamples()" />
    /// <param name="endedAt">When the last sample came in.</param>
    internal float[] TakeRecordedSamples(out DateTime endedAt)
    {
        lock (_bufferLock)
        {
            endedAt = _lastSamplesAvailableUtc ?? default;
            if (_interruptedSamples is { } interrupted)
            {
                _interruptedSamples = null;
                return interrupted;
            }
            if (_sampleBuffer is not { Count: > 0 } buffer) return [];
            var samples = buffer.ToArray();
            buffer.Clear();
            return samples;
        }
    }

    /// <summary>
    /// Stops recording.
    /// </summary>
    public float[]? StopRecording()
    {
        var samples = StopRecordingCore(out var recoveryRecordingId, out var preserveImmediately, out _);
        if (recoveryRecordingId is { } recordingId && _recoveryStore is not null)
        {
            if (preserveImmediately)
                RunRecoveryOperation(() => _recoveryStore.PreserveActiveRecordingAsync(recordingId));
            else
                RunRecoveryOperation(() => _recoveryStore.DiscardActiveRecordingAsync(recordingId));
        }

        return samples;
    }

    private float[]? StopRecordingCore(
        out Guid? recoveryRecordingId,
        out bool preserveImmediately,
        out bool microphoneLost)
    {
        lock (_captureLifecycleLock)
        {
            recoveryRecordingId = null;
            preserveImmediately = false;
            microphoneLost = HasKeptRecording;
            AudioCaptureDiagnostics.Log(
                $"StopRecording enter sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} serviceRecording={_isRecording} waveIn={_waveIn is not null} bufferCount={_sampleBuffer?.Count ?? -1} peak={_peakRmsLevel:F6} preGain={_preGainPeakRms:F6}");
            if (!_isRecording)
                return null;

            if (_waveIn is null && !microphoneLost)
            {
                AudioCaptureDiagnostics.Log("StopRecording no capture");
                recoveryRecordingId = TakeActiveRecoveryRecordingId();
                preserveImmediately = true;
                ClearRecordingState();
                return null;
            }

            _isRecording = false;
            recoveryRecordingId = TakeActiveRecoveryRecordingId();

            float[]? samples;
            lock (_bufferLock)
            {
                samples = _keptSamples ?? _sampleBuffer?.ToArray();
                _keptSamples = null;
                _sampleBuffer = null;
            }

            // The capture of this recording is gone; one that is open by now belongs to the next recording.
            if (microphoneLost)
                RearmPrerollAfterLoss();
            else if (CanArmPreroll)
            {
                // The same running stream supplies the next bounded prefix; no idle audio goes to disk.
                _prerollArmed = true;
                ClearPreroll();
            }
            else if (_waveIn!.CanRestartAfterStop && !ReleaseCaptureBetweenRecordings())
            {
                _prerollArmed = false;
                StopAndRetainWaveIn(_waveIn);
            }
            else if (_waveIn.CanRestartAfterStop)
                DisposeWaveIn(resetWarmUp: false, reason: "released between recordings");
            else
                DisposeWaveIn(
                    resetWarmUp: false,
                    reason: "fallback recreated",
                    classification: CaptureDisposalClassification.FallbackRecreated);

            if (samples is null || samples.Length == 0)
            {
                AudioCaptureDiagnostics.Log(
                    $"StopRecording returning empty sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration}");
                return null;
            }

            if (NormalizationEnabled && _normalizeRecording)
                NormalizeAudio(samples);

            AudioCaptureDiagnostics.Log(
                $"StopRecording returning sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} samples={samples.Length} duration={samples.Length / 16000.0:F3}");
            return samples;
        }
    }

    /// <summary>
    /// Stops recording asynchronously.
    /// </summary>
    public async Task<float[]?> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        var result = await StopRecordingWithRecoveryAsync(cancellationToken).ConfigureAwait(false);
        if (result.RecoveryLease is not null)
            await result.RecoveryLease.DiscardAsync().ConfigureAwait(false);
        return result.Samples;
    }

    /// <summary>
    /// Stops recording and returns a pending recovery lease with the captured samples.
    /// </summary>
    public async Task<AudioRecordingResult> StopRecordingWithRecoveryAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_isRecording)
            return new AudioRecordingResult(null, null);

        await DrainAfterStopRequestAsync(cancellationToken).ConfigureAwait(false);

        // The stop copies the whole recording, waits for the capture thread to exit (up to two
        // seconds for a stalled WASAPI capture) and normalizes the samples. On the UI thread that
        // stalled the keyboard hook living there, so it runs on a worker thread. That is safe:
        // neither capture has thread affinity (see WasapiAudioInputCapture.StopRecording and
        // WaveInAudioInputCapture), the capture's events are unsubscribed before it is stopped, and
        // the stop raises none of this service's events. The device-change path already stops and
        // disposes captures on pool threads.
        var (samples, recoveryRecordingId, preserveImmediately, microphoneLost) = await Task.Run(() =>
        {
            var stopped = StopRecordingCore(out var stoppedRecordingId, out var preserveStopped, out var lost);
            return (stopped, stoppedRecordingId, preserveStopped, lost);
        }).ConfigureAwait(false);
        RecoveryRecordingLease? lease = null;
        if (recoveryRecordingId is { } recordingId && _recoveryStore is not null)
        {
            try
            {
                if (preserveImmediately)
                    _ = await _recoveryStore.PreserveActiveRecordingAsync(recordingId).ConfigureAwait(false);
                else
                    lease = await _recoveryStore.FinalizeRecordingAsync(recordingId).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNonFatalAudioException(ex))
            {
                AudioCaptureDiagnostics.Log(
                    $"Recovery store stop operation failed {ex.GetType().Name}");
            }
        }

        return new AudioRecordingResult(samples, lease, microphoneLost);
    }

    internal AudioTailSnapshot CaptureTailSnapshot()
    {
        lock (_bufferLock)
        {
            return new AudioTailSnapshot(
                _lastSamplesAvailableUtc,
                [.. _recentChunks]);
        }
    }

    private void OnDataAvailable(object? sender, AudioInputDataAvailableEventArgs e)
    {
        var capture = _waveIn;
        if ((!_isRecording && !_prerollArmed) || capture is null || !ReferenceEquals(sender, capture))
            return;

        var decodedSamples = SystemAudioCaptureService.ConvertToTranscriptionSamples(
            e.Buffer,
            e.BytesRecorded,
            capture.WaveFormat);
        var sampleCount = decodedSamples.Length;
        lock (_bufferLock)
        {
            if (!ReferenceEquals(sender, _waveIn)) return;
            if (!_isRecording)
            {
                if (_prerollArmed) BufferPreroll(decodedSamples);
                return;
            }
        }
        var dataAvailableCount = Interlocked.Increment(ref _diagnosticDataAvailableCount);
        if (dataAvailableCount == 1)
        {
            var startLatency = System.Diagnostics.Stopwatch.GetElapsedTime(_recordingStartTimestamp);
            var startLatencyMilliseconds = startLatency.TotalMilliseconds.ToString(
                "F1",
                System.Globalization.CultureInfo.InvariantCulture);
            AudioCaptureDiagnostics.Log(
                $"FirstDataAvailable sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} startLatencyMs={startLatencyMilliseconds} bytes={e.BytesRecorded} decoded={sampleCount}");
        }
        if (dataAvailableCount <= 5 || dataAvailableCount % 50 == 0)
        {
            AudioCaptureDiagnostics.Log(
                $"DataAvailable accepted sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} count={dataAvailableCount} bytes={e.BytesRecorded} decoded={sampleCount} format={DescribeWaveFormat(capture.WaveFormat)} recording={_isRecording}");
        }
        if (sampleCount == 0) return;

        float agcGain = 1f;

        // Compute pre-gain RMS for speech energy detection (unaffected by AGC)
        float preGainSum = 0;
        for (var i = 0; i < sampleCount; i++)
        {
            var s = decodedSamples[i];
            preGainSum += s * s;
        }
        var preGainRms = MathF.Sqrt(preGainSum / sampleCount);
        if (preGainRms > _preGainPeakRms) _preGainPeakRms = preGainRms;

        if (WhisperModeEnabled)
        {
            if (preGainRms > 0.0001f)
                agcGain = Math.Clamp(AgcTargetRms / preGainRms, AgcMinGain, AgcMaxGain);
        }

        float peak = 0;
        float sumSquares = 0;
        var chunkBuffer = new float[sampleCount];

        for (var i = 0; i < sampleCount; i++)
        {
            var sample = decodedSamples[i];

            if (WhisperModeEnabled)
                sample = Math.Clamp(sample * agcGain, -1f, 1f);

            chunkBuffer[i] = sample;

            var abs = MathF.Abs(sample);
            if (abs > peak) peak = abs;
            sumSquares += sample * sample;
        }

        var rms = MathF.Sqrt(sumSquares / sampleCount);
        TaskCompletionSource? quietAfterStop;

        lock (_bufferLock)
        {
            if (_sampleBuffer is { } buffer && _activeRecoveryRecordingId is { } recoveryRecordingId)
            {
                var recovery = _recoveryLimit.Trim(buffer.Count, chunkBuffer);
                if (recovery.Length != 0) _recoveryStore?.AppendSamples(recoveryRecordingId, recovery);
            }
            _sampleBuffer?.AddRange(chunkBuffer);
            _lastSamplesAvailableUtc = DateTime.UtcNow;
            _recentChunks.Enqueue(new AudioChunkTelemetry(
                _lastSamplesAvailableUtc.Value,
                peak,
                rms,
                preGainRms,
                sampleCount));
            while (_recentChunks.Count > TailDiagnosticChunkLimit)
                _recentChunks.Dequeue();
            quietAfterStop = ObserveInputForStopDrain(decodedSamples);
        }

        _currentRmsLevel = rms;
        if (rms > _peakRmsLevel) _peakRmsLevel = rms;

        RaiseAudioLevelChanged(peak, rms);

        if (_sampleBuffer is not null)
            RaiseSamplesAvailable(chunkBuffer);
        // Only now, so that the stop finds the last samples in the recovery file and in the live stream as well.
        quietAfterStop?.TrySetResult();
    }

    private void OnRecordingStopped(object? sender, AudioInputRecordingStoppedEventArgs e)
    {
        lock (_captureLifecycleLock)
        {
            if (_waveIn is null || !ReferenceEquals(sender, _waveIn))
                return;

            var captureFailed = e.Exception is not null;
            var activeDeviceAvailable = IsActiveDeviceAvailable(GetDeviceSnapshot(refresh: true));
            AudioCaptureDiagnostics.Log(
                $"RecordingStopped unexpected sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} captureFailed={captureFailed} activeAvailable={activeDeviceAvailable} exception={e.Exception?.GetType().Name}:{e.Exception?.Message}");

            System.Diagnostics.Debug.WriteLine(captureFailed
                ? $"Audio input capture stopped unexpectedly: {e.Exception!.Message}"
                : "Audio input capture stopped unexpectedly without an exception.");

            var endedRecording = _isRecording;
            EndRecordingAfterLoss();
            DisposeWaveIn(
                stopRecording: false,
                reason: "unexpected stop",
                classification: CaptureDisposalClassification.Failure);
            StartDevicePolling();

            // A headset that changes its profile, a new format and sleep end the capture of a microphone that stays listed.
            // Whoever records has to know, or the recording would keep showing and other apps would stay lowered.
            if (endedRecording || (captureFailed && !activeDeviceAvailable))
                RaiseDeviceLost();
        }
    }

    private static void NormalizeAudio(float[] samples)
    {
        float peakAmplitude = 0;
        foreach (var s in samples)
        {
            var abs = MathF.Abs(s);
            if (abs > peakAmplitude) peakAmplitude = abs;
        }

        if (peakAmplitude < 0.01f) return;

        var gain = NormalizationTarget / peakAmplitude;
        if (gain <= 1.0f) return;

        for (var i = 0; i < samples.Length; i++)
            samples[i] = Math.Clamp(samples[i] * gain, -1f, 1f);
    }

    private int FindBestMicrophoneDevice()
    {
        var deviceCount = _deviceProvider.DeviceCount;
        var windowsDefault = FindWindowsDefaultDevice();
        if (windowsDefault >= 0)
            return windowsDefault;

        for (var i = 0; i < deviceCount; i++)
        {
            var name = TryGetDeviceName(i);
            if (name is not null
                && (name.Contains("Microphone", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Mikrofon", StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        for (var i = 0; i < deviceCount; i++)
        {
            var name = TryGetDeviceName(i);
            if (name is not null
                && !name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                && !name.Contains("Mix", StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return deviceCount > 0 ? 0 : -1;
    }

    private int ResolvePreferredDeviceNumber()
    {
        var priorityDeviceNumber = FindPriorityDeviceNumber();
        if (_microphonePriorityList.Count > 0)
            return priorityDeviceNumber;

        if (_configuredDeviceNumber is int configuredDeviceNumber)
        {
            var configuredDeviceName = TryGetDeviceInfo(configuredDeviceNumber)?.Name
                ?? TryGetDeviceName(configuredDeviceNumber);
            if (configuredDeviceName is not null
                && (string.IsNullOrWhiteSpace(_configuredDeviceName)
                    || string.Equals(configuredDeviceName, _configuredDeviceName, StringComparison.OrdinalIgnoreCase)))
            {
                _configuredDeviceName = configuredDeviceName;
                return configuredDeviceNumber;
            }

            var rememberedDeviceNumber = FindDeviceByName(_configuredDeviceName);
            if (rememberedDeviceNumber >= 0)
                return rememberedDeviceNumber;

            // A numeric WaveIn index is only a legacy hint, never durable device
            // identity. If its remembered name is gone, do not open whatever
            // endpoint now happens to occupy the old index.
            return -1;
        }

        return FindBestMicrophoneDevice();
    }

    private AudioInputDeviceSelection? ResolvePreferredDeviceSelection()
    {
        var deviceNumber = ResolvePreferredDeviceNumber();
        if (deviceNumber < 0)
            return null;

        var info = TryGetDeviceInfo(deviceNumber);
        if (info is not null)
            return new AudioInputDeviceSelection(info.Id, info.Name, info.DeviceNumber);

        var name = TryGetDeviceName(deviceNumber);
        return name is null
            ? null
            : new AudioInputDeviceSelection(
                StableDeviceIdFromName(name),
                name,
                deviceNumber);
    }

    private void ApplyPreferredDeviceChange()
    {
        lock (_captureLifecycleLock)
        {
            if (!_isWarmedUp)
                return;

            var newDevice = ResolvePreferredDeviceNumber();
            if (!ActiveDeviceMatches(newDevice))
            {
                DisposeWaveIn(reason: "device change");
                if (newDevice >= 0)
                    WarmUp();
            }
            else if (newDevice >= 0)
            {
                _activeDeviceNumber = newDevice;
                SetActiveDeviceIdentity(newDevice);
            }
        }
    }

    private int FindPriorityDeviceNumber()
    {
        if (_microphonePriorityList.Count == 0)
            return -1;

        var devices = GetDeviceSnapshot();
        foreach (var priorityItem in _microphonePriorityList)
        {
            var byId = devices.FirstOrDefault(device =>
                string.Equals(device.Id, priorityItem.Id, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
                return byId.DeviceNumber;

            var byName = devices.FirstOrDefault(device =>
                DeviceNamesMatch(device.Name, priorityItem.Name));
            if (byName is not null)
                return byName.DeviceNumber;
        }

        return -1;
    }

    // Automatic mode follows the Windows default capture endpoint. A provider that does not flag it in the
    // device list still reports its name, which is then matched against the enumerated devices.
    private int FindWindowsDefaultDevice() =>
        TryGetDeviceInfos().FirstOrDefault(info => info.IsDefault)?.DeviceNumber
        ?? FindDeviceByName(TryGetWindowsDefaultDeviceName());

    private string? TryGetWindowsDefaultDeviceName()
    {
        try
        {
            return _deviceProvider.GetDefaultCaptureDeviceName();
        }
        catch (Exception ex) when (IsNonFatalAudioException(ex))
        {
            AudioCaptureDiagnostics.Log($"Windows default device lookup failed {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private int FindDeviceByName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return -1;

        for (var i = 0; i < _deviceProvider.DeviceCount; i++)
        {
            var currentName = TryGetDeviceName(i);
            if (currentName is not null && DeviceNamesMatch(currentName, deviceName))
                return i;
        }

        return -1;
    }

    private string? TryGetDeviceName(int deviceNumber)
    {
        if (deviceNumber < 0 || deviceNumber >= _deviceProvider.DeviceCount)
            return null;

        try
        {
            return _deviceProvider.GetDeviceName(deviceNumber);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException or MmException)
        {
            return null;
        }
    }

    private AudioInputDeviceInfo? TryGetDeviceInfo(int deviceNumber)
    {
        if (deviceNumber < 0)
            return null;

        return TryGetDeviceInfos()
            .FirstOrDefault(device => device.DeviceNumber == deviceNumber);
    }

    private IReadOnlyList<AudioInputDeviceInfo> TryGetDeviceInfos(bool refresh = false)
    {
        lock (_deviceInfoCacheLock)
        {
            if (!refresh && _hasDeviceInfoCache)
                return _cachedDeviceInfos;

            var generation = Interlocked.Read(ref _deviceTopologyGeneration);
            try
            {
                _cachedDeviceInfos = [.. _deviceProvider.GetDeviceInfos()];
                _hasDeviceInfoCache = true;
                Volatile.Write(ref _deviceInfoCacheGeneration, generation);
            }
            catch (Exception ex) when (IsNonFatalAudioException(ex))
            {
                AudioCaptureDiagnostics.Log(
                    $"Device info refresh failed {ex.GetType().Name}: {ex.Message}");
            }

            return _cachedDeviceInfos;
        }
    }

    private void SetActiveDeviceIdentity(int deviceNumber)
    {
        var info = TryGetDeviceInfo(deviceNumber);
        _activeDeviceNumber = deviceNumber;
        _activeDeviceId = info?.Id;
        _activeDeviceName = info?.Name ?? TryGetDeviceName(deviceNumber);
    }

    private void SetActiveDeviceIdentity(AudioInputDeviceSelection selection)
    {
        _activeDeviceNumber = selection.LastKnownDeviceNumber;
        _activeDeviceId = selection.Id;
        _activeDeviceName = selection.Name;
    }

    private bool IsDeviceInfoCacheCurrent()
    {
        if (!_deviceNotificationsStarted)
            return false;

        lock (_deviceInfoCacheLock)
        {
            return _hasDeviceInfoCache
                && Volatile.Read(ref _deviceInfoCacheGeneration) == Interlocked.Read(ref _deviceTopologyGeneration);
        }
    }

    private void MarkDeviceTopologyChanged() =>
        Interlocked.Increment(ref _deviceTopologyGeneration);

    /// <summary>
    /// Validates the prepared capture before a recording starts. Returns true when the check
    /// used the cached endpoint list, so the caller verifies it in the background afterwards.
    /// </summary>
    private bool RefreshPreparedCaptureSelection()
    {
        if (!_isWarmedUp || _waveIn is null)
            return false;

        // Without a reported endpoint change since the last enumeration, the cached list is
        // current; enumerating again here delayed every recording start by ~200 ms.
        var cacheIsCurrent = IsDeviceInfoCacheCurrent();
        var snapshot = GetDeviceSnapshot(refresh: !cacheIsCurrent);
        if (IsActiveDeviceAvailable(snapshot) && IsActiveDevicePreferred())
            return cacheIsCurrent;

        AudioCaptureDiagnostics.Log(
            $"Prepared capture identity is stale active={_activeDeviceNumber}:{_activeDeviceName ?? "<unknown>"} id={_activeDeviceId ?? "<unknown>"}");
        DisposeWaveIn(reason: "stale prepared capture identity");
        return cacheIsCurrent;
    }

    private bool ActiveDeviceMatches(int deviceNumber)
    {
        if (deviceNumber < 0)
            return _activeDeviceNumber < 0;

        if (_activeDeviceNumber == deviceNumber)
        {
            var currentInfo = TryGetDeviceInfo(deviceNumber);
            return currentInfo is null
                || string.IsNullOrWhiteSpace(_activeDeviceId)
                || string.Equals(currentInfo.Id, _activeDeviceId, StringComparison.OrdinalIgnoreCase);
        }

        var newInfo = TryGetDeviceInfo(deviceNumber);
        return newInfo is not null
            && !string.IsNullOrWhiteSpace(_activeDeviceId)
            && string.Equals(newInfo.Id, _activeDeviceId, StringComparison.OrdinalIgnoreCase);
    }

    private void StartDevicePolling()
    {
        if (_disposed || _deviceNotificationsStarted || _devicePollTimer is not null)
            return;

        UpdateKnownDeviceSnapshot();

        if (_deviceChangeNotifier is not null)
        {
            _deviceChangeNotifier.DevicesChanged += OnDeviceChangeNotification;
            if (_deviceChangeNotifier.Start())
            {
                // A change between the last enumeration and registration raised no notification,
                // so the first recording must not trust the list cached before registration.
                MarkDeviceTopologyChanged();
                _deviceNotificationsStarted = true;
                return;
            }

            _deviceChangeNotifier.DevicesChanged -= OnDeviceChangeNotification;
        }

        if (_devicePollInterval == Timeout.InfiniteTimeSpan || _devicePollInterval <= TimeSpan.Zero)
            return;

        _devicePollTimer = new System.Timers.Timer(_devicePollInterval.TotalMilliseconds);
        _devicePollTimer.Elapsed += (_, _) => CheckForDeviceChanges();
        _devicePollTimer.AutoReset = true;
        _devicePollTimer.Start();
    }

    private void OnDeviceChangeNotification(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        MarkDeviceTopologyChanged();
        QueueDeviceChangeCheck();
    }

    private void QueueDeviceChangeCheck()
    {
        if (_disposed)
            return;

        var previousState = Interlocked.CompareExchange(
            ref _deviceChangeRefreshQueued,
            1,
            0);
        if (previousState == 0)
        {
            ThreadPool.QueueUserWorkItem(
                static state => ((AudioRecordingService)state!).ProcessDeviceChangeNotification(),
                this);
            return;
        }

        // State 2 records one follow-up pass. Additional endpoint callbacks
        // arriving before that pass completes are intentionally coalesced.
        Interlocked.CompareExchange(ref _deviceChangeRefreshQueued, 2, 1);
    }

    private void ProcessDeviceChangeNotification()
    {
        while (!_disposed)
        {
            Interlocked.Exchange(ref _deviceChangeRefreshQueued, 1);
            CheckForDeviceChanges();

            if (Interlocked.CompareExchange(
                    ref _deviceChangeRefreshQueued,
                    0,
                    1) == 1)
            {
                return;
            }
        }

        Interlocked.Exchange(ref _deviceChangeRefreshQueued, 0);
    }

    private void UpdateKnownDeviceSnapshot()
    {
        var snapshot = GetDeviceSnapshot();
        _lastKnownDeviceSignature = BuildDeviceSignature(snapshot);
        _lastKnownHasDevices = snapshot.Count > 0;
        _lastKnownPreferredDeviceAvailable = IsPreferredDeviceAvailable(snapshot);
        _lastKnownSnapshotInitialized = true;
    }

    internal void CheckForDeviceChanges()
    {
        var devicesChanged = false;
        try
        {
            CheckForDeviceChanges(ref devicesChanged);
        }
        finally
        {
            // Raised after the capture has been moved or retried, outside the lock, so listeners see its outcome.
            if (devicesChanged)
                RaiseDevicesChanged();
        }
    }

    private void RaiseDevicesChanged()
    {
        try
        {
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (IsNonFatalAudioException(ex))
        {
            AudioCaptureDiagnostics.Log($"DevicesChanged listener failed {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void CheckForDeviceChanges(ref bool devicesChanged)
    {
        lock (_deviceChangeCheckLock)
        {
            try
            {
                var snapshot = GetDeviceSnapshot(refresh: true);
                // Enumerating endpoints is slow, so it runs before the capture lock. Deciding under the lock
                // keeps a recording that started meanwhile, possibly on another microphone, from being
                // stopped because of the capture state it replaced.
                lock (_captureLifecycleLock)
                    ReactToDeviceSnapshot(snapshot, ref devicesChanged);
            }
            catch (Exception ex) when (IsNonFatalAudioException(ex))
            {
                AudioCaptureDiagnostics.Log($"Device change check failed {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private void ReactToDeviceSnapshot(IReadOnlyList<AudioInputDeviceSnapshot> snapshot, ref bool devicesChanged)
    {
        var signature = BuildDeviceSignature(snapshot);
        if (_lastKnownSnapshotInitialized && signature == _lastKnownDeviceSignature)
            devicesChanged = RecheckPreferredDeviceOnSameList(snapshot);
        else
            ReactToChangedDeviceList(snapshot, signature, ref devicesChanged);
    }

    // The same devices are present, yet Windows may have switched its default microphone, or an earlier switch
    // waited for a recording to finish. Reports a change only when the capture failure state moved, so a switch
    // that failed, or one that cleared an old failure, still reaches listeners.
    private bool RecheckPreferredDeviceOnSameList(IReadOnlyList<AudioInputDeviceSnapshot> snapshot)
    {
        var failureBeforeRecheck = _lastCaptureFailure;
        MoveCaptureToPreferredDevice(snapshot);
        return _lastCaptureFailure != failureBeforeRecheck;
    }

    private void ReactToChangedDeviceList(
        IReadOnlyList<AudioInputDeviceSnapshot> snapshot,
        string signature,
        ref bool devicesChanged)
    {
        var previousHadDevices = _lastKnownHasDevices;
        var previousPreferredDeviceAvailable = _lastKnownPreferredDeviceAvailable;
        var currentHasDevices = snapshot.Count > 0;
        var currentPreferredDeviceAvailable = IsPreferredDeviceAvailable(snapshot);

        _lastKnownDeviceSignature = signature;
        _lastKnownHasDevices = currentHasDevices;
        _lastKnownPreferredDeviceAvailable = currentPreferredDeviceAvailable;
        _lastKnownSnapshotInitialized = true;
        devicesChanged = true;

        if (!currentHasDevices)
        {
            if (_isWarmedUp || _waveIn is not null)
                HandleDeviceLost();
            return;
        }

        if (_isWarmedUp && !IsActiveDeviceAvailable(snapshot))
        {
            HandleDeviceLost();
            WarmUp();
            if (!previousHadDevices
                || (!previousPreferredDeviceAvailable && currentPreferredDeviceAvailable))
            {
                RaiseDeviceAvailableIfDeviceLossWasReported();
            }
            return;
        }

        if (!_isWarmedUp)
            WarmUp();
        else if (currentPreferredDeviceAvailable && !IsActiveDevicePreferred())
            MoveCaptureToPreferredDevice(snapshot);

        if (!previousHadDevices
            || (!previousPreferredDeviceAvailable && currentPreferredDeviceAvailable))
        {
            RaiseDeviceAvailableIfDeviceLossWasReported();
        }
    }

    // Reopens capture on the preferred microphone once it is present and not already in use. A running
    // recording keeps its microphone; a later device check performs the switch after it ends.
    private void MoveCaptureToPreferredDevice(IReadOnlyList<AudioInputDeviceSnapshot> snapshot)
    {
        lock (_captureLifecycleLock)
        {
            if (_isWarmedUp)
            {
                if (IsPreferredDeviceAvailable(snapshot) && !IsActiveDevicePreferred() && !_isRecording)
                    ReopenCaptureForDeviceChange();
            }
            else
            {
                RetryFailedCaptureOnNewTarget();
            }
        }
    }

    private void ReopenCaptureForDeviceChange()
    {
        DisposeWaveIn(reason: "device change");
        WarmUp();
    }

    // A failed prepare or start leaves the service unwarmed, so a new Windows default never
    // counts as a migration. Retry once the target moves off the failed microphone; the same
    // target is left for the next recording instead of being reopened on every check.
    private void RetryFailedCaptureOnNewTarget()
    {
        if (_lastCaptureFailure is null || _isRecording || _disposed)
            return;

        var target = ResolvePreferredDeviceSelection();
        if (target is null
            || string.Equals(target.Id, _lastCaptureFailureDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        AudioCaptureDiagnostics.Log(
            $"Retrying failed capture on new target {target.LastKnownDeviceNumber}:{target.Name} id={target.Id}");
        // In remote sessions this only tracks the new target, like any idle warm-up.
        WarmUp();
    }

    private void RaiseAudioLevelChanged(float peak, float rms) =>
        InvokeEventSafely(AudioLevelChanged, this, new AudioLevelEventArgs(peak, rms), nameof(AudioLevelChanged));

    private void RaiseSamplesAvailable(float[] samples) =>
        InvokeEventSafely(SamplesAvailable, this, new SamplesAvailableEventArgs(samples), nameof(SamplesAvailable));

    private void RaisePreviewLevelChanged(float peak, float rms) =>
        InvokeEventSafely(PreviewLevelChanged, this, new AudioLevelEventArgs(peak, rms), nameof(PreviewLevelChanged));

    private static void InvokeEventSafely<TEventArgs>(
        EventHandler<TEventArgs>? handler,
        object sender,
        TEventArgs args,
        string eventName)
    {
        if (handler is null)
            return;

        foreach (EventHandler<TEventArgs> subscriber in handler.GetInvocationList())
        {
            try
            {
                subscriber(sender, args);
            }
            catch (Exception ex) when (IsNonFatalAudioException(ex))
            {
                System.Diagnostics.Debug.WriteLine($"{eventName} subscriber failed: {ex.Message}");
                AudioCaptureDiagnostics.Log($"{eventName} subscriber failed {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static bool IsNonFatalAudioException(Exception ex) =>
        NonFatalExceptionFilter.IsNonFatal(ex);

    private int SafeDeviceCount()
    {
        try
        {
            return _deviceProvider.DeviceCount;
        }
        catch (Exception ex) when (IsNonFatalAudioException(ex))
        {
            AudioCaptureDiagnostics.Log($"Device count check failed {ex.GetType().Name}: {ex.Message}");
            return -1;
        }
    }

    internal static string DescribeWaveFormat(WaveFormat waveFormat) =>
        $"{waveFormat.Encoding}/{waveFormat.SampleRate}Hz/{waveFormat.BitsPerSample}bit/{waveFormat.Channels}ch";

    private void HandleDeviceLost()
    {
        lock (_captureLifecycleLock)
        {
            EndRecordingAfterLoss();
            DisposeWaveIn(
                reason: "device loss",
                classification: CaptureDisposalClassification.Failure);
            RaiseDeviceLost();
        }
    }

    private void RaiseDeviceLost()
    {
        _deviceLossReported = true;
        DeviceLost?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseDeviceAvailableIfDeviceLossWasReported()
    {
        if (!_deviceLossReported)
            return;

        _deviceLossReported = false;
        DeviceAvailable?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Recreates an idle prepared capture after display, power, or session topology changes.
    /// </summary>
    internal void RefreshAfterDisplayOrPowerChange()
    {
        MarkDeviceTopologyChanged();
        var recreatePreparedCapture = false;
        lock (_captureLifecycleLock)
        {
            if (_disposed)
                return;

            recreatePreparedCapture = !_isRecording;
            if (recreatePreparedCapture)
                DisposeWaveIn(reason: "display or power change");
        }

        CheckForDeviceChanges();
        if (recreatePreparedCapture)
            WarmUp();
    }

    private void EndRecordingAfterLoss()
    {
        if (!_isRecording || !_keepAfterLoss)
        {
            PreserveActiveRecoveryRecording();
            ClearRecordingState();
            return;
        }
        lock (_bufferLock)
        {
            // The next microphone can go away as well before the stop has taken the samples of the first one.
            _keptSamples ??= _sampleBuffer?.ToArray() ?? [];
            _sampleBuffer = null;
            // Nothing arrives any more that a stop could wait for.
            _quietAfterStopRequest?.TrySetResult();
        }
    }

    private void ClearRecordingState()
    {
        _isRecording = false;
        lock (_bufferLock)
        {
            // The recorder drains about once a second; what it had not taken yet when the microphone went away is still its audio.
            if (!_normalizeRecording && _sampleBuffer is { Count: > 0 } buffer) _interruptedSamples = buffer.ToArray();
            _sampleBuffer = null;
        }
    }

    private IReadOnlyList<AudioInputDeviceSnapshot> GetDeviceSnapshot(bool refresh = false)
    {
        var devices = new List<AudioInputDeviceSnapshot>();
        var deviceInfos = TryGetDeviceInfos(refresh);
        if (deviceInfos.Count > 0)
        {
            foreach (var info in deviceInfos)
            {
                devices.Add(new AudioInputDeviceSnapshot(
                    info.DeviceNumber,
                    info.Id,
                    info.Name,
                    info.IsDefault));
            }

            return devices;
        }

        for (var i = 0; i < _deviceProvider.DeviceCount; i++)
        {
            var name = TryGetDeviceName(i);
            if (name is not null)
                devices.Add(new AudioInputDeviceSnapshot(i, StableDeviceIdFromName(name), name, false));
        }

        return devices;
    }

    private static string BuildDeviceSignature(IReadOnlyList<AudioInputDeviceSnapshot> devices) =>
        string.Join('\n', devices.Select(device => $"{device.DeviceNumber}:{device.Id}:{device.Name}"));

    private bool IsPreferredDeviceAvailable(IReadOnlyList<AudioInputDeviceSnapshot> devices)
    {
        if (devices.Count == 0)
            return false;

        if (_microphonePriorityList.Count > 0)
        {
            if (_microphonePriorityList.Any(priorityItem =>
                    devices.Any(device =>
                        string.Equals(device.Id, priorityItem.Id, StringComparison.OrdinalIgnoreCase)
                        || DeviceNamesMatch(device.Name, priorityItem.Name))))
            {
                return true;
            }

            return false;
        }

        if (_configuredDeviceNumber is not int configuredDeviceNumber)
            return devices.Count > 0;

        if (!string.IsNullOrWhiteSpace(_configuredDeviceName)
            && devices.Any(device => DeviceNamesMatch(device.Name, _configuredDeviceName)))
        {
            return true;
        }

        return devices.Any(device => device.DeviceNumber == configuredDeviceNumber);
    }

    private bool IsActiveDeviceAvailable(IReadOnlyList<AudioInputDeviceSnapshot> devices)
    {
        if (_activeDeviceNumber < 0)
            return false;

        if (!string.IsNullOrWhiteSpace(_activeDeviceId))
        {
            // An endpoint keeps its ID when another microphone connects before it and shifts its index.
            var byId = devices.FirstOrDefault(device =>
                string.Equals(device.Id, _activeDeviceId, StringComparison.OrdinalIgnoreCase));
            if (byId is null)
                return false;

            _activeDeviceNumber = byId.DeviceNumber;
            return true;
        }

        var active = devices.FirstOrDefault(device => device.DeviceNumber == _activeDeviceNumber);
        if (active is null)
            return false;

        return string.IsNullOrWhiteSpace(_activeDeviceName)
            || DeviceNamesMatch(active.Name, _activeDeviceName);
    }

    private bool IsActiveDevicePreferred()
    {
        // A closed capture is never the preferred one. With no preferred microphone, or with it
        // already open, there is nothing to switch to.
        if (_activeDeviceNumber < 0) return false;
        var preferredDeviceNumber = ResolvePreferredDeviceNumber();
        if (preferredDeviceNumber < 0 || preferredDeviceNumber == _activeDeviceNumber)
            return true;

        var preferredInfo = TryGetDeviceInfo(preferredDeviceNumber);
        if (preferredInfo is not null && !string.IsNullOrWhiteSpace(_activeDeviceId))
            return string.Equals(preferredInfo.Id, _activeDeviceId, StringComparison.OrdinalIgnoreCase);

        var preferredName = preferredInfo?.Name ?? TryGetDeviceName(preferredDeviceNumber);
        return !string.IsNullOrWhiteSpace(preferredName)
            && !string.IsNullOrWhiteSpace(_activeDeviceName)
            && DeviceNamesMatch(preferredName, _activeDeviceName);
    }

    /// <summary>
    /// Starts preview.
    /// </summary>
    public void StartPreview(int? deviceNumber)
    {
        lock (_captureLifecycleLock)
        {
            StopPreview();
            _previewDiagnostics = null;
            if (_isRecording || _disposed) return;
            if (_prerollArmed) DisposeWaveIn(reason: "microphone test");
            if (_deviceProvider.DeviceCount == 0)
            {
                _previewDiagnostics = new(Loc.T("No microphone"), false);
                _previewDiagnostics.Stop(Loc.T("No microphone is connected. Connect a microphone and try again."));
                return;
            }

            // An explicitly chosen microphone wins while it still exists; otherwise test the preferred one.
            var deviceIndex = deviceNumber is { } requested && TryGetDeviceName(requested) is not null
                ? requested
                : ResolvePreferredDeviceNumber();
            if (deviceIndex < 0)
            {
                _previewDiagnostics = new(Loc.T("Preferred microphone unavailable"), false);
                _previewDiagnostics.Stop(Loc.T("No preferred microphone is connected. Reconnect one or change the priority list."));
                return;
            }

            var captureSelection = TryGetDeviceInfo(deviceIndex) is { } info
                ? new AudioInputDeviceSelection(info.Id, info.Name, info.DeviceNumber)
                : TryGetDeviceName(deviceIndex) is { } name
                    ? new AudioInputDeviceSelection(StableDeviceIdFromName(name), name, deviceIndex)
                    : null;
            if (captureSelection is null)
            {
                _previewDiagnostics = new(Loc.T("Microphone unavailable"), false);
                _previewDiagnostics.Stop(Loc.T("The selected microphone is no longer available. Refresh microphones and try again."));
                return;
            }

            try
            {
                _previewWaveIn = _captureFactory.Create(
                    captureSelection,
                    new WaveFormat(SampleRate, BitsPerSample, Channels),
                    bufferMilliseconds: 50);
                _previewWaveIn.DataAvailable += OnPreviewDataAvailable;
                _previewWaveIn.RecordingStopped += OnPreviewRecordingStopped;
                _previewWaveIn.Prepare();
                _previewDiagnostics = new(captureSelection.Name, _previewWaveIn.HasWindowsPacketFlags);
                _isPreviewing = true;
                _previewWaveIn.StartRecording();
                _previewDiagnostics.SetWindowsFlags(_previewWaveIn.HasWindowsPacketFlags);
                if (!_isPreviewing)
                    StopPreview();
            }
            catch (Exception ex) when (IsNonFatalAudioException(ex))
            {
                System.Diagnostics.Debug.WriteLine($"StartPreview failed: {ex.Message}");
                _previewDiagnostics ??= new(captureSelection.Name, false);
                _previewDiagnostics.Stop(MicrophoneFailure.Describe(ex));
                StopPreview();
            }
        }
    }

    /// <summary>
    /// Stops preview.
    /// </summary>
    public void StopPreview()
    {
        lock (_captureLifecycleLock)
        {
            var capture = _previewWaveIn;
            _previewWaveIn = null;
            _isPreviewing = false;
            _previewDiagnostics?.Stop();
            if (capture is not null)
            {
                capture.DataAvailable -= OnPreviewDataAvailable;
                capture.RecordingStopped -= OnPreviewRecordingStopped;
                StopRecordingForCleanup(capture);
                capture.Dispose();
                if (CanArmPreroll && !_isRecording) WarmUp();
            }
        }
    }

    private static void StopRecordingForCleanup(IAudioInputCapture waveIn)
    {
        try
        {
            waveIn.StopRecording();
        }
        catch (Exception ex) when (IsNonFatalAudioException(ex))
        {
            System.Diagnostics.Debug.WriteLine($"StopRecording during audio cleanup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Gets whether is previewing.
    /// </summary>
    public bool IsPreviewing => _isPreviewing;

    private void OnPreviewRecordingStopped(object? sender, AudioInputRecordingStoppedEventArgs e)
    {
        if (!ReferenceEquals(sender, _previewWaveIn)) return;
        _previewDiagnostics?.Stop(e.Exception is null ? null : MicrophoneFailure.Describe(e.Exception));
        _isPreviewing = false;
    }

    private void OnPreviewDataAvailable(object? sender, AudioInputDataAvailableEventArgs e)
    {
        var capture = _previewWaveIn;
        var diagnostics = _previewDiagnostics;
        if (capture is null || diagnostics is null || !ReferenceEquals(sender, capture) || e.BytesRecorded <= 0)
            return;

        var packets = e.PacketCounts ?? new AudioPacketCounts().Add(
            AudioPacketDiagnostics.Classify(e.Buffer.AsSpan(0, e.BytesRecorded), capture.WaveFormat));

        var samples = SystemAudioCaptureService.ConvertToTranscriptionSamples(
            e.Buffer,
            e.BytesRecorded,
            capture.WaveFormat);
        var sampleCount = samples.Length;
        if (sampleCount == 0)
        {
            diagnostics.Observe(packets, 0);
            return;
        }

        float peak = 0;
        float sumSquares = 0;
        for (var i = 0; i < sampleCount; i++)
        {
            var sample = samples[i];
            var abs = MathF.Abs(sample);
            if (abs > peak) peak = abs;
            sumSquares += sample * sample;
        }

        var rms = MathF.Sqrt(sumSquares / sampleCount);
        diagnostics.Observe(packets, peak);
        RaisePreviewLevelChanged(peak, rms);
    }

    private void StopAndRetainWaveIn(IAudioInputCapture waveIn)
    {
        waveIn.DataAvailable -= OnDataAvailable;
        waveIn.RecordingStopped -= OnRecordingStopped;

        try
        {
            waveIn.StopRecording();
            waveIn.DataAvailable += OnDataAvailable;
            waveIn.RecordingStopped += OnRecordingStopped;
            AudioCaptureDiagnostics.Log(
                $"Capture stopped and retained sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration}");
            AudioCaptureDiagnostics.Log(
                $"DisposeWaveIn release stopRecording=True resetWarmUp=False retained=True sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration}");
        }
        catch (Exception ex) when (IsNonFatalAudioException(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Capture disposed after failure sequence={_activeRecordingSequence} captureGeneration={_activeCaptureGeneration} reason=stop failure exception={ex.GetType().Name}:{ex.Message}");
            System.Diagnostics.Debug.WriteLine($"Reusable audio capture stop failed: {ex.Message}");
            if (ReferenceEquals(_waveIn, waveIn))
                _waveIn = null;
            try
            {
                waveIn.Dispose();
            }
            catch (Exception disposeException) when (IsNonFatalAudioException(disposeException))
            {
                _failedCaptureCleanup = waveIn;
                System.Diagnostics.Debug.WriteLine(
                    $"Reusable audio capture cleanup failed: {disposeException.Message}");
            }

            _isWarmedUp = false;
            _activeDeviceNumber = -1;
            _activeDeviceId = null;
            _activeDeviceName = null;
            StartDevicePolling();
        }
    }

    private Guid? TakeActiveRecoveryRecordingId()
    {
        var recordingId = _activeRecoveryRecordingId;
        _activeRecoveryRecordingId = null;
        return recordingId;
    }

    private void PreserveActiveRecoveryRecording()
    {
        if (TakeActiveRecoveryRecordingId() is { } recordingId && _recoveryStore is not null)
            RunRecoveryOperation(() => _recoveryStore.PreserveActiveRecordingAsync(recordingId));
    }

    private void DiscardActiveRecoveryRecording()
    {
        if (TakeActiveRecoveryRecordingId() is { } recordingId && _recoveryStore is not null)
            RunRecoveryOperation(() => _recoveryStore.DiscardActiveRecordingAsync(recordingId));
    }

    private static void RunRecoveryOperation(Func<Task> operation)
    {
        Task task;
        try
        {
            task = operation();
        }
        catch (Exception ex) when (IsNonFatalAudioException(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Recovery store operation failed {ex.GetType().Name}");
            return;
        }

        _ = ObserveRecoveryOperationAsync(task);
    }

    private static async Task ObserveRecoveryOperationAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNonFatalAudioException(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Recovery store operation failed {ex.GetType().Name}");
        }
    }

    private void DisposeWaveIn(
        bool stopRecording = true,
        bool resetWarmUp = true,
        string reason = "cleanup",
        CaptureDisposalClassification classification = CaptureDisposalClassification.Routine)
    {
        lock (_captureLifecycleLock)
        {
            _prerollArmed = false;
            ClearPreroll();
            if (_waveIn is not null)
            {
                var waveIn = _waveIn;
                _waveIn = null;
                AudioCaptureDiagnostics.Log(
                    $"DisposeWaveIn release stopRecording={stopRecording} resetWarmUp={resetWarmUp} reason={reason} captureGeneration={_activeCaptureGeneration}");
                waveIn.DataAvailable -= OnDataAvailable;
                waveIn.RecordingStopped -= OnRecordingStopped;
                if (stopRecording)
                {
                    StopRecordingForCleanup(waveIn);
                }
                try { waveIn.Dispose(); }
                catch (Exception ex) when (IsNonFatalAudioException(ex))
                {
                    // Retain failed fallback releases just like restartable captures; callers can keep their samples and retry cleanup.
                    _failedCaptureCleanup = waveIn;
                    System.Diagnostics.Debug.WriteLine($"Audio capture cleanup remains pending: {ex.Message}");
                }
                if (classification == CaptureDisposalClassification.Failure)
                {
                    AudioCaptureDiagnostics.Log(
                        $"Capture disposed after failure captureGeneration={_activeCaptureGeneration} reason={reason}");
                }
                else if (classification == CaptureDisposalClassification.FallbackRecreated)
                {
                    AudioCaptureDiagnostics.Log(
                        $"WaveIn fallback released; fallback recreated on next recording captureGeneration={_activeCaptureGeneration}");
                }
            }

            if (!resetWarmUp)
                return;

            _isWarmedUp = false;
            _activeDeviceNumber = -1;
            _activeDeviceId = null;
            _activeDeviceName = null;
        }
    }

    /// <summary>
    /// Releases resources held by the instance.
    /// </summary>
    public void Dispose()
    {
        lock (_captureLifecycleLock)
        {
            RetryFailedCaptureCleanup();
            if (!_disposed)
            {
                _disposed = true;
                _devicePollTimer?.Dispose();
                _devicePollTimer = null;
                if (_deviceChangeNotifier is not null)
                {
                    if (_deviceNotificationsStarted)
                        _deviceChangeNotifier.DevicesChanged -= OnDeviceChangeNotification;
                    _deviceChangeNotifier.Dispose();
                }
                _isRecording = false;
                // Nobody will take the samples of a lost microphone any more, so their recovery audio is what remains.
                if (HasKeptRecording) PreserveActiveRecoveryRecording();
                else DiscardActiveRecoveryRecording();
                StopPreview();
                DisposeWaveIn();
                RetryFailedCaptureCleanup();
            }
        }
    }

    private static IReadOnlyList<(int DeviceNumber, string Name)> GetAvailableDevices(IAudioInputDeviceProvider provider)
    {
        return GetAvailableDeviceInfos(provider)
            .Select(device => (device.DeviceNumber, device.Name))
            .ToList();
    }

    private static IReadOnlyList<AudioInputDeviceInfo> GetAvailableDeviceInfos(IAudioInputDeviceProvider provider)
    {
        return provider.GetDeviceInfos();
    }

    private static IReadOnlyList<MicrophonePriorityItem> NormalizeMicrophonePriorityList(
        IReadOnlyList<MicrophonePriorityItem> priorityList)
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<MicrophonePriorityItem>();
        foreach (var item in priorityList)
        {
            var id = item.Id.Trim();
            if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
                continue;

            var name = item.Name.Trim();
            normalized.Add(new MicrophonePriorityItem(
                id,
                string.IsNullOrWhiteSpace(name) ? id : name));
        }

        return normalized;
    }

    private static bool MicrophonePriorityListsEqual(
        IReadOnlyList<MicrophonePriorityItem> left,
        IReadOnlyList<MicrophonePriorityItem> right) =>
        left.Count == right.Count
        && left.Zip(right).All(pair =>
            string.Equals(pair.First.Id, pair.Second.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal));

    private static bool DeviceNamesMatch(string first, string second) =>
        WasapiAudioInputDeviceOrdering.DeviceNamesMatch(first, second);

    private static string StableDeviceIdFromName(string name) =>
        $"name:{WasapiAudioInputDeviceOrdering.NormalizeDeviceName(name).ToUpperInvariant()}";
}

/// <summary>
/// Represents audio level event args data.
/// </summary>
/// <param name="PeakLevel">Peak level supplied to the member.</param>
/// <param name="RmsLevel">Rms level supplied to the member.</param>
public sealed record AudioLevelEventArgs(float PeakLevel, float RmsLevel);

/// <summary>
/// Provides samples available event args behavior.
/// </summary>
public sealed class SamplesAvailableEventArgs(float[] samples) : EventArgs
{
    /// <summary>
    /// Gets the samples.
    /// </summary>
    public float[] Samples { get; } = samples;
}

/// <summary>
/// Represents audio tail snapshot data.
/// </summary>
/// <param name="LastSamplesAvailableUtc">Last samples available utc supplied to the member.</param>
/// <param name="RecentChunks">Recent chunks supplied to the member.</param>
public sealed record AudioTailSnapshot(
    DateTime? LastSamplesAvailableUtc,
    IReadOnlyList<AudioChunkTelemetry> RecentChunks);

/// <summary>
/// Represents audio chunk telemetry data.
/// </summary>
/// <param name="TimestampUtc">Timestamp utc supplied to the member.</param>
/// <param name="Peak">Peak supplied to the member.</param>
/// <param name="Rms">Rms supplied to the member.</param>
/// <param name="PreGainRms">Pre gain rms supplied to the member.</param>
/// <param name="SampleCount">Sample count supplied to the member.</param>
public sealed record AudioChunkTelemetry(
    DateTime TimestampUtc,
    float Peak,
    float Rms,
    float PreGainRms,
    int SampleCount);

internal sealed record AudioInputDeviceInfo(int DeviceNumber, string Id, string Name, bool IsDefault);

internal sealed record AudioInputDeviceSnapshot(int DeviceNumber, string Id, string Name, bool IsDefault);

internal sealed record AudioInputDeviceSelection(string Id, string Name, int LastKnownDeviceNumber);

internal interface IAudioInputDeviceProvider
{
    int DeviceCount { get; }
    string GetDeviceName(int deviceNumber);
    AudioInputDeviceInfo GetDeviceInfo(int deviceNumber);
    IReadOnlyList<AudioInputDeviceInfo> GetDeviceInfos();
    /// <summary>Friendly name of the Windows default capture endpoint; null if there is none or it cannot be read.</summary>
    string? GetDefaultCaptureDeviceName();
}

internal interface IAudioInputDeviceChangeNotifier : IDisposable
{
    event EventHandler? DevicesChanged;
    bool Start();
}

internal interface IAudioInputCaptureFactory
{
    IAudioInputCapture Create(
        AudioInputDeviceSelection selection,
        WaveFormat waveFormat,
        int bufferMilliseconds);
}

internal interface IAudioInputCapture : IDisposable
{
    event EventHandler<AudioInputDataAvailableEventArgs>? DataAvailable;
    event EventHandler<AudioInputRecordingStoppedEventArgs>? RecordingStopped;
    bool CanRestartAfterStop { get; }
    bool HasWindowsPacketFlags => false;
    WaveFormat WaveFormat { get; }
    void Prepare();
    void StartRecording();
    void StopRecording();
}

internal sealed class AudioInputDataAvailableEventArgs(byte[] buffer, int bytesRecorded, AudioPacketCounts? packetCounts = null) : EventArgs
{
    internal AudioPacketCounts? PacketCounts { get; } = packetCounts;
    /// <summary>
    /// Gets the buffer.
    /// </summary>
    public byte[] Buffer { get; } = buffer;
    /// <summary>
    /// Gets the bytes recorded.
    /// </summary>
    public int BytesRecorded { get; } = bytesRecorded;
}

internal sealed class AudioInputRecordingStoppedEventArgs(Exception? exception = null) : EventArgs
{
    /// <summary>
    /// Gets the exception.
    /// </summary>
    public Exception? Exception { get; } = exception;
}

internal sealed class WaveInAudioInputDeviceProvider : IAudioInputDeviceProvider
{
    /// <summary>
    /// Gets the device count.
    /// </summary>
    public int DeviceCount => WaveIn.DeviceCount;

    /// <summary>
    /// Returns device name.
    /// </summary>
    public string GetDeviceName(int deviceNumber) =>
        WaveIn.GetCapabilities(deviceNumber).ProductName;

    public AudioInputDeviceInfo GetDeviceInfo(int deviceNumber)
    {
        var devices = GetDeviceInfos();
        if (deviceNumber < 0 || deviceNumber >= devices.Count)
            throw new ArgumentOutOfRangeException(nameof(deviceNumber));

        return devices[deviceNumber];
    }

    public IReadOnlyList<AudioInputDeviceInfo> GetDeviceInfos()
    {
        var waveInNames = GetWaveInDeviceNames();
        var devices = WasapiAudioInputDeviceResolver.GetCaptureDevicesInWaveInOrder();
        try
        {
            var defaultDeviceId = WasapiAudioInputDeviceResolver.TryGetDefaultCaptureDeviceId();
            var defaultDeviceName = WasapiAudioInputDeviceResolver.DefaultCaptureDeviceName(devices, defaultDeviceId);
            var infos = new List<AudioInputDeviceInfo>(waveInNames.Count);

            for (var i = 0; i < waveInNames.Count; i++)
            {
                var waveInName = waveInNames[i];
                if (i < devices.Count)
                {
                    var (device, name) = devices[i];
                    infos.Add(new AudioInputDeviceInfo(
                        i,
                        StableWasapiDeviceId(device.ID, name),
                        name,
                        string.Equals(device.ID, defaultDeviceId, StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrWhiteSpace(defaultDeviceName)
                            && WasapiAudioInputDeviceOrdering.DeviceNamesMatch(name, defaultDeviceName))));
                    continue;
                }

                infos.Add(new AudioInputDeviceInfo(
                    i,
                    StableFallbackDeviceId(waveInName),
                    waveInName,
                    !string.IsNullOrWhiteSpace(defaultDeviceName)
                    && WasapiAudioInputDeviceOrdering.DeviceNamesMatch(waveInName, defaultDeviceName)));
            }

            return infos;
        }
        finally
        {
            WasapiAudioInputDeviceResolver.DisposeDevices(devices);
        }
    }

    /// <summary>Reads the Windows default capture endpoint name through WASAPI.</summary>
    public string? GetDefaultCaptureDeviceName() => WasapiAudioInputDeviceResolver.TryGetDefaultCaptureDeviceName();

    private static string StableWasapiDeviceId(string? id, string name) =>
        string.IsNullOrWhiteSpace(id) ? StableFallbackDeviceId(name) : id;

    private static string StableFallbackDeviceId(string name) =>
        $"name:{WasapiAudioInputDeviceOrdering.NormalizeDeviceName(name).ToUpperInvariant()}";

    private static IReadOnlyList<string> GetWaveInDeviceNames()
    {
        var count = WaveIn.DeviceCount;
        var names = new List<string>(count);
        for (var i = 0; i < count; i++)
            names.Add(WaveIn.GetCapabilities(i).ProductName);

        return names;
    }
}

internal sealed class WasapiAudioInputDeviceChangeNotifier : IAudioInputDeviceChangeNotifier
{
    private readonly object _captureEndpointIdsLock = new();
    private readonly HashSet<string> _captureEndpointIds = new(StringComparer.OrdinalIgnoreCase);
    private MMDeviceEnumerator? _enumerator;
    private MMDeviceNotificationClient? _notifications;

    public event EventHandler? DevicesChanged;

    public bool Start()
    {
        if (_enumerator is not null)
            return true;

        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            RefreshCaptureEndpointIds(enumerator);
            // Events arrive on the Core Audio notification thread, as before, rather than
            // being posted to whichever synchronization context happens to call Start.
            var notifications = enumerator.CreateNotificationClient(useSynchronizationContext: false);
            notifications.DeviceStateChanged += (_, e) => OnDeviceStateChanged(e.DeviceId);
            notifications.DeviceAdded += (_, e) => OnDeviceAdded(e.DeviceId);
            notifications.DeviceRemoved += (_, e) => OnDeviceRemoved(e.DeviceId);
            notifications.DefaultDeviceChanged += (_, e) => OnDefaultDeviceChanged(e.Flow, e.DeviceId);
            notifications.PropertyValueChanged += (_, e) => OnPropertyValueChanged(e.DeviceId, e.PropertyKey);

            _notifications = notifications;
            _enumerator = enumerator;
            return true;
        }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Audio endpoint notification registration failed {ex.GetType().Name}: {ex.Message}");
            ClearCaptureEndpointIds();
            enumerator?.Dispose();
            return false;
        }
    }

    private void OnDeviceStateChanged(string deviceId)
    {
        if (IsCaptureEndpoint(deviceId))
            RaiseDevicesChanged();
    }

    private void OnDeviceAdded(string deviceId)
    {
        if (IsCaptureEndpoint(deviceId))
            RaiseDevicesChanged();
    }

    private void OnDeviceRemoved(string deviceId)
    {
        if (ForgetCaptureEndpoint(deviceId))
            RaiseDevicesChanged();
    }

    private void OnDefaultDeviceChanged(DataFlow flow, string defaultDeviceId)
    {
        if (flow == DataFlow.Capture)
        {
            RememberCaptureEndpoint(defaultDeviceId);
            RaiseDevicesChanged();
        }
    }

    private void OnPropertyValueChanged(string deviceId, PropertyKey key)
    {
        if (IsRelevantCaptureProperty(key) && IsCaptureEndpoint(deviceId))
            RaiseDevicesChanged();
    }

    public void Dispose()
    {
        var enumerator = Interlocked.Exchange(ref _enumerator, null);
        if (enumerator is null)
            return;

        try
        {
            Interlocked.Exchange(ref _notifications, null)?.Dispose();
        }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Audio endpoint notification unregister failed {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            enumerator.Dispose();
            ClearCaptureEndpointIds();
        }
    }

    internal static bool IsRelevantCaptureProperty(PropertyKey key) =>
        key.Equals(PropertyKeys.PKEY_Device_FriendlyName)
        || key.Equals(PropertyKeys.PKEY_DeviceInterface_FriendlyName)
        || key.Equals(PropertyKeys.PKEY_Device_DeviceDesc)
        || key.Equals(PropertyKeys.PKEY_AudioEngine_DeviceFormat)
        || key.Equals(PropertyKeys.PKEY_AudioEngine_OEMFormat);

    private void RefreshCaptureEndpointIds(MMDeviceEnumerator enumerator)
    {
        var endpointIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.All);
        foreach (var device in endpoints)
        {
            using (device)
                endpointIds.Add(device.ID);
        }

        lock (_captureEndpointIdsLock)
        {
            _captureEndpointIds.Clear();
            _captureEndpointIds.UnionWith(endpointIds);
        }
    }

    private bool IsCaptureEndpoint(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        lock (_captureEndpointIdsLock)
        {
            if (_captureEndpointIds.Contains(deviceId))
                return true;
        }

        var enumerator = Volatile.Read(ref _enumerator);
        if (enumerator is null)
            return false;

        try
        {
            using var device = enumerator.GetDevice(deviceId);
            if (device.DataFlow != DataFlow.Capture)
                return false;

            RememberCaptureEndpoint(deviceId);
            return true;
        }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Audio endpoint classification failed {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void RememberCaptureEndpoint(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return;

        lock (_captureEndpointIdsLock)
            _captureEndpointIds.Add(deviceId);
    }

    private bool ForgetCaptureEndpoint(string deviceId)
    {
        lock (_captureEndpointIdsLock)
            return _captureEndpointIds.Remove(deviceId);
    }

    private void ClearCaptureEndpointIds()
    {
        lock (_captureEndpointIdsLock)
            _captureEndpointIds.Clear();
    }

    private void RaiseDevicesChanged() =>
        DevicesChanged?.Invoke(this, EventArgs.Empty);
}

internal sealed class WaveInAudioInputCaptureFactory : IAudioInputCaptureFactory
{
    public IAudioInputCapture Create(
        AudioInputDeviceSelection selection,
        WaveFormat waveFormat,
        int bufferMilliseconds)
    {
        var devices = new WaveInAudioInputDeviceProvider().GetDeviceInfos();
        var resolved = AudioInputDeviceSelectionResolver.Resolve(selection, devices)
            ?? throw new InvalidOperationException(
                $"Microphone '{selection.Name}' is no longer available for WaveIn capture.");
        AudioCaptureDiagnostics.Log(
            $"WaveIn capture resolved id={selection.Id} oldIndex={selection.LastKnownDeviceNumber} currentIndex={resolved.DeviceNumber} name={resolved.Name}");
        return new WaveInAudioInputCapture(resolved.DeviceNumber, waveFormat, bufferMilliseconds);
    }
}

// WaveIn opens the device with an event callback and reads it on its own thread, so unlike the
// window-callback WaveInWindow it has no thread affinity: StopRecording and Dispose may run on
// any thread (NAudio.WinMM 3.1: callbackEvent + RecordThread, no window handle). The only thread
// it remembers is the synchronization context captured at construction, used solely to post
// RecordingStopped, which the service unsubscribes before it stops the capture.
internal sealed class WaveInAudioInputCapture : IAudioInputCapture
{
    private readonly WaveIn _waveIn;

    /// <summary>
    /// Performs wave in audio input capture.
    /// </summary>
    public WaveInAudioInputCapture(int deviceNumber, WaveFormat waveFormat, int bufferMilliseconds)
    {
        _waveIn = new WaveIn
        {
            DeviceNumber = deviceNumber,
            WaveFormat = waveFormat,
            BufferMilliseconds = bufferMilliseconds
        };

        _waveIn.DataAvailable += OnDataAvailable;
        _waveIn.RecordingStopped += OnRecordingStopped;
    }

    /// <summary>
    /// Raised when data available.
    /// </summary>
    public event EventHandler<AudioInputDataAvailableEventArgs>? DataAvailable;
    /// <summary>
    /// Raised when recording stopped.
    /// </summary>
    public event EventHandler<AudioInputRecordingStoppedEventArgs>? RecordingStopped;

    public bool CanRestartAfterStop => false;

    public WaveFormat WaveFormat => _waveIn.WaveFormat;

    public void Prepare()
    {
    }

    /// <summary>
    /// Starts recording.
    /// </summary>
    public void StartRecording() => _waveIn.StartRecording();

    /// <summary>
    /// Stops recording.
    /// </summary>
    public void StopRecording() => _waveIn.StopRecording();

    /// <summary>
    /// Releases resources held by the instance.
    /// </summary>
    public void Dispose()
    {
        _waveIn.DataAvailable -= OnDataAvailable;
        _waveIn.RecordingStopped -= OnRecordingStopped;
        _waveIn.Dispose();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e) =>
        DataAvailable?.Invoke(this, new AudioInputDataAvailableEventArgs(e.Buffer, e.BytesRecorded));

    private void OnRecordingStopped(object? sender, StoppedEventArgs e) =>
        RecordingStopped?.Invoke(this, new AudioInputRecordingStoppedEventArgs(e.Exception));
}

internal sealed class WasapiAudioInputDeviceProvider : IAudioInputDeviceProvider
{
    public int DeviceCount
    {
        get
        {
            using var enumerator = new MMDeviceEnumerator();
            using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            return endpoints.Count;
        }
    }

    public string GetDeviceName(int deviceNumber)
    {
        var devices = WasapiAudioInputDeviceResolver.GetCaptureDevicesInWaveInOrder();
        try
        {
            if (deviceNumber < 0 || deviceNumber >= devices.Count)
                throw new ArgumentOutOfRangeException(nameof(deviceNumber));

            return devices[deviceNumber].Name;
        }
        finally
        {
            WasapiAudioInputDeviceResolver.DisposeDevices(devices);
        }
    }

    public AudioInputDeviceInfo GetDeviceInfo(int deviceNumber)
    {
        var devices = GetDeviceInfos();
        if (deviceNumber < 0 || deviceNumber >= devices.Count)
            throw new ArgumentOutOfRangeException(nameof(deviceNumber));

        return devices[deviceNumber];
    }

    public IReadOnlyList<AudioInputDeviceInfo> GetDeviceInfos()
    {
        var devices = WasapiAudioInputDeviceResolver.GetCaptureDevicesInWaveInOrder();
        try
        {
            var defaultDeviceId = WasapiAudioInputDeviceResolver.TryGetDefaultCaptureDeviceId();
            return devices
                .Select((endpoint, index) => new AudioInputDeviceInfo(
                    index,
                    string.IsNullOrWhiteSpace(endpoint.Device.ID)
                        ? $"name:{WasapiAudioInputDeviceOrdering.NormalizeDeviceName(endpoint.Name).ToUpperInvariant()}"
                        : endpoint.Device.ID,
                    endpoint.Name,
                    string.Equals(endpoint.Device.ID, defaultDeviceId, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
        finally
        {
            WasapiAudioInputDeviceResolver.DisposeDevices(devices);
        }
    }

    public string? GetDefaultCaptureDeviceName() => WasapiAudioInputDeviceResolver.TryGetDefaultCaptureDeviceName();
}

internal sealed class WasapiAudioInputCaptureFactory : IAudioInputCaptureFactory
{
    public IAudioInputCapture Create(
        AudioInputDeviceSelection selection,
        WaveFormat waveFormat,
        int bufferMilliseconds)
    {
        var devices = WasapiAudioInputDeviceResolver.GetCaptureDevicesInWaveInOrder();
        try
        {
            var currentDevices = devices
                .Select((endpoint, index) => new AudioInputDeviceInfo(
                    index,
                    string.IsNullOrWhiteSpace(endpoint.Device.ID)
                        ? $"name:{WasapiAudioInputDeviceOrdering.NormalizeDeviceName(endpoint.Name).ToUpperInvariant()}"
                        : endpoint.Device.ID,
                    endpoint.Name,
                    false))
                .ToList();
            var resolved = AudioInputDeviceSelectionResolver.Resolve(selection, currentDevices)
                ?? throw new InvalidOperationException(
                    $"Microphone '{selection.Name}' is no longer available for WASAPI capture.");

            var selectedDevice = devices[resolved.DeviceNumber].Device;
            devices.RemoveAt(resolved.DeviceNumber);
            AudioCaptureDiagnostics.Log(
                $"WASAPI capture resolved id={selection.Id} oldIndex={selection.LastKnownDeviceNumber} currentIndex={resolved.DeviceNumber} name={resolved.Name}");
            return new WasapiAudioInputCapture(selectedDevice, bufferMilliseconds);
        }
        finally
        {
            WasapiAudioInputDeviceResolver.DisposeDevices(devices);
        }
    }
}

internal sealed class FallbackAudioInputCaptureFactory(
    IAudioInputCaptureFactory primaryFactory,
    IAudioInputCaptureFactory fallbackFactory) : IAudioInputCaptureFactory
{
    public IAudioInputCapture Create(
        AudioInputDeviceSelection selection,
        WaveFormat waveFormat,
        int bufferMilliseconds) =>
        new FallbackAudioInputCapture(
            primaryFactory,
            fallbackFactory,
            selection,
            waveFormat,
            bufferMilliseconds);
}

internal sealed class FallbackAudioInputCapture : IAudioInputCapture
{
    private readonly IAudioInputCaptureFactory _fallbackFactory;
    private readonly AudioInputDeviceSelection _selection;
    private readonly WaveFormat _requestedWaveFormat;
    private readonly int _bufferMilliseconds;
    private IAudioInputCapture? _capture;
    private bool _usingFallback;
    private bool _disposed;

    public FallbackAudioInputCapture(
        IAudioInputCaptureFactory primaryFactory,
        IAudioInputCaptureFactory fallbackFactory,
        AudioInputDeviceSelection selection,
        WaveFormat waveFormat,
        int bufferMilliseconds)
    {
        _fallbackFactory = fallbackFactory;
        _selection = selection;
        _requestedWaveFormat = waveFormat;
        _bufferMilliseconds = bufferMilliseconds;

        try
        {
            _capture = primaryFactory.Create(selection, waveFormat, bufferMilliseconds);
        }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Primary microphone capture creation failed; using fallback {ex.GetType().Name}: {ex.Message}");
            _usingFallback = true;
            Fallback(ex, () => _capture = fallbackFactory.Create(selection, waveFormat, bufferMilliseconds));
        }

        AttachCapture();
    }

    // The WASAPI error names the cause (privacy block, exclusive use); a failing WaveIn fallback does not.
    private static void Fallback(Exception primary, Action fallback)
    {
        try { fallback(); }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log($"Microphone fallback failed too {ex.GetType().Name}: {ex.Message}");
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(primary);
        }
    }

    public event EventHandler<AudioInputDataAvailableEventArgs>? DataAvailable;
    public event EventHandler<AudioInputRecordingStoppedEventArgs>? RecordingStopped;

    public bool CanRestartAfterStop => _capture?.CanRestartAfterStop ?? false;
    public bool HasWindowsPacketFlags => _capture?.HasWindowsPacketFlags ?? false;

    public WaveFormat WaveFormat =>
        _capture?.WaveFormat ?? throw new ObjectDisposedException(nameof(FallbackAudioInputCapture));

    public void Prepare()
    {
        ThrowIfDisposed();

        try
        {
            _capture!.Prepare();
        }
        catch (Exception ex) when (!_usingFallback && NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Primary microphone capture prepare failed; using fallback {ex.GetType().Name}: {ex.Message}");
            Fallback(ex, () => { SwitchToFallback(); _capture!.Prepare(); });
        }
    }

    public void StartRecording()
    {
        ThrowIfDisposed();

        try
        {
            _capture!.StartRecording();
        }
        catch (Exception ex) when (!_usingFallback && NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Primary microphone capture start failed; using fallback {ex.GetType().Name}: {ex.Message}");
            Fallback(ex, () => { SwitchToFallback(); _capture!.StartRecording(); });
        }
    }

    public void StopRecording()
    {
        ThrowIfDisposed();
        _capture!.StopRecording();
    }

    public void Dispose()
    {
        _disposed = true;
        var capture = _capture;
        if (capture is null)
            return;

        DetachCapture(capture);
        capture.Dispose();
        // Keep failed native releases reachable for the service's cleanup retry.
        _capture = null;
    }

    private void SwitchToFallback()
    {
        var primaryCapture = _capture!;
        _capture = null;
        DetachCapture(primaryCapture);
        try
        {
            primaryCapture.Dispose();
        }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log(
                $"Primary microphone capture cleanup failed {ex.GetType().Name}: {ex.Message}");
        }

        _usingFallback = true;
        try
        {
            _capture = _fallbackFactory.Create(
                _selection,
                _requestedWaveFormat,
                _bufferMilliseconds);
            AttachCapture();
            AudioCaptureDiagnostics.Log(
                $"WaveIn fallback recreated id={_selection.Id} oldIndex={_selection.LastKnownDeviceNumber} bufferMs={_bufferMilliseconds}");
        }
        catch
        {
            var failedCapture = _capture;
            _capture = null;
            _disposed = true;
            if (failedCapture is not null)
            {
                try
                {
                    DetachCapture(failedCapture);
                    failedCapture.Dispose();
                }
                catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
                {
                    AudioCaptureDiagnostics.Log(
                        $"Fallback microphone capture cleanup failed {ex.GetType().Name}: {ex.Message}");
                }
            }

            throw;
        }
    }

    private void AttachCapture()
    {
        _capture!.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
    }

    private void DetachCapture(IAudioInputCapture capture)
    {
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
    }

    private void OnDataAvailable(object? sender, AudioInputDataAvailableEventArgs e) =>
        DataAvailable?.Invoke(this, e);

    private void OnRecordingStopped(object? sender, AudioInputRecordingStoppedEventArgs e) =>
        RecordingStopped?.Invoke(this, e);

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(FallbackAudioInputCapture));
    }
}

internal readonly record struct CaptureEndpoint(MMDevice Device, string Name);

internal static class WasapiAudioInputDeviceResolver
{
    public static string? TryGetDefaultCaptureDeviceName() =>
        ReadDefaultCaptureEndpoint(endpoint => endpoint.FriendlyName, "Default capture endpoint lookup failed");

    public static string? TryGetDefaultCaptureDeviceId() =>
        ReadDefaultCaptureEndpoint(endpoint => endpoint.ID, "Default capture endpoint id lookup failed");

    // Windows keeps one default capture endpoint per role; TypeWhisper follows the console role.
    private static string? ReadDefaultCaptureEndpoint(Func<MMDevice, string> read, string failureLogPrefix)
    {
        const DataFlow flow = DataFlow.Capture;
        const Role role = Role.Console;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(flow, role))
                return null;
            using var endpoint = enumerator.GetDefaultAudioEndpoint(flow, role);
            return read(endpoint);
        }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex))
        {
            AudioCaptureDiagnostics.Log($"{failureLogPrefix} {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Returns active capture endpoints in WaveIn order with their friendly names. Each name read
    /// opens the endpoint's property store (~40 ms), so callers use these names instead of
    /// reading <see cref="MMDevice.FriendlyName"/> again.
    /// </summary>
    public static List<CaptureEndpoint> GetCaptureDevicesInWaveInOrder()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        var devices = endpoints
            .Select(device => new CaptureEndpoint(device, device.FriendlyName))
            .ToList();
        var order = WasapiAudioInputDeviceOrdering.BuildWaveInCompatibleOrder(
            devices.Select(endpoint => endpoint.Name).ToArray(),
            GetWaveInDeviceNames());

        return order.Select(index => devices[index]).ToList();
    }

    /// <summary>
    /// Takes the default endpoint's name from the enumerated list and only opens the default
    /// endpoint itself when it is not part of that list.
    /// </summary>
    public static string? DefaultCaptureDeviceName(IReadOnlyList<CaptureEndpoint> devices, string? defaultDeviceId)
    {
        if (!string.IsNullOrWhiteSpace(defaultDeviceId))
        {
            foreach (var endpoint in devices)
            {
                if (string.Equals(endpoint.Device.ID, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
                    return endpoint.Name;
            }
        }

        return TryGetDefaultCaptureDeviceName();
    }

    public static void DisposeDevices(IEnumerable<CaptureEndpoint> devices)
    {
        foreach (var endpoint in devices)
            endpoint.Device.Dispose();
    }

    private static string[] GetWaveInDeviceNames()
    {
        var count = WaveIn.DeviceCount;
        var names = new string[count];
        for (var i = 0; i < count; i++)
            names[i] = WaveIn.GetCapabilities(i).ProductName;

        return names;
    }
}

internal static class WasapiAudioInputDeviceOrdering
{
    private static readonly Regex WindowsOrdinalPrefix = new(
        @"(?<=\()\s*\d+\s*-\s*",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<int> BuildWaveInCompatibleOrder(
        IReadOnlyList<string> wasapiDeviceNames,
        IReadOnlyList<string> waveInDeviceNames)
    {
        var remainingIndexes = Enumerable.Range(0, wasapiDeviceNames.Count).ToList();
        var orderedIndexes = new List<int>(wasapiDeviceNames.Count);

        foreach (var remainingIndex in waveInDeviceNames.Select(waveInDeviceName =>
                     remainingIndexes.FindIndex(index =>
                         DeviceNamesMatch(wasapiDeviceNames[index], waveInDeviceName)))
                     .Where(remainingIndex => remainingIndex >= 0))
        {
            orderedIndexes.Add(remainingIndexes[remainingIndex]);
            remainingIndexes.RemoveAt(remainingIndex);
        }

        orderedIndexes.AddRange(remainingIndexes);
        return orderedIndexes;
    }

    internal static bool DeviceNamesMatch(string wasapiName, string waveInName)
    {
        var normalizedWasapiName = NormalizeDeviceName(wasapiName);
        var normalizedWaveInName = NormalizeDeviceName(waveInName);
        if (string.Equals(normalizedWasapiName, normalizedWaveInName, StringComparison.OrdinalIgnoreCase))
            return true;

        return normalizedWasapiName.StartsWith(normalizedWaveInName, StringComparison.OrdinalIgnoreCase)
            || normalizedWaveInName.StartsWith(normalizedWasapiName, StringComparison.OrdinalIgnoreCase);
    }

    internal static string NormalizeDeviceName(string name)
    {
        var withoutOrdinal = WindowsOrdinalPrefix.Replace(name.Trim(), "");
        return string.Join(
            ' ',
            withoutOrdinal.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }
}

internal static class AudioInputDeviceSelectionResolver
{
    public static AudioInputDeviceInfo? Resolve(
        AudioInputDeviceSelection selection,
        IReadOnlyList<AudioInputDeviceInfo> currentDevices)
    {
        var byId = currentDevices.FirstOrDefault(device =>
            string.Equals(device.Id, selection.Id, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
            return byId;

        return currentDevices.FirstOrDefault(device =>
            WasapiAudioInputDeviceOrdering.DeviceNamesMatch(device.Name, selection.Name));
    }
}
