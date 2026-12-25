using System.Globalization;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>Something the small window can do, found by its search.</summary>
internal sealed record FlyoutCommand(string Title, string Icon, Action Run, string Keywords = "");

/// <summary>The dictations under one heading.</summary>
internal sealed record FlyoutSection(HistoryDateGroup Group, IReadOnlyList<TranscriptionRecord> Records);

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
