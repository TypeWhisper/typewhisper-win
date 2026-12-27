namespace TypeWhisper.Presentation;

/// <summary>
/// Follows one source of a running recording: whether it delivers, since when it does not, and when to try it again.
/// A recording never ends because a source went away; it goes on with silence in that track until the source is back.
/// </summary>
/// <remarks>Times are positions on the running segment's timeline.</remarks>
public sealed class RecorderSourceMonitor
{
    // Quick at first, because unplugging headphones moves the sound to another device within a second or two.
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];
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

    /// <summary>Starts a segment. A wanted source that could not start counts as missing and is tried again.</summary>
    public void Begin(bool wanted, bool started, string? device)
    {
        Wanted = wanted;
        Missing = wanted && !started;
        Device = started ? device : null;
        MovedTo = null;
        _attempts = 0;
        _retryAt = RetryDelays[0];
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

    /// <summary>An attempt failed; the next one follows after a growing delay.</summary>
    public void RetryFailed(TimeSpan now)
    {
        _retryAt = now + RetryDelays[Math.Min(_attempts, RetryDelays.Length - 1)];
        _attempts++;
    }

    /// <summary>The source delivers again, possibly from another device.</summary>
    public void Resumed(string? device)
    {
        Missing = false;
        _attempts = 0;
        if (!string.IsNullOrWhiteSpace(device))
        {
            if (Device is not null && !string.Equals(Device, device, StringComparison.Ordinal)) MovedTo = device;
            Device = device;
        }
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

    /// <summary>What to tell about sources that moved to another device, or null.</summary>
    public static string? DescribeMoved(RecorderSourceMonitor microphone, RecorderSourceMonitor system)
    {
        ArgumentNullException.ThrowIfNull(microphone);
        ArgumentNullException.ThrowIfNull(system);
        var notices = new List<string>(2);
        if (system is { Wanted: true, Missing: false, MovedTo: { } output }) notices.Add(Loc.T("Computer sound now comes from {0}.", output));
        if (microphone is { Wanted: true, Missing: false, MovedTo: { } input }) notices.Add(Loc.T("The microphone is now {0}.", input));
        return notices.Count == 0 ? null : string.Join(" ", notices);
    }
}
