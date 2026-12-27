using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The settings the small window shows the value of. It changes them itself, only the text model opens the large window like every other setting.</summary>
internal enum FlyoutSettingKind { Model, TextModel, Shortcut, DictationView, Autostart }

/// <summary>Something to choose for a setting in the small window.</summary>
/// <param name="Detail">What the choice means, or empty.</param>
/// <param name="Current">Whether the setting stands at this choice.</param>
internal sealed record FlyoutChoice(string Id, string Title, string Detail, string Icon, bool Current);

/// <summary>What the small window shows for a setting.</summary>
/// <param name="Value">The value it has now, or empty while that is not known.</param>
/// <param name="Note">Why it cannot be changed, or what else the user should know. Empty for nothing.</param>
internal sealed record FlyoutSettingView(string Value, IReadOnlyList<FlyoutChoice> Choices, string Note = "")
{
    /// <summary>Whether the choice it stands at could not be saved, so the user can make it again.</summary>
    internal bool Unsaved { get; init; }

    /// <summary>Whether the value says what is wrong, which takes more words than a value.</summary>
    internal bool Problem { get; init; }

    /// <summary>Whether choosing this does something. Otherwise the setting stands there already.</summary>
    internal bool Applies(FlyoutChoice choice) => !choice.Current || Unsaved;

    public bool Equals(FlyoutSettingView? other) => other is not null && Value == other.Value && Note == other.Note && Unsaved == other.Unsaved && Problem == other.Problem && Choices.SequenceEqual(other.Choices);
    public override int GetHashCode() => HashCode.Combine(Value, Note, Choices.Count);

    /// <summary>The same view for a setting the user cannot change: it says why and keeps only the value it has.</summary>
    internal FlyoutSettingView Locked(string reason) => this with { Note = reason, Unsaved = false, Choices = [.. Choices.Where(choice => choice.Current)] };
}

/// <summary>What the settings of the small window say and offer.</summary>
internal static class FlyoutSettings
{
    /// <summary>The choice that lets TypeWhisper start with Windows.</summary>
    internal const string On = "on";

    /// <summary>What a hit of the settings search stands for, or null for a setting that only opens the large window.</summary>
    internal static FlyoutSettingKind? KindOf(string category, string key) => (category, key) switch
    {
        (SettingsPlaces.Start, "DictationModel") => FlyoutSettingKind.Model,
        ("Models", "DefaultTextModel") => FlyoutSettingKind.TextModel,
        ("Appearance", SettingsPlaces.DisplayStyle) => FlyoutSettingKind.DictationView,
        (SettingsPlaces.Start, "AutostartEnabled") => FlyoutSettingKind.Autostart,
        ("Shortcuts", var shortcut) when shortcut.Contains("Hotkey", StringComparison.Ordinal) => FlyoutSettingKind.Shortcut,
        _ => null
    };

    /// <summary>Whether the small window changes this setting itself.</summary>
    internal static bool ChangesHere(SettingSearchEntry entry) => KindOf(entry.Category, entry.Key) is not (null or FlyoutSettingKind.TextModel);

    /// <summary>How many settings the list of the search shows.</summary>
    internal const int Shown = 6;

    /// <summary>
    /// The settings for the list of the search. One with exactly this name comes first, then the ones the small window
    /// changes itself in the order of their page, then the others in the order of the large window. When there are more
    /// to change than the list shows, its last line leads to the large window.
    /// </summary>
    internal static IReadOnlyList<SettingSearchEntry> Find(IEnumerable<SettingSearchEntry> entries, string query)
    {
        var name = string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var all = entries.Select(Named).ToList();
        int Match(SettingSearchEntry entry) => SettingsSearchIndex.Match(entry, name);
        bool Here(SettingSearchEntry entry) => Match(entry) < SettingsSearchIndex.Exact && ChangesHere(entry);
        var found = SettingsSearchIndex.Find(all, query)
            .OrderBy(entry => Match(entry) == SettingsSearchIndex.Exact ? 0 : Here(entry) ? 1 : 2)
            .ThenByDescending(entry => Here(entry) ? Match(entry) : 0)
            .ThenBy(entry => Here(entry) ? all.IndexOf(entry) : 0).ToList();
        // A whole page shows more of what did not fit than a single setting does.
        var large = found.Count(ChangesHere) > Shown && found.Take(Shown).All(ChangesHere)
            ? found.Where(entry => !ChangesHere(entry)).OrderByDescending(Match).ThenByDescending(entry => entry.Key.Length == 0).FirstOrDefault() : null;
        return large is null ? [.. found.Take(Shown)] : [.. found.Take(Shown - 1), large];
    }

