namespace TypeWhisper.WinUI;

/// <summary>The sentence at the top of the statistics.</summary>
internal static class PageSentences
{
    /// <summary>How much the user dictated, with the number as the part that stands out.</summary>
    /// <param name="period">When, as <see cref="Period"/> says it.</param>
    internal static IReadOnlyList<SentenceWords> Usage(int words, string period) => WorkflowSentence.Fill(Loc.T("You dictated {0} {1}."), SentencePart.Plain,
        (words == 1 ? Loc.T("1 word") : Loc.T("{0:N0} words", words), SentencePart.Amount), (period, SentencePart.Plain));

    /// <param name="days">The number of days up to today, or null for everything there is.</param>
    internal static string Period(int? days) => days is { } count ? Loc.T("in the last {0} days", count) : Loc.T("so far");
    internal static string Period(string from, string to) => from == to ? Loc.T("on {0}", from) : Loc.T("from {0} to {1}", from, to);
}
