using System.Globalization;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;

namespace TypeWhisper.WinUI;

/// <summary>What a part of a sentence says, and with that what a click on it changes. Plain words change nothing.</summary>
internal enum SentencePart { Plain, Apps, Websites, Shortcut, Occasion, Work, Output, SpeechModel, SpeechPlace, Language, TextModel, TextPlace, RecordingSource, Amount }

/// <summary>Some words of a sentence.</summary>
internal readonly record struct SentenceWords(string Text, SentencePart Part);

/// <summary>The names a workflow only knows by their technical form.</summary>
internal sealed record SentenceNames(Func<string, string> App, Func<string, string> Action, Func<string, string> Shortcut);

/// <summary>
/// Says a workflow as one sentence. Every occasion has a whole sentence of its own, so that each language puts the
/// places in its own order, and what fills a place is written for exactly that place.
/// </summary>
internal static partial class WorkflowSentence
{
    // Whole phrases, because languages change the word for a language in such a phrase.
    private static readonly (string Language, string Phrase)[] Translations =
    [
        ("English", Loc.Mark("translate into English")), ("German", Loc.Mark("translate into German")), ("French", Loc.Mark("translate into French")),
        ("Spanish", Loc.Mark("translate into Spanish")), ("Italian", Loc.Mark("translate into Italian")), ("Portuguese", Loc.Mark("translate into Portuguese")),
        ("Dutch", Loc.Mark("translate into Dutch")), ("Polish", Loc.Mark("translate into Polish")), ("Russian", Loc.Mark("translate into Russian")),
        ("Ukrainian", Loc.Mark("translate into Ukrainian")), ("Turkish", Loc.Mark("translate into Turkish")), ("Arabic", Loc.Mark("translate into Arabic")),
        ("Chinese", Loc.Mark("translate into Chinese")), ("Japanese", Loc.Mark("translate into Japanese")), ("Korean", Loc.Mark("translate into Korean"))
    ];

    /// <summary>The languages offered for a translation, by the English name the workflow stores.</summary>
    internal static IEnumerable<string> Languages => Translations.Select(item => item.Language);

    internal static IReadOnlyList<SentenceWords> Of(Workflow workflow, SentenceNames names)
    {
        var trigger = workflow.Trigger;
        var work = (Work(workflow), SentencePart.Work);
        var output = (Output(workflow, names), SentencePart.Output);
        var apps = (OneOf(trigger.ProcessNames.Select(names.App)), SentencePart.Apps);
        var websites = (OneOf(trigger.WebsitePatterns), SentencePart.Websites);
        var shortcut = (OneOf(trigger.Hotkeys.Select(names.Shortcut)), SentencePart.Shortcut);
        return trigger.Kind switch
        {
            WorkflowTriggerKind.App or WorkflowTriggerKind.Website when trigger.HasAppBindings && trigger.HasWebsiteBindings =>
                trigger.ContextMatchMode == WorkflowContextMatchMode.All
                    ? Fill(Loc.T("When I dictate on {0} in {1}, {2} and {3}."), websites, apps, work, output)
                    : Fill(Loc.T("When I dictate in {0} or on {1}, {2} and {3}."), apps, websites, work, output),
            WorkflowTriggerKind.App => Fill(Loc.T("When I dictate in {0}, {1} and {2}."), apps, work, output),
            WorkflowTriggerKind.Website => Fill(Loc.T("When I dictate on {0}, {1} and {2}."), websites, work, output),
            WorkflowTriggerKind.Hotkey when trigger.HotkeyBehavior == WorkflowHotkeyBehavior.StartDictation =>
                Fill(Loc.T("When I press {0} and speak, {1} and {2}."), shortcut, work, output),
            WorkflowTriggerKind.Hotkey => Fill(Loc.T("When I select text and press {0}, {1} and {2}."), shortcut, work, output),
            WorkflowTriggerKind.Global => Fill(Loc.T("[In all other cases], {0} and {1}."), work, output),
            // Where a workflow that was chosen by hand puts its text depends on where it was chosen.
            _ => HasAction(workflow) ? Fill(Loc.T("When I [choose this workflow], {0} and {1}."), work, output)
                : Fill(Loc.T("When I [choose this workflow], {0}."), work)
        };
    }

    internal static string Text(IEnumerable<SentenceWords> words) => string.Concat(words.Select(part => part.Text));

    /// <summary>What the workflow does with the words.</summary>
    internal static string Work(Workflow workflow) => workflow.Template == WorkflowTemplate.Custom ? Loc.T("apply “{0}”", workflow.Name)
        : workflow.Template == WorkflowTemplate.Dictation && workflow.Behavior.SelectedTask == "translate" ? Translate(null)
        : Work(workflow.Template, workflow.Behavior.TranslationTarget);

