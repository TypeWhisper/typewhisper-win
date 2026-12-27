using System.Globalization;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>Something the small window can do, found by its search.</summary>
/// <param name="AfterSettings">Whether it goes below the settings when one of them can be changed here. It would otherwise be selected for someone who looks for that setting. It stays on top for its own name, unless a setting starts the same.</param>
internal sealed record FlyoutCommand(string Title, string Icon, Action Run, string Keywords = "", bool AfterSettings = false);

/// <summary>The dictations under one heading.</summary>
internal sealed record FlyoutSection(HistoryDateGroup Group, IReadOnlyList<TranscriptionRecord> Records);

/// <summary>A part of the list in the small window, from its top to its bottom edge.</summary>
/// <param name="Entry">Whether this is a dictation, a command or a setting. Headings and the stage are not.</param>
internal readonly record struct FlyoutPart(double Top, double Bottom, bool Entry);

/// <summary>
/// Where the list of the small window rests: it starts with a whole part and ends behind a whole entry, so no entry is
/// cut off. What is left below stays empty.
/// </summary>
internal static class FlyoutRest
{
    private const double Rounding = 0.5;

    /// <summary>The place at which the list rests, and how much of it shows there.</summary>
    /// <param name="parts">Everything in the list from top to bottom.</param>
    /// <param name="length">The length of the whole list.</param>
    /// <param name="room">How much of it fits into the window.</param>
    /// <param name="from">Where the list rested before.</param>
    /// <param name="wanted">How far the user scrolled.</param>
    /// <param name="forward">Whether the user scrolled down. The list then goes on to the next part instead of back.</param>
    internal static (double Offset, double Height) At(IReadOnlyList<FlyoutPart> parts, double length, double room, double from, double wanted, bool forward)
    {
        if (length <= room + Rounding || parts.Count == 0) return (0, room);
        var end = parts.Select(part => part.Top).Where(top => length - top <= room + Rounding).DefaultIfEmpty(length - room).First();
        if (wanted >= end - Rounding) return (end, length - end);
        foreach (var part in parts.Where(part => part.Bottom - part.Top > room && part.Top < wanted - Rounding && part.Bottom > wanted + Rounding))
        {
            // A part with more text than the window shows is read by scrolling through it. Its last lines are not
            // skipped: from both sides the list first stops where they are at the bottom edge.
            var last = part.Bottom - room;
            if (wanted <= last + Rounding) return (wanted, room);
            if (forward ? from < last - Rounding : from > last + Rounding) return (last, room);
        }
        var offset = parts.Select(part => part.Top).Where(top => forward ? top >= wanted - Rounding : top <= wanted + Rounding)
            .DefaultIfEmpty(forward ? end : 0).Aggregate(forward ? Math.Min : Math.Max);
        if (offset >= end - Rounding) return (end, length - end);
        var bottom = parts.Where(part => part.Entry && part.Bottom > offset && part.Bottom <= offset + room + Rounding).Select(part => part.Bottom).DefaultIfEmpty(0).Max();
        return (offset, bottom > offset ? bottom - offset : room);
    }

    /// <summary>How far the list has to scroll until a part shows as a whole.</summary>
    /// <param name="offset">Where the list is now.</param>
    /// <param name="index">The part to show.</param>
    internal static double Showing(IReadOnlyList<FlyoutPart> parts, double room, double offset, int index)
    {
        var part = parts[index];
        // The first entry under a heading brings the heading along.
        var top = index > 0 && !parts[index - 1].Entry ? parts[index - 1].Top : part.Top;
        if (top < offset || part.Bottom - top > room) return top;
        return part.Bottom <= offset + room + Rounding ? offset
            : parts.Select(other => other.Top).First(start => part.Bottom - start <= room + Rounding);
    }
}

/// <summary>What the small window shows and finds.</summary>
internal static class FlyoutContents
{
    /// <summary>The newest dictations with text whose text, app or workflow has every word of the query.</summary>
    internal static IReadOnlyList<TranscriptionRecord> Dictations(IEnumerable<TranscriptionRecord> records, string query, int maximum)
    {
        var terms = Terms(query);
        return [.. records.Where(record => !string.IsNullOrWhiteSpace(record.DisplayText)
                && terms.All(term => Has(record.DisplayText, term) || Has(record.AppName, term) || Has(record.ProfileName, term)))
            .OrderByDescending(record => record.Timestamp).Take(maximum)];
    }

    internal static IReadOnlyList<FlyoutSection> Sections(IReadOnlyList<TranscriptionRecord> records, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        [.. records.GroupBy(record => HistoryWorkspace.GroupOf(record.Timestamp, now, zone)).Select(group => new FlyoutSection(group.Key, [.. group]))];

    internal static int WordsToday(IEnumerable<TranscriptionRecord> records, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        records.Where(record => HistoryWorkspace.GroupOf(record.Timestamp, now, zone) == HistoryDateGroup.Today).Sum(record => record.WordCount);

    /// <summary>The commands whose title or keywords have every word of the query, those that start with it first.</summary>
    internal static IReadOnlyList<FlyoutCommand> Commands(IEnumerable<FlyoutCommand> commands, string query)
    {
        var terms = Terms(query);
        if (terms.Length == 0) return [];
        return [.. commands.Where(command => terms.All(term => Has(command.Title, term) || Has(command.Keywords, term)))
            .OrderByDescending(command => command.Title.StartsWith(query.Trim(), StringComparison.CurrentCultureIgnoreCase))];
    }

    /// <summary>The found commands in the two places they are shown: above everything else, and below the settings.</summary>
    /// <param name="found">What <see cref="Commands"/> found for the query.</param>
    /// <param name="settings">The settings found for the same query.</param>
    internal static (IReadOnlyList<FlyoutCommand> Above, IReadOnlyList<FlyoutCommand> Below) Places(IReadOnlyList<FlyoutCommand> found, string query, IEnumerable<SettingSearchEntry> settings)
    {
        var typed = query.Trim();
        var changes = settings.Where(FlyoutSettings.ChangesHere).ToArray();
        bool Starts(string name) => name.StartsWith(typed, StringComparison.CurrentCultureIgnoreCase);
        var places = found.ToLookup(command => command.AfterSettings && (Starts(command.Title) ? changes.Any(entry => Starts(entry.Label)) : changes.Length > 0));
        return ([.. places[false]], [.. places[true]]);
    }

    /// <summary>The time for an entry of today or yesterday, the day for older ones.</summary>
    /// <param name="region">How Windows writes a time.</param>
    /// <param name="language">The language of the app, for the names of days and months.</param>
    internal static string When(DateTime timestampUtc, DateTimeOffset now, CultureInfo region, CultureInfo language, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(timestampUtc, DateTimeKind.Utc), zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        return local.Date >= today || local.Date == today.AddDays(-1) ? local.ToString("t", region)
            : today - local.Date < TimeSpan.FromDays(7) ? local.ToString("ddd", language)
            : local.Year == today.Year ? local.ToString(language.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), language)
            : local.ToString("yyyy", language);
    }

    /// <summary>One line without line breaks, short enough for a row.</summary>
    internal static string Line(string text)
    {
        var start = text.AsSpan().Trim();
        return start[..Math.Min(start.Length, 300)].ToString().ReplaceLineEndings(" ");
    }

    private static string[] Terms(string query) => query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    private static bool Has(string? text, string term) => text?.Contains(term, StringComparison.CurrentCultureIgnoreCase) == true;
}
