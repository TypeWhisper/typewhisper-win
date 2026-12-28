using System.Buffers.Binary;
using System.Diagnostics;
using NAudio;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using TypeWhisper.Core;

namespace TypeWhisper.WinUI.Platform;

/// <summary>
/// Captures system audio output (what you hear) via WASAPI Loopback.
/// Can mix with microphone input for combined capture.
/// </summary>
public sealed class SystemAudioCaptureService : IDisposable
{
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly ISystemAudioLoopbackCaptureFactory _captureFactory;
    private ISystemAudioLoopbackCapture? _capture;
    // Replaced captures whose release failed; every later reconnect, stop and dispose tries again.
    private readonly List<ISystemAudioLoopbackCapture> _unreleased = [];
    private readonly List<float> _samples = [];
    private readonly object _lock = new();
    private volatile bool _isRecording;
    // The device ended the capture; the timeline goes on with silence until Reconnect or StopCapture.
    private volatile bool _interrupted;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<SystemAudioCaptureService, bool> Opened = new();
    private string? _deviceId;
    // What the running capture was opened for: the chosen device, or null for the default output.
    private string? _openedFor;
    private float _peakRmsLevel;
    private readonly Func<TimeSpan> _clock;
    private TimeSpan _startedAt;
    private TimeSpan _timelineOffset;
    private int? _stopSample;
    private TimeSpan? _lastPacketAt;
    private int _burstBase;
    private int _burstStart;
    private int _burstEnd;
    private int _published;
    // Positions above are absolute on the source's timeline; _samples starts at _taken after TakeFinalSamples.
    private int _taken;
    // The recorder's limit (RecorderSpool.MaximumSamples): five hours.
    private const int MaximumSamples = 16000 * 60 * 60 * 5;
    // NAudio drains every packet of a wake-up back to back; wake-ups are tens of milliseconds apart.
    private static readonly TimeSpan BurstWindow = TimeSpan.FromMilliseconds(5);
    // Far longer than any burst of buffered loopback packets, which spans tens of milliseconds.
    internal static readonly TimeSpan IdleWindow = TimeSpan.FromSeconds(2);
    // Two wake-ups of a capture. One that says nothing until then hears nothing, because nothing plays there.
    private static readonly TimeSpan FirstPackets = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Initializes a new instance of the SystemAudioCaptureService class.
    /// </summary>
    public SystemAudioCaptureService()
        : this(new WasapiLoopbackCaptureFactory())
    {
    }

    internal SystemAudioCaptureService(ISystemAudioLoopbackCaptureFactory captureFactory, Func<TimeSpan>? clock = null)
    {
        _captureFactory = captureFactory;
        _clock = clock ?? (() => Stopwatch.GetElapsedTime(0));
    }

