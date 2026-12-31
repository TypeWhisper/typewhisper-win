namespace TypeWhisper.WinUI;

/// <summary>The words on the tiles of the start page: how much there is, or why there is nothing.</summary>
internal static class StartPageCounts
{
    internal static string History(int records, bool saves) => !saves ? Loc.T("Turned off")
        : records == 0 ? Loc.T("Nothing yet") : records == 1 ? Loc.T("{0} dictation", records) : Loc.T("{0} dictations", Number(records));

    internal static string Workflows(int all, int active) => all == 0 ? Loc.T("None yet") : active == 0 ? Loc.T("None active") : Loc.T("{0} active", Number(active));

    internal static string Words(int entries) => entries == 0 ? Loc.T("Nothing yet") : entries == 1 ? Loc.T("{0} entry", entries) : Loc.T("{0} entries", Number(entries));

    private static string Number(int value) => value.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
}
