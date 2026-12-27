namespace TypeWhisper.Presentation;

/// <summary>
/// Follows one source of a running recording: whether it delivers, since when it does not, and when to try it again.
/// A recording never ends because a source went away; it goes on with silence in that track until the source is back.
/// </summary>
/// <remarks>Times are positions on the running segment's timeline.</remarks>
public sealed class RecorderSourceMonitor
{
    // Every second that passes after the device is back is missing from the recording, so attempts stay close together.
    private static readonly TimeSpan QuickRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SlowRetry = TimeSpan.FromSeconds(2);
    private const int QuickRetries = 30;
    private TimeSpan _retryAt;
    private int _attempts;

    /// <summary>Whether the recording uses this source.</summary>
    public bool Wanted { get; private set; }
    /// <summary>Whether the source is wanted but does not deliver.</summary>
    public bool Missing { get; private set; }
    /// <summary>The device the source last used, when known.</summary>
    public string? Device { get; private set; }
    /// <summary>The device the source moved to during this segment, or null while it uses the one it started with.</summary>
    public string? MovedTo { get; private set; }
    /// <summary>The name of the chosen device while another one takes its place, empty when the name is not known, or null.</summary>
    public string? Instead { get; private set; }

    /// <summary>Starts a segment. A wanted source that could not start counts as missing and is tried again.</summary>
    /// <param name="wanted">Whether the recording uses this source.</param>
    /// <param name="started">Whether it delivers.</param>
    /// <param name="device">The device it uses, when known.</param>
    /// <param name="insteadOf">The name of the chosen device when <paramref name="device"/> takes its place.</param>
    public void Begin(bool wanted, bool started, string? device, string? insteadOf = null)
    {
        Wanted = wanted;
        Missing = wanted && !started;
        Device = started ? device : null;
        MovedTo = null;
        Instead = started ? insteadOf : null;
        _attempts = 0;
        _retryAt = QuickRetry;
    }

    /// <summary>Ends the segment; nothing is missing while no source is meant to run.</summary>
    public void End() => Wanted = Missing = false;

    /// <summary>The source stopped delivering at <paramref name="now"/>; the first attempt to get it back is due at once.</summary>
    public void Lost(TimeSpan now)
    {
        if (!Wanted || Missing) return;
        Missing = true;
        _attempts = 0;
        _retryAt = now;
    }

    /// <summary>Whether no attempt failed since the source went missing, so a repeated failure is reported once.</summary>
    public bool FirstFailure => _attempts == 0;

    /// <summary>Whether a missing source should be tried again now.</summary>
    public bool RetryDue(TimeSpan now) => Missing && now >= _retryAt;

    /// <summary>An attempt failed; the next one follows shortly.</summary>
    public void RetryFailed(TimeSpan now)
    {
        _retryAt = now + (_attempts < QuickRetries ? QuickRetry : SlowRetry);
        _attempts++;
    }

    /// <summary>The source delivers again, possibly from another device.</summary>
    /// <param name="device">The device it uses, when known.</param>
    /// <param name="insteadOf">The name of the chosen device when <paramref name="device"/> takes its place.</param>
    public void Resumed(string? device, string? insteadOf = null)
    {
        Missing = false;
        Instead = insteadOf;
        _attempts = 0;
        if (!string.IsNullOrWhiteSpace(device))
        {
            if (Device is not null && !string.Equals(Device, device, StringComparison.Ordinal)) MovedTo = device;
            Device = device;
        }
    }

    /// <summary>The source delivers from the device the user chose just now, which is no news to them.</summary>
    /// <param name="device">The device it uses, when known.</param>
    /// <param name="insteadOf">The name of the chosen device when <paramref name="device"/> takes its place.</param>
    public void Switched(string? device, string? insteadOf = null)
    {
        Missing = false;
        MovedTo = null;
        Instead = insteadOf;
        _attempts = 0;
        Device = device;
    }

    /// <summary>What to tell about sources that do not deliver, or null while all of them do.</summary>
    public static string? DescribeMissing(RecorderSourceMonitor microphone, RecorderSourceMonitor system)
    {
        ArgumentNullException.ThrowIfNull(microphone);
        ArgumentNullException.ThrowIfNull(system);
        if (microphone.Missing && system.Missing)
            return Loc.T("The microphone and the sound output are not available. The recording goes on and uses them again as soon as they are back.");
        if (microphone.Missing)
            return system.Wanted ? Loc.T("The microphone is not available. Computer sound is still recorded.")
                : Loc.T("The microphone is not available. The recording goes on and uses it again as soon as it is back.");
        if (system.Missing)
            return microphone.Wanted ? Loc.T("The sound output is not available. The microphone is still recorded.")
                : Loc.T("The sound output is not available. The recording goes on and uses it again as soon as it is back.");
        return null;
    }

    /// <summary>What to tell while another device takes the place of the chosen one.</summary>
    /// <param name="chosen">The name of the chosen device, empty when it is not known.</param>
    /// <param name="used">The device that is used.</param>
    public static string DescribeInstead(string chosen, string used) => chosen.Length == 0
        ? Loc.T("The chosen device is not connected. {0} is used until it is back.", used)
        : Loc.T("“{0}” is not connected. {1} is used until it is back.", chosen, used);

    /// <summary>What to tell about sources that moved to another device, or null.</summary>
    public static string? DescribeMoved(RecorderSourceMonitor microphone, RecorderSourceMonitor system)
    {
        ArgumentNullException.ThrowIfNull(microphone);
        ArgumentNullException.ThrowIfNull(system);
        var notices = new List<string>(2);
        if (system is { Wanted: true, Missing: false, Instead: { } speaker, Device: { } usedOutput }) notices.Add(DescribeInstead(speaker, usedOutput));
        else if (system is { Wanted: true, Missing: false, MovedTo: { } output }) notices.Add(Loc.T("Computer sound now comes from {0}.", output));
        if (microphone is { Wanted: true, Missing: false, Instead: { } chosen, Device: { } usedInput }) notices.Add(DescribeInstead(chosen, usedInput));
        else if (microphone is { Wanted: true, Missing: false, MovedTo: { } input }) notices.Add(Loc.T("The microphone is now {0}.", input));
        return notices.Count == 0 ? null : string.Join(" ", notices);
    }
}
