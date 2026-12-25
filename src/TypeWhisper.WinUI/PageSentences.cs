namespace TypeWhisper.WinUI;

/// <summary>The sentences at the top of the pages for recordings and statistics.</summary>
internal static class PageSentences
{
    /// <summary>What the Recorder records.</summary>
    internal static IReadOnlyList<SentenceWords> Recording(bool microphone, bool systemAudio) => WorkflowSentence.Fill(
        !microphone && !systemAudio ? Loc.T("Choose [what to record].") : Loc.T("TypeWhisper records {0}."), SentencePart.RecordingSource,
        (Sources(microphone, systemAudio), SentencePart.RecordingSource));

    internal static string Sources(bool microphone, bool systemAudio) => !systemAudio ? Loc.T("your microphone")
        : microphone ? Loc.T("your microphone and the sound of this PC") : Loc.T("the sound of this PC");

    /// <summary>How much the user dictated, with the number as the part that stands out.</summary>
    /// <param name="period">When, as <see cref="Period"/> says it.</param>
    internal static IReadOnlyList<SentenceWords> Usage(int words, string period) => WorkflowSentence.Fill(Loc.T("You dictated {0} {1}."), SentencePart.Plain,
        (words == 1 ? Loc.T("1 word") : Loc.T("{0:N0} words", words), SentencePart.Amount), (period, SentencePart.Plain));

    /// <param name="days">The number of days up to today, or null for everything there is.</param>
    internal static string Period(int? days) => days is { } count ? Loc.T("in the last {0} days", count) : Loc.T("so far");
    internal static string Period(string from, string to) => from == to ? Loc.T("on {0}", from) : Loc.T("from {0} to {1}", from, to);
}
