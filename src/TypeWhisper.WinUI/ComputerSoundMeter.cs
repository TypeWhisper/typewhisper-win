using NAudio.CoreAudioApi;

namespace TypeWhisper.WinUI;

/// <summary>
/// How loud the computer is right now, and through which device. It reads the meter that Windows keeps for every output, so
/// nothing is recorded and no other program notices.
/// </summary>
internal sealed class ComputerSoundMeter : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    // How often it looks whether Windows plays through another device now.
    private const int ChecksPerDevice = 20;
    private CancellationTokenSource? _run;
    private string? _wanted;
    private volatile float _level;
    private volatile string? _device;
    private volatile bool _missing;

    /// <summary>The loudest moment since the last look, from 0 to 1.</summary>
    internal float Level => _level;
    /// <summary>The name of the device, or null until it is known.</summary>
    internal string? Device => _device;
    /// <summary>Whether there is no such device now.</summary>
    internal bool Missing => _missing;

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
        _run?.Cancel();
        _run?.Dispose();
        _run = null;
        _level = 0;
    }

    public void Dispose() => Stop();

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
                        var current = string.IsNullOrWhiteSpace(deviceId) ? devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : devices.GetDevice(deviceId);
                        if (current.State != DeviceState.Active) { current.Dispose(); throw new InvalidOperationException("The output is not active."); }
                        if (device?.ID == current.ID) current.Dispose();
                        else { device?.Dispose(); device = current; if (!ct.IsCancellationRequested) _device = current.FriendlyName; }
                        if (!ct.IsCancellationRequested) _missing = false;
                    }
                    var level = device!.AudioMeterInformation.MasterPeakValue;
                    if (!ct.IsCancellationRequested) _level = Math.Clamp(level, 0, 1);
                }
                // A device can go away at any moment and fails in many ways then. The next look finds the one that took its place.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    device?.Dispose(); device = null;
                    if (!ct.IsCancellationRequested) { _missing = true; _level = 0; }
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
