namespace TypeWhisper.Core.Services.Sync;

/// <summary>
/// Dates the changes a user makes to synchronized entries. The newest date wins on every device, so a change must be
/// newer than the state it replaces, even when that state came from a device whose clock runs ahead.
/// </summary>
public static class ChangeDate
{
    // No clock difference to allow for explains a date further ahead, so such a date outranks no change.
    private static readonly TimeSpan MaxLead = TimeSpan.FromHours(24);

    /// <summary>Whether a date is so far ahead that it can only come from a wrong clock.</summary>
    public static bool IsFarAhead(DateTime value, DateTime now) => Utc(value) - Utc(now) > MaxLead;

    /// <summary>The date of a change made now to a state from <paramref name="previous"/>.</summary>
    public static DateTime Next(DateTime? previous) => Next(DateTime.UtcNow, previous);

    /// <summary>
    /// The date of a change made at <paramref name="now"/> to a state from <paramref name="previous"/>. The sync folder
    /// keeps whole milliseconds, so the change is at least one later.
    /// </summary>
    public static DateTime Next(DateTime now, DateTime? previous) => Next(now, previous, milliseconds: 1);

    /// <summary>The date of a change made now to a dictionary entry or snippet from <paramref name="previous"/>.</summary>
    public static DateTime NextEntry(DateTime? previous) => NextEntry(DateTime.UtcNow, previous);

    /// <summary>
    /// The date of a change made at <paramref name="now"/> to a dictionary entry or snippet from <paramref name="previous"/>.
    /// At least two milliseconds later, because devices date a deletion that meets a change with its date one later.
    /// </summary>
    public static DateTime NextEntry(DateTime now, DateTime? previous) => Next(now, previous, milliseconds: 2);

    private static DateTime Next(DateTime now, DateTime? previous, int milliseconds)
    {
        now = CloudFolderSyncTime.Round(Utc(now));
        if (previous is not { } replaced || IsFarAhead(replaced, now)) return now;
        var next = CloudFolderSyncTime.Round(Utc(replaced)).AddMilliseconds(milliseconds);
        return next > now ? next : now;
    }

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
}