    // The setting by the name it has without its page around it, and with more words people look for it with.
    private static SettingSearchEntry Named(SettingSearchEntry entry) => KindOf(entry.Category, entry.Key) switch
    {
        FlyoutSettingKind.DictationView => entry with { Label = Loc.T("Display while dictating"), Keywords = $"{entry.Keywords} display {entry.Label}" },
        FlyoutSettingKind.Autostart => entry with { Keywords = entry.Keywords + " " + Loc.T("autostart startup") },
        _ when entry.Category == "Shortcuts" => entry with { Keywords = entry.Keywords + " hotkeys" },
        _ => entry
    };

    /// <summary>
    /// The models that can be used right away: each one on this PC, and one entry for a service, which uses the model
    /// chosen for it. The page with the models shows the same.
    /// </summary>
    /// <param name="name">What the user calls a model.</param>
    /// <param name="active">The provider and the model in use, or null while none is ready.</param>
    internal static IReadOnlyList<FlyoutChoice> Models(IEnumerable<DictationProviderOption> providers, Func<DictationProviderOption, ContentLocality> locality,
        Func<DictationProviderOption, DictationModelOption, string> name, (string Provider, string Model)? active)
    {
        List<(FlyoutChoice Choice, bool Local, string Provider)> found = [];
        foreach (var provider in providers.Where(provider => provider is { Enabled: true, Refusal: null }))
        {
            var place = locality(provider);
            var service = PluginTexts.Name(provider.PluginId, provider.Name);
            var detail = ModelTexts.Detail(new(true, place));
            var used = provider.Id == active?.Provider ? active?.Model : null;
            if (place == ContentLocality.Local)
                found.AddRange(provider.Usable(local: true).Select(model =>
                    (new FlyoutChoice(Id(provider.Id, model.Id), name(provider, model), detail, "desktop", used is not null && model.IsNamed(used)), true, service)));
            else if (provider.PreferredModelId is { } preferred)
                found.Add((new(Id(provider.Id, preferred), service, detail, "cloud", used is not null), false, service));
        }
        // Two plugins can bring the same model along.
        var twice = found.GroupBy(item => item.Choice.Title).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return [.. found.OrderByDescending(item => item.Local).Select(item => !item.Local || !twice.Contains(item.Choice.Title) ? item.Choice
            : item.Choice with { Detail = item.Provider + ", " + Loc.T("on this PC") })];
    }

    /// <summary>The provider and the model of a choice from <see cref="Models"/>.</summary>
    internal static (string Provider, string Model) ModelOf(string id) => id.Split('\n', 2) is [var provider, var model] ? (provider, model) : (id, "");
    private static string Id(string provider, string model) => provider + "\n" + model;

    /// <summary>The model that writes for the workflows, or why none does. The page with the models says the same.</summary>
    /// <param name="writer">What the model that writes is called, or null while none can.</param>
    /// <param name="issue">Why the chosen one cannot write, or null when there is nothing to say.</param>
    internal static FlyoutSettingView TextModel(string? writer, bool loading, string? issue) => new(writer ?? (loading ? Loc.T("Getting ready…")
        : issue ?? string.Concat(ModelTexts.Writer(null, ContentLocality.Unknown, false).Select(words => words.Text))), []);

    /// <summary>What shows while the user dictates.</summary>
    internal static FlyoutSettingView DictationView(OverlayMode mode)
    {
        FlyoutChoice[] choices = [.. DictationDisplays.All.Select(display => new FlyoutChoice(display.Mode.ToString(), display.Name, display.Detail, display.Icon, display.Mode == mode))];
        return new(choices.FirstOrDefault(choice => choice.Current)?.Title ?? "", choices);
    }