    internal static string Work(WorkflowTemplate template, string? language) => template switch
    {
        WorkflowTemplate.CleanedText => Loc.T("tidy up the text"),
        WorkflowTemplate.Translation => Translate(language),
        WorkflowTemplate.EmailReply => Loc.T("write an email reply"),
        WorkflowTemplate.MeetingNotes => Loc.T("turn it into meeting notes"),
        WorkflowTemplate.Checklist => Loc.T("turn it into a checklist"),
        WorkflowTemplate.Json => Loc.T("extract the data as JSON"),
        WorkflowTemplate.Summary => Loc.T("summarize it briefly"),
        _ => Loc.T("leave the text as it is")
    };

    /// <summary>The translation into a language, which is English when the workflow names none.</summary>
    internal static string Translate(string? language)
    {
        var name = string.IsNullOrWhiteSpace(language) ? "English" : language.Trim();
        var phrase = Translations.FirstOrDefault(item => item.Language.Equals(name, StringComparison.OrdinalIgnoreCase)).Phrase;
        return phrase is null ? Loc.T("translate into {0}", name) : Loc.T(phrase);
    }

    /// <summary>What happens to the finished text.</summary>
    internal static string Output(Workflow workflow, SentenceNames names) => HasAction(workflow) ? Loc.T("send it to {0}", names.Action(workflow.Output.TargetActionPluginId!))
        : workflow.Trigger is { Kind: WorkflowTriggerKind.Hotkey, HotkeyBehavior: WorkflowHotkeyBehavior.ProcessSelectedText } ? Loc.T("show it to me first")
        : Insert(workflow.Output.TargetAppProcessName is { Length: > 0 } app ? names.App(app) : null, workflow.Output.AutoEnterMode == WorkflowAutoEnterMode.Always);

    /// <param name="app">The app that gets the text, or null for the one the user dictates in.</param>
    /// <param name="enter">Whether Enter always follows.</param>
    internal static string Insert(string? app, bool enter) => (app, enter) switch
    {
        (null, false) => Loc.T("insert it"),
        (null, true) => Loc.T("insert it with Enter"),
        (_, false) => Loc.T("insert it in {0}", app),
        _ => Loc.T("insert it in {0} with Enter", app)
    };

    private static bool HasAction(Workflow workflow) => !string.IsNullOrWhiteSpace(workflow.Output.TargetActionPluginId);

    /// <summary>The first letter as at the start of a line, for a menu.</summary>
    internal static string Capitalized(string text) => text.Length == 0 ? text : CultureInfo.CurrentUICulture.TextInfo.ToUpper(text[0]) + text[1..];

    // Many names would hide the rest of the sentence.
    private static string OneOf(IEnumerable<string> names)
    {
        var all = names.ToArray();
        return all.Length switch
        {
            0 => "…",
            1 => all[0],
            2 => Loc.T("{0} or {1}", all[0], all[1]),
            3 => Loc.T("{0}, {1} or {2}", all[0], all[1], all[2]),
            _ => Loc.T("{0}, {1} or {2} more", all[0], all[1], all.Length - 2)
        };
    }

    private static List<SentenceWords> Fill(string sentence, params (string Text, SentencePart Part)[] parts) => Fill(sentence, SentencePart.Occasion, parts);

    /// <summary>
    /// Puts the parts into the places of a sentence. Words in brackets are a part of the sentence itself that can be
    /// changed; <paramref name="bracketed"/> says what they are.
    /// </summary>
    internal static List<SentenceWords> Fill(string sentence, SentencePart bracketed, params (string Text, SentencePart Part)[] parts)
    {
        var words = new List<SentenceWords>();
        var at = 0;
        foreach (var place in Places().Matches(sentence).Cast<Match>())
        {
            if (place.Index > at) words.Add(new(sentence[at..place.Index], SentencePart.Plain));
            if (place.Groups["words"] is { Success: true } own) words.Add(new(own.Value, bracketed));
            else { var part = parts[int.Parse(place.Groups["part"].Value, CultureInfo.InvariantCulture)]; words.Add(new(part.Text, part.Part)); }
            at = place.Index + place.Length;
        }
        if (at < sentence.Length) words.Add(new(sentence[at..], SentencePart.Plain));
        return words;
    }

    [GeneratedRegex(@"\{(?<part>\d)\}|\[(?<words>[^\]]+)\]")]
    private static partial Regex Places();
}