    /// <summary>
    /// Gets whether recording is currently active.
    /// </summary>
    public bool IsRecording => _isRecording;
    /// <summary>Whether what an output plays ends up in a recording right now.</summary>
    internal static bool Records(string deviceId) =>
        Opened.Keys.Any(service => service._isRecording && service._capture?.DeviceId == deviceId);
    /// <summary>Whether there is a capture that <see cref="Reconnect"/> can go on with, also one whose release failed. Replaced
    /// captures that could not be released yet do not count.</summary>
    public bool HasCaptureResources => _capture is not null;
    /// <summary>Whether the device ended a running capture, for example because it was unplugged.</summary>
    public bool IsInterrupted => _interrupted;
    /// <summary>The name of the captured device, when known.</summary>
    public string? DeviceName => _capture?.DeviceName;
    /// <summary>Whether the default output takes the place of the chosen device while that is not connected.</summary>
    public bool FallsBack { get; init; }
    /// <summary>Whether the default output is captured in place of the chosen device.</summary>
    public bool UsesFallback => _capture is not null && _openedFor is null && _deviceId is not null;
    /// <summary>The ID of the output Windows uses, or null when there is none.</summary>
    public string? DefaultDeviceId => _captureFactory.GetDefaultDeviceId();
    /// <summary>
    /// Whether a running capture listens to another device than it should: the default output is another one now, the chosen
    /// device is back, or <see cref="Choose"/> named another one. <see cref="Reconnect"/> moves it.
    /// </summary>
    public bool DeviceMoved
    {
        get
        {
            if (!_isRecording || _capture is not { } capture) return false;
            var wanted = _deviceId == _openedFor ? _openedFor : Reachable();
            if (wanted is not null || _openedFor is not null) return wanted != _openedFor;
            return capture.DeviceId is { } active && _captureFactory.GetDefaultDeviceId() is { } current && !string.Equals(active, current, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Names the device to capture, or null for the default output. A running capture stays with its device until <see cref="Reconnect"/>.</summary>
    public void Choose(string? deviceId) => _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;

    // The chosen device, or null when the default output is to be used.
    private string? Reachable() => _deviceId is { } chosen && (!FallsBack || _captureFactory.GetAvailableDevices().Any(device => string.Equals(device.Id, chosen, StringComparison.OrdinalIgnoreCase))) ? chosen : null;
    /// <summary>
    /// Gets the peak rms level.
    /// </summary>
    public float PeakRmsLevel => _peakRmsLevel;
    /// <summary>
    /// Raised when audio level changes.
    /// </summary>
    public event Action<float>? AudioLevelChanged;
    /// <summary>
    /// Raised when normalized 16 kHz mono timeline samples are final: when the next burst of
    /// packets starts and when capture stops. Together the chunks equal the stopped capture.
    /// </summary>
    public event EventHandler<SamplesAvailableEventArgs>? SamplesAvailable;

    /// <summary>
    /// Starts capturing system audio output.
    /// </summary>
    /// <param name="deviceId">The output device, or the default output when omitted.</param>
    /// <param name="timelineOffset">Elapsed time on a shared recording timeline before this source starts.</param>
    /// <param name="offsetIsTaken">Whether the caller already accounts for the time before <paramref name="timelineOffset"/>,
    /// so the samples start there instead of with silence for that time.</param>
    public void StartCapture(string? deviceId = null, TimeSpan timelineOffset = default, bool offsetIsTaken = false)
    {
        if (_isRecording) return;

        ReleaseReplaced();
        var startedAt = _clock();
        lock (_lock)
        {
            // Before the device is opened: a device that cannot be opened must not leave an earlier capture's samples behind.
            _samples.Clear();
            _taken = offsetIsTaken ? ToSample(timelineOffset) : 0;
            _timelineOffset = timelineOffset;
            _startedAt = startedAt;
            _stopSample = null;
            _lastPacketAt = null;
            _burstBase = _burstStart = _burstEnd = _published = _taken;
        }
        _peakRmsLevel = 0;
        _interrupted = false;
        Choose(deviceId);
        _openedFor = Reachable();
        _capture = _captureFactory.Create(_openedFor);

        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;

        _isRecording = Opened[this] = true;
        try { _capture.StartRecording(); }
        // A caller that goes on without this source can still reconnect it; one that gives up calls StopCapture.
        catch { (_isRecording, _interrupted) = (false, true); throw; }
    }

    /// <summary>
    /// Opens the device again, or the current default output, and goes on with the same capture: the time without a device
    /// stays silent and everything captured so far is kept. A device that still delivers does so until the new one runs, so
    /// nothing is missing between them. When the new one cannot be opened, the capture stays as it was.
    /// </summary>
    public void Reconnect()
    {
        if (_capture is not { } previous) throw new InvalidOperationException("There is no capture to reconnect.");
        ReleaseReplaced();
        var target = Reachable();
        var replacement = _captureFactory.Create(target);
        // What the new device delivers while the old one is still the current one, and when that ended on the timeline.
        List<float> lead = [];
        TimeSpan leadEnd = default, lastPacketAt = default;
        bool current = false, ended = false;
        var heard = new ManualResetEventSlim();
        replacement.RecordingStopped += (_, _) => Volatile.Write(ref ended, true);
        replacement.RecordingStopped += OnRecordingStopped;
        replacement.DataAvailable += (sender, e) =>
        {
            var receivedAt = _clock();
            lock (_lock)
                if (!current)
                {
                    if (lead.Count == 0 || receivedAt - lastPacketAt > BurstWindow) leadEnd = receivedAt;
                    lastPacketAt = receivedAt;
                    lead.AddRange(ConvertToTranscriptionSamples(e.Buffer, e.BytesRecorded, replacement.WaveFormat));
                    heard.Set();
                    return;
                }
            OnDataAvailable(sender, e);
        };
        try { replacement.StartRecording(); }
        catch { Release(replacement); throw; }
        // The rest of the first wake-up follows within the window of a burst.
        if (heard.Wait(FirstPackets)) Thread.Sleep(BurstWindow * 2);
        lock (_lock)
        {
            // Only what the old device did not deliver any more. One that was silent said nothing for a while.
            var end = Math.Min(TimelineSample(leadEnd), _stopSample ?? MaximumSamples);
            var missing = Math.Min(end - Length, lead.Count);
            if (missing > 0)
            {
                PadTo(end - missing);
                _samples.AddRange(lead.GetRange(lead.Count - missing, missing));
                _burstBase = _burstStart = _burstEnd = Length;
                _lastPacketAt = lastPacketAt;
            }
            lead = [];
            current = true;
            _openedFor = target;
            _capture = replacement;
            _isRecording = true;
            _interrupted = false;
        }
        // The new device went away again before it was the current one, so nobody else noticed.
        if (Volatile.Read(ref ended)) { _isRecording = false; _interrupted = true; }
        Release(previous);
    }

    private void Release(ISystemAudioLoopbackCapture capture)
    {
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try { capture.StopRecording(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Debug.WriteLine($"Stopping a replaced system audio capture failed: {ex.Message}"); }
        _unreleased.Add(capture);
        ReleaseReplaced();
    }

    private void ReleaseReplaced() => _unreleased.RemoveAll(capture =>
    {
        try { capture.Dispose(); return true; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Debug.WriteLine($"Releasing a replaced system audio capture failed: {ex.Message}"); return false; }
    });

    /// <summary>
    /// Returns active output devices that can be used for loopback capture.
    /// </summary>
    public IReadOnlyList<SystemAudioOutputDevice> GetAvailableOutputDevices() =>
        _captureFactory.GetAvailableDevices();

    /// <summary>
    /// Stops capturing and returns the captured samples resampled to 16kHz mono, without those
    /// <see cref="TakeFinalSamples"/> already took.
    /// </summary>
    /// <param name="timelineEnd">An optional shared stop time, excluding time spent draining other sources.</param>
    public float[] StopCapture(TimeSpan? timelineEnd = null)
    {
        ReleaseReplaced();
        if (_capture is null) return [];

        var capture = _capture;
        lock (_lock) { _stopSample ??= timelineEnd is { } end ? ToSample(end) : TimelineSample(_clock()); }
        try { capture.StopRecording(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Debug.WriteLine($"Stopping system audio failed; releasing capture: {ex.Message}"); }
        finally
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            // A failed release retains the reference and active state so the owner can retry it.
            capture.Dispose();
            _capture = null;
            _isRecording = _interrupted = false;
            Opened.TryRemove(this, out _);
        }

        float[] result;
        float[]? published;
        lock (_lock)
        {
            PadTo(_stopSample.Value);
            published = TakeUnpublished(Length);
            result = [.. _samples];
        }
        if (published is not null) SamplesAvailable?.Invoke(this, new SamplesAvailableEventArgs(published));
        return result;
    }

    /// <summary>
    /// Takes the samples that can no longer change while capture continues: everything before the newest burst of
    /// packets, which later packets of that burst may still move. A long capture drained this way does not grow in memory.
    /// </summary>
    /// <remarks>
    /// Loopback delivers no packets while nothing plays. After <see cref="IdleWindow"/> without packets that silence is
    /// final too, so it is taken as it passes instead of being padded all at once when the next sound plays.
    /// </remarks>
    public float[] TakeFinalSamples()
    {
        float[] samples;
        float[]? published = null;
        lock (_lock)
        {
            var now = _clock();
            if ((_isRecording || _interrupted) && _stopSample is null && now - (_lastPacketAt ?? _startedAt) > IdleWindow)
            {
                var idleEnd = TimelineSample(now - IdleWindow);
                if (idleEnd > Length)
                {
                    PadTo(idleEnd);
                    _burstBase = _burstStart = Length;
                    published = TakeUnpublished(Length);
                }
            }
            var end = Math.Min(_burstBase, _published);
            if (end <= _taken) samples = [];
            else
            {
                samples = _samples.GetRange(0, end - _taken).ToArray();
                _samples.RemoveRange(0, end - _taken);
                _taken = end;
            }
        }
        if (published is not null) SamplesAvailable?.Invoke(this, new SamplesAvailableEventArgs(published));
        return samples;
    }

    /// <summary>
    /// Returns current buffer.
    /// </summary>
    public float[]? GetCurrentBuffer()
    {
        if (!_isRecording)
            return null;

        lock (_lock)
        {
            return [.. _samples];
        }
    }

    private void OnDataAvailable(object? sender, AudioInputDataAvailableEventArgs e)
    {
        var receivedAt = _clock();
        var capture = _capture;
        // A replaced capture may still deliver a last packet while it is being released.
        if (!_isRecording || capture is null || !ReferenceEquals(sender, capture))
            return;

        var samples = ConvertToTranscriptionSamples(e.Buffer, e.BytesRecorded, capture.WaveFormat);
        if (samples.Length == 0)
            return;

        float peak = 0;
        float sumSquares = 0;
        foreach (var sample in samples)
        {
            var abs = Math.Abs(sample);
            if (abs > peak) peak = abs;
            sumSquares += sample * sample;
        }

        var rms = MathF.Sqrt(sumSquares / samples.Length);
        if (rms > _peakRmsLevel)
            _peakRmsLevel = rms;

        float[]? published = null;
        lock (_lock)
        {
            // Replaced since the packet came in. The new capture has filled that time already.
            if (!ReferenceEquals(_capture, capture)) return;
            // NAudio exposes callback receipt time, not WASAPI device position, and raises one callback
            // per packet. Packets drained in one wake-up form a burst that ends when its first packet
            // arrived. Keep short scheduling jitter contiguous, but preserve real loopback silence
            // instead of compressing the timeline.
            if (_lastPacketAt is not { } last || receivedAt - last > BurstWindow)
            {
                _burstBase = _burstStart = Length;
                _burstEnd = TimelineSample(receivedAt);
                // Earlier bursts can no longer move.
                published = TakeUnpublished(_burstBase);
            }
            _lastPacketAt = receivedAt;
            var burstStart = Math.Max(0, _burstEnd - (Length - _burstStart) - samples.Length);
            var padding = _burstBase == 0 || burstStart - _burstBase > 800 ? Math.Max(0, burstStart - _burstBase) : 0;
            // Each further packet of the burst moves its start earlier, shrinking the silence before it.
            if (padding < _burstStart - _burstBase)
            {
                _samples.RemoveRange(_burstBase + padding - _taken, _burstStart - _burstBase - padding);
                _burstStart = _burstBase + padding;
            }
            if (Length == _burstStart && padding > _burstStart - _burstBase)
            {
                PadTo(_burstBase + padding);
                _burstStart = Length;
            }
            var count = Math.Min(samples.Length, (_stopSample ?? MaximumSamples) - Length);
            if (count > 0) _samples.AddRange(samples.AsSpan(0, count).ToArray());
        }

        AudioLevelChanged?.Invoke(peak);
        if (published is not null) SamplesAvailable?.Invoke(this, new SamplesAvailableEventArgs(published));
    }

    private float[]? TakeUnpublished(int end)
    {
        if (end <= _published) return null;
        var chunk = _samples.GetRange(_published - _taken, end - _published).ToArray();
        _published = end;
        return chunk;
    }

    private int TimelineSample(TimeSpan now) => ToSample(now - _startedAt + _timelineOffset);

    private static int ToSample(TimeSpan elapsed) => (int)Math.Clamp(
        Math.Round(elapsed.TotalSeconds * 16000), 0, MaximumSamples);

    private void PadTo(int sample)
    {
        var end = Math.Min(sample, _stopSample ?? MaximumSamples);
        if (end > Length) _samples.AddRange(new float[end - Length]);
    }

    // The absolute end of the captured timeline.
    private int Length => _taken + _samples.Count;

    private void OnRecordingStopped(object? sender, AudioInputRecordingStoppedEventArgs e)
    {
        // Only the device ends a capture that is still subscribed; StopCapture and Reconnect unsubscribe first.
        lock (_lock)
        {
            if (!ReferenceEquals(sender, _capture)) return;
            _isRecording = false;
            _interrupted = true;
        }
    }

    /// <summary>
    /// Converts WASAPI input data to normalized 16 kHz mono float samples.
    /// </summary>
    internal static float[] ConvertToTranscriptionSamples(
        byte[] buffer,
        int bytesRecorded,
        WaveFormat waveFormat)
    {
        if (bytesRecorded <= 0 || waveFormat.Channels <= 0 || waveFormat.SampleRate <= 0)
            return [];

        var source = DecodeToMono(buffer, bytesRecorded, waveFormat);
        if (source.Count == 0)
            return [];

        return waveFormat.SampleRate == 16000
            ? source.ToArray()
            : Resample(source, waveFormat.SampleRate, 16000);
    }

    private static List<float> DecodeToMono(byte[] buffer, int bytesRecorded, WaveFormat waveFormat)
    {
        var channels = waveFormat.Channels;
        var bytesPerSample = Math.Max(1, waveFormat.BitsPerSample / 8);
        var frameSize = bytesPerSample * channels;
        if (frameSize <= 0)
            return [];

        var frameCount = bytesRecorded / frameSize;
        var mono = new List<float>(frameCount);
        for (var frame = 0; frame < frameCount; frame++)
        {
            float sum = 0;
            var frameOffset = frame * frameSize;
            for (var channel = 0; channel < channels; channel++)
            {
                var sampleOffset = frameOffset + channel * bytesPerSample;
                sum += DecodeSample(buffer.AsSpan(sampleOffset, bytesPerSample), waveFormat);
            }

            mono.Add(Math.Clamp(sum / channels, -1f, 1f));
        }

        return mono;
    }

    private static float DecodeSample(ReadOnlySpan<byte> sampleBytes, WaveFormat waveFormat)
    {
        if (waveFormat is WaveFormatExtensible extensible)
        {
            if (extensible.SubFormat == IeeeFloatSubFormat && waveFormat.BitsPerSample == 32)
                return Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(sampleBytes), -1f, 1f);

            if (extensible.SubFormat == PcmSubFormat)
                return DecodePcmSample(sampleBytes, waveFormat.BitsPerSample);
        }

        if (waveFormat.Encoding == WaveFormatEncoding.IeeeFloat && waveFormat.BitsPerSample == 32)
            return Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(sampleBytes), -1f, 1f);

        if (waveFormat.Encoding == WaveFormatEncoding.Pcm)
            return DecodePcmSample(sampleBytes, waveFormat.BitsPerSample);

        return waveFormat.BitsPerSample switch
        {
            16 => BinaryPrimitives.ReadInt16LittleEndian(sampleBytes) / 32768f,
            32 => Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(sampleBytes), -1f, 1f),
            _ => 0f
        };
    }

    private static float DecodePcmSample(ReadOnlySpan<byte> sampleBytes, int bitsPerSample) =>
        bitsPerSample switch
        {
            16 => BinaryPrimitives.ReadInt16LittleEndian(sampleBytes) / 32768f,
            24 => DecodeInt24(sampleBytes) / 8388608f,
            32 => BinaryPrimitives.ReadInt32LittleEndian(sampleBytes) / 2147483648f,
            _ => 0f
        };

    private static int DecodeInt24(ReadOnlySpan<byte> bytes)
    {
        var value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
        if ((value & 0x800000) != 0)
            value |= unchecked((int)0xFF000000);
        return value;
    }

    private static float[] Resample(IReadOnlyList<float> samples, int fromRate, int toRate)
    {
        var ratio = (double)toRate / fromRate;
        var outputLength = (int)Math.Floor(samples.Count * ratio);
        if (outputLength <= 0)
            return [];

        var output = new float[outputLength];
        for (var i = 0; i < outputLength; i++)
        {
            var srcIndex = i / ratio;
            var idx = (int)srcIndex;
            var frac = (float)(srcIndex - idx);

            output[i] = idx + 1 < samples.Count
                ? Math.Clamp(samples[idx] * (1 - frac) + samples[idx + 1] * frac, -1f, 1f)
                : Math.Clamp(samples[Math.Min(idx, samples.Count - 1)], -1f, 1f);
        }

        return output;
    }

    /// <summary>
    /// Releases resources held by the instance.
    /// </summary>
    public void Dispose()
    {
        ReleaseReplaced();
        if (_capture is not null)
        {
            try
            {
                if (_isRecording)
                    _capture.StopRecording();
            }
            catch (MmException ex)
            {
                Debug.WriteLine($"Stopping system audio capture during dispose failed: {ex.Message}");
            }

            _capture.Dispose();
            _capture = null;
        }
        _isRecording = _interrupted = false;
        Opened.TryRemove(this, out _);
    }
}

internal interface ISystemAudioLoopbackCaptureFactory
{
    IReadOnlyList<SystemAudioOutputDevice> GetAvailableDevices();
    ISystemAudioLoopbackCapture Create(string? deviceId);
    string? GetDefaultDeviceId() => null;
}

internal interface ISystemAudioLoopbackCapture : IDisposable
{
    event EventHandler<AudioInputDataAvailableEventArgs>? DataAvailable;
    event EventHandler<AudioInputRecordingStoppedEventArgs>? RecordingStopped;
    WaveFormat WaveFormat { get; }
    string? DeviceId => null;
    string? DeviceName => null;
    void StartRecording();
    void StopRecording();
}

internal sealed class WasapiLoopbackCaptureFactory : ISystemAudioLoopbackCaptureFactory
{
    internal const string CaptureDevicePrefix = "capture:";