    /// <summary>Whether TypeWhisper starts with Windows.</summary>
    /// <param name="outcome">What Windows and the policy said, or null while they were not asked.</param>
    /// <param name="unsaved">Whether the last attempt to remember what the user chose failed.</param>
    internal static FlyoutSettingView Autostart(StartupPolicyOutcome? outcome, bool unsaved = false)
    {
        if (outcome is null) return new("", []);
        // Windows may still start it, so neither value would be true.
        if (outcome.State.Unknown) return new("", [], AutostartNote(outcome) ?? "");
        var on = outcome.State.IsEnabled;
        var view = new FlyoutSettingView(on ? Loc.T("On") : Loc.T("Off"),
            [new(On, Loc.T("On"), Loc.T("Open TypeWhisper when you sign in to Windows."), "", on), new("off", Loc.T("Off"), "", "", !on)],
            AutostartNote(outcome) ?? "") { Unsaved = unsaved };
        return outcome.Locked || !outcome.State.CanChange ? view.Locked(view.Note) : view;
    }

    /// <summary>What went wrong or is decided elsewhere, or null when there is nothing to say.</summary>
    internal static string? AutostartNote(StartupPolicyOutcome outcome) => outcome.State.Error ?? outcome.LockReason ?? outcome.Notice;

    /// <summary>The keys of a shortcut, or that it has none.</summary>
    /// <param name="problem">Why saved keys do not work, or null. That names them too, so it follows only the keys that do work.</param>
    internal static FlyoutSettingView Shortcut(string value, Func<int, char?>? layout = null, ShortcutProblem? problem = null) => problem is null
        ? new(ShortcutRules.Split(value) is { Length: > 0 } ? Keys(value, layout) : Loc.T("Not set"), [])
        : new(problem.Working.Length == 0 ? problem.Reason : Keys(problem.Working, layout) + "\n" + problem.Reason, []) { Problem = true };

    private static string Keys(string value, Func<int, char?>? layout) => string.Join(", ", ShortcutRules.Split(value).Select(chord => ShortcutKeys.Display(chord, layout)));
}

/// <summary>
/// Where the user is in the small window: in the list of the search, or one step further in a setting. The search field
/// names the setting then, and typing leads back to the search.
/// </summary>
internal sealed class FlyoutSteps
{
    private string _query = "";
    private int _choice;

    /// <summary>What the search field holds as far as the window knows. A change reported for the same text is its own.</summary>
    internal string Text { get; private set; } = "";
    /// <summary>The setting that is open, or null in the list.</summary>
    internal string? Setting { get; private set; }
    /// <summary>Whether a choice is being applied. Until it is, no other one is taken.</summary>
    internal bool Choosing { get; private set; }

    /// <summary>The window opens or closes. A choice that still runs goes on, but nothing waits for it.</summary>
    internal void Reset() { Leave(); Text = _query = ""; }

    /// <summary>One step further, into a setting.</summary>
    internal void Open(string setting, string title)
    {
        if (Setting is null) _query = Text;
        Leave();
        Setting = setting; Text = title;
    }

    /// <summary>One step back, to what the user had searched for.</summary>
    /// <returns>The setting the user was in, or null when there is no step back.</returns>
    internal string? Back()
    {
        if (Setting is not { } setting) return null;
        Leave();
        Text = _query;
        return setting;
    }

    /// <summary>The text of the search field changed.</summary>
    /// <returns>Whether the user typed it, so the list has to follow.</returns>
    internal bool Typed(string text)
    {
        if (text == Text) return false;
        Leave();
        Text = text;
        return true;
    }

    /// <summary>Applies a choice, or does nothing while another one is applied.</summary>
    /// <param name="apply">Applies it and returns why it did not work, or null.</param>
    /// <returns>Whether it was tried, why it did not work, and whether the user still waits for it in this setting.</returns>
    internal async Task<(bool Tried, string? Error, bool Waiting)> ChooseAsync(Func<Task<string?>> apply)
    {
        if (Choosing) return (false, null, false);
        Choosing = true;
        var choice = ++_choice;
        try { return (true, await apply(), choice == _choice); }
        finally { if (choice == _choice) Choosing = false; }
    }

    private void Leave() { Setting = null; Choosing = false; _choice++; }
}
