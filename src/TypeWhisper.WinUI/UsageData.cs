using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Statistics are a projection of currently retained history, never lifetime telemetry.
internal sealed class UsageData(IEnumerable<TranscriptionRecord> records)
{
    private readonly UsageStatistics _statistics = new(records);
    internal UsageSummary Summarize(UsagePeriod period) => _statistics.Summarize(period);
    internal UsageSummary SummarizeRange(DateOnly start, DateOnly end) => _statistics.SummarizeRange(start, end);
    internal static string? ValidateRange(DateOnly start, DateOnly end) => UsageStatistics.ValidateRange(start, end);

    // macOS estimates saved time against typing at 45 words per minute.
    private const double TypingWordsPerMinute = 45;

    /// <summary>How many words a minute the user speaks, or a dash when no entry tells how long it took.</summary>
    internal static string SpokenWordsPerMinute(UsageSummary summary) =>
        summary.Minutes > 0 && summary.TimedWords > 0 ? ((int)(summary.TimedWords / summary.Minutes)).ToString() : "—";

    /// <summary>How much longer typing the same words would have taken, or a dash when it would not.</summary>
    internal static string TimeSaved(UsageSummary summary)
    {
        var minutes = summary.TimedWords / TypingWordsPerMinute - summary.Minutes;
        if (minutes <= 0) return "—";
        var total = (int)minutes;
        return total >= 60 ? Loc.T("{0} h {1} min", total / 60, total % 60) : Loc.T("{0} min", total);
    }
}