    public IReadOnlyList<SystemAudioOutputDevice> GetAvailableDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        var devices = new List<SystemAudioOutputDevice>();
        using (var outputs = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            foreach (var device in outputs)
                using (device) devices.Add(new(device.ID, device.FriendlyName));
        using var inputs = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
        foreach (var device in inputs)
            using (device)
                if (IsSystemAudioCaptureMix(device)) devices.Add(new(CaptureDevicePrefix + device.ID, device.FriendlyName));
        return devices;
    }

    public string? GetDefaultDeviceId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return device.ID;
        }
        // No output device is connected right now.
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    public ISystemAudioLoopbackCapture Create(string? deviceId)
    {
        MMDevice? selected = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var useDefault = string.IsNullOrWhiteSpace(deviceId);
            var captureMix = !useDefault && deviceId!.StartsWith(CaptureDevicePrefix, StringComparison.OrdinalIgnoreCase);
            selected = useDefault ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : enumerator.GetDevice(captureMix ? deviceId![CaptureDevicePrefix.Length..] : deviceId!);
            if (selected.State != DeviceState.Active) throw new InvalidOperationException("The selected audio endpoint is not active.");
            // NAudio 3 obsoletes WasapiCapture and WasapiLoopbackCapture; moving to WasapiRecorder is tracked in #629.
#pragma warning disable CS0618
            return new WasapiCaptureAdapter(captureMix ? new WasapiCapture(selected) : new WasapiLoopbackCapture(selected), selected);
#pragma warning restore CS0618
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            selected?.Dispose();
            throw new InvalidOperationException(Loc.T("The selected system audio device is unavailable. Reconnect it or choose another device in Recorder settings. No fallback output was selected."), ex);
        }
    }

    private static bool IsSystemAudioCaptureMix(MMDevice device)
    {
        var name = device.FriendlyName;
        return !name.StartsWith("Microphone", StringComparison.CurrentCultureIgnoreCase)
            && (name.Contains("Mix", StringComparison.CurrentCultureIgnoreCase)
                || name.Contains("Virtual Audio", StringComparison.CurrentCultureIgnoreCase)
                || name.Contains("Loopback", StringComparison.CurrentCultureIgnoreCase)
                || name.Contains("Stereo Mix", StringComparison.CurrentCultureIgnoreCase));
    }
}

