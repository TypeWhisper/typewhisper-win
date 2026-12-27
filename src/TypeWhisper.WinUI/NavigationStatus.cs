using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>How things stand, for the title bar, the start page and the page with everything else.</summary>
/// <param name="MainShortcut">The shortcut the start page changes, or empty when only another one starts a dictation.</param>
/// <param name="Problem">The saved shortcut the start page has to say something about, because it could not be used.</param>
/// <param name="Microphone">The microphone in use, null without one, or empty until Windows has answered.</param>
internal sealed record NavigationStatus(ReadinessView Readiness, DictationFacts Facts, string MainShortcut, ShortcutProblem? Problem, string? Microphone, IReadOnlyList<PlaceNotice> Notices);

/// <summary>How things stand on a page behind "Advanced".</summary>
/// <param name="Page">The page where the user can do something about it.</param>
/// <param name="Mood">Whether the start page says it too.</param>
internal sealed record PlaceNotice(string Page, string Text, NoticeMood Mood);

internal enum NoticeMood
{
    /// <summary>Good to know on the row of the page.</summary>
    Plain,
    /// <summary>Something new waits there.</summary>
    News,
    /// <summary>Something that is turned on does not work.</summary>
    Problem
}

internal static class PlaceNotices
{
    /// <summary>What the row of one place says instead of its usual words, or null.</summary>
    internal static PlaceNotice? Of(IReadOnlyList<PlaceNotice> notices, SettingsPlace place) =>
        notices.Where(notice => place.Pages.Contains(SettingsPlaces.PageOf(notice.Page))).OrderByDescending(notice => notice.Mood).FirstOrDefault();

    /// <summary>What the start page says about everything behind "Advanced": the problems, and without one what is new.</summary>
    internal static (string Text, NoticeMood Mood) Summary(IReadOnlyList<PlaceNotice> notices)
    {
        var mood = notices.Select(notice => notice.Mood).DefaultIfEmpty(NoticeMood.Plain).Max();
        return mood == NoticeMood.Plain ? (Loc.T("Everything else, sorted by topic"), mood)
            : (string.Join(" · ", notices.Where(notice => notice.Mood == mood).Select(notice => notice.Text).Distinct()), mood);
    }
}
