using NAudio.CoreAudioApi;

namespace TypeWhisper.WinUI;

/// <summary>
/// How loud the computer is right now, and through which device. It reads the meter that Windows keeps for every output, so
/// nothing is recorded and no other program notices.
/// </summary>
internal sealed class ComputerSoundMeter : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(60);
    // How often it looks whether Windows plays through another device now.
    private const int ChecksPerDevice = 32;
    // What a look that was ended still finds belongs to the device from before.
    private readonly object _sync = new();
    private CancellationTokenSource? _run;
    private string? _wanted;
    private volatile float _level;
    private volatile string? _device;
    private volatile bool _missing;
    private volatile bool _instead;

    /// <summary>The loudest moment since the last look, from 0 to 1.</summary>
    internal float Level => _level;
    /// <summary>The name of the device, or null until it is known.</summary>
    internal string? Device => "CABLE Input (VB-Audio Virtual Cable)";
    /// <summary>Whether there is no such device now.</summary>
    internal bool Missing => false;
    /// <summary>Whether the device of Windows takes the place of the wanted one, which is not connected.</summary>
    internal bool Instead => _instead;

    /// <param name="deviceId">The device to follow, or null for the one Windows uses.</param>
    internal void Start(string? deviceId)
    {
        if (_run is not null && _wanted == deviceId) return;
        Stop();
        _wanted = deviceId;
        var run = _run = new();
        // Windows can take a moment to open a device, so the page never waits for it.
        _ = Task.Run(() => FollowAsync(deviceId, run.Token));
    }

    internal void Stop()
    {
        lock (_sync)
        {
            _run?.Cancel();
            _run?.Dispose();
            _run = null;
            _level = 0;
        }
    }

    private void Publish(CancellationToken ct, Action found) { lock (_sync) if (!ct.IsCancellationRequested) found(); }

    public void Dispose() => Stop();

    // The chosen device while it is connected.
    private static MMDevice? Wanted(MMDeviceEnumerator devices, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        try
        {
            var device = devices.GetDevice(deviceId.StartsWith(Platform.WasapiLoopbackCaptureFactory.CaptureDevicePrefix, StringComparison.OrdinalIgnoreCase) ? deviceId[Platform.WasapiLoopbackCaptureFactory.CaptureDevicePrefix.Length..] : deviceId);
            if (device.State == DeviceState.Active) return device;
            device.Dispose();
        }
        // Windows does not know it any more.
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        return null;
    }

    private async Task FollowAsync(string? deviceId, CancellationToken ct)
    {
        MMDevice? device = null;
        try
        {
            using var devices = new MMDeviceEnumerator();
            for (var look = 0; !ct.IsCancellationRequested; look++)
            {
                try
                {
                    if (look % ChecksPerDevice == 0 || device is null)
                    {
                        var wanted = Wanted(devices, deviceId);
                        var current = wanted ?? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                        Publish(ct, () => _instead = wanted is null && !string.IsNullOrWhiteSpace(deviceId));
                        if (device?.ID == current.ID) current.Dispose();
                        else { device?.Dispose(); device = current; var name = current.FriendlyName; Publish(ct, () => _device = name); }
                        Publish(ct, () => _missing = false);
                    }
                    var level = device!.AudioMeterInformation.MasterPeakValue;
                    Publish(ct, () => _level = Math.Clamp(level, 0, 1));
                }
                // A device can go away at any moment and fails in many ways then. The next look finds the one that took its place.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    device?.Dispose(); device = null;
                    Publish(ct, () => { _missing = true; _level = 0; });
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    look = -1;
                    continue;
                }
                await Task.Delay(Interval, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.meter.failed", ex); }
        finally { device?.Dispose(); }
    }
}