internal sealed class WasapiCaptureAdapter : ISystemAudioLoopbackCapture
{
    private readonly IWaveIn _capture;
    private IDisposable? _ownedDevice;
    private bool _captureDisposed;

    public string? DeviceId { get; }
    public string? DeviceName { get; }

    public WasapiCaptureAdapter(IWaveIn capture, MMDevice? ownedDevice = null)
    {
        DeviceId = ownedDevice?.ID;
        DeviceName = ownedDevice?.FriendlyName;
        _capture = capture;
        _ownedDevice = ownedDevice;
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
    }

    public event EventHandler<AudioInputDataAvailableEventArgs>? DataAvailable;
    public event EventHandler<AudioInputRecordingStoppedEventArgs>? RecordingStopped;

    public WaveFormat WaveFormat => _capture.WaveFormat;

    public void StartRecording() { ObjectDisposedException.ThrowIf(_captureDisposed, this); _capture.StartRecording(); }

    public void StopRecording() { if (!_captureDisposed) _capture.StopRecording(); }

    public void Dispose()
    {
        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        if (!_captureDisposed)
        {
            _capture.Dispose();
            _captureDisposed = true;
        }
        // NAudio releases its AudioClient but does not own the supplied MMDevice.
        // Only release the endpoint after native capture has drained; retain it on a failed release.
        _ownedDevice?.Dispose();
        _ownedDevice = null;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e) =>
        DataAvailable?.Invoke(this, new AudioInputDataAvailableEventArgs(e.Buffer, e.BytesRecorded));

    private void OnRecordingStopped(object? sender, StoppedEventArgs e) =>
        RecordingStopped?.Invoke(this, new AudioInputRecordingStoppedEventArgs(e.Exception));
}
