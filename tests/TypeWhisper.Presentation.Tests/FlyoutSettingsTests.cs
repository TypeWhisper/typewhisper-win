using TypeWhisper.Core;
using TypeWhisper.Core.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class FlyoutSettingsTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public FlyoutSettingsTests() => Loc.Use("en");
    public void Dispose() => Loc.Use(_language);

    [Theory]
    [InlineData("Start", "DictationModel", (int)FlyoutSettingKind.Model)]
    [InlineData("Text models", "DefaultTextModel", (int)FlyoutSettingKind.TextModel)]
    [InlineData("Appearance", SettingsPlaces.DisplayStyle, (int)FlyoutSettingKind.DictationView)]
    [InlineData("Start", "AutostartEnabled", (int)FlyoutSettingKind.Autostart)]
    [InlineData("Shortcuts", "MainDictationHotkeys", (int)FlyoutSettingKind.Shortcut)]
    [InlineData("Shortcuts", "RecorderToggleHotkeys", (int)FlyoutSettingKind.Shortcut)]
    // Everything else only opens the large window, also what stands on the same pages.
    [InlineData("Shortcuts", "", null)]
    [InlineData("Shortcuts", "Mode", null)]
    [InlineData("Shortcuts", "CancellationBehavior", null)]
    [InlineData("Models", "", null)]
    [InlineData("Appearance", "LiveTextToggle", null)]
    [InlineData("General", "UiLanguage", null)]
    [InlineData("Advanced", "ModelAutoUnloadSeconds", null)]
    public void OnlyFiveKindsOfSettingsShowTheirValue(string category, string key, int? kind) =>
        Assert.Equal((FlyoutSettingKind?)kind, FlyoutSettings.KindOf(category, key));

    // The search index belongs to the large window. Another key there would silently lead back to that window.
    [Theory]
    [InlineData("SettingsCatalog.Fields.cs", "new(SettingsPlaces.Start, \"DictationModel\"")]
    [InlineData("SettingsCatalog.Fields.cs", "Toggle(SettingsPlaces.Start, \"AutostartEnabled\"")]
    [InlineData("SettingsCatalog.Fields.cs", "Text(\"Shortcuts\", \"MainDictationHotkeys\"")]
    [InlineData("SettingsCatalog.Fields.cs", "new(\"Appearance\", SettingsPlaces.DisplayStyle")]
    [InlineData("SettingsCatalog.Fields.cs", "new(SettingsPlaces.TextModels, \"DefaultTextModel\"")]
    public void TheSearchStillKnowsTheseSettings(string file, string entry) => Assert.Contains(entry, Source(file), StringComparison.Ordinal);

    // Enter opens the first hit, so it has to be the one that people mean and can change right there.
    [Theory]
    [InlineData("en", "Display", "Display while dictating|Set up the display")]
    [InlineData("de", "Anzeige", "Anzeige beim Diktieren|Anzeige einrichten")]
    [InlineData("de", "Display", "Anzeige beim Diktieren")]
    [InlineData("en", "Model", "Dictation model|Models|Unload idle models")]
    [InlineData("de", "Modell", "Diktatmodell|Modelle|Inaktive Modelle entladen")]
    [InlineData("en", "Shortcut", "Main dictation|Cancel processing|Push to talk|Toggle recording|Hold to record|All shortcuts")]
    [InlineData("de", "Kürzel", "Hauptdiktat|Verarbeitung abbrechen|Push-to-Talk|Aufnahme umschalten|Zum Aufnehmen halten|Alle Tastenkürzel")]
    [InlineData("de", "Shortcut", "Hauptdiktat|Verarbeitung abbrechen|Push-to-Talk|Aufnahme umschalten|Zum Aufnehmen halten|Alle Tastenkürzel")]
    [InlineData("en", "Autostart", "Start with Windows")]
    [InlineData("de", "Autostart", "Mit Windows starten")]
    // The page of the large window calls the display while dictating by another name.
    [InlineData("en", "Style", "Display while dictating")]
    [InlineData("de", "Stil", "Anzeige beim Diktieren")]
    // A name that fits better comes before the order of the page.
    [InlineData("en", "Recording", "Toggle recording|Cancel processing")]
    [InlineData("en", "Workflow", "Workflow palette|Cancel processing")]
    public void WhatTheSmallWindowChangesComesFirst(string language, string query, string first)
    {
        var found = Find(language, query);
        var names = first.Split('|');
        Assert.Equal(names, found.Take(names.Length).Select(entry => entry.Label));
        Assert.InRange(found.Count, names.Length, FlyoutSettings.Shown);
    }

    [Theory]
    [InlineData("en", "All shortcuts", "Shortcuts", "Main dictation")]
    [InlineData("en", "  all   shortcuts ", "Shortcuts", "Main dictation")]
    [InlineData("de", "Alle Tastenkürzel", "Shortcuts", "Hauptdiktat")]
    public void AnotherSettingWithExactlyThisNameStaysFirst(string language, string query, string page, string second)
    {
        var found = Find(language, query);
        Assert.Equal((page, ""), (found[0].Category, found[0].Key));
        Assert.Equal(second, found[1].Label);
        Assert.Equal(FlyoutSettingKind.Shortcut, FlyoutSettings.KindOf(found[1].Category, found[1].Key));
    }

    // The page is called Recordings now. Whoever looks for its old name still finds it beside the shortcut.
    [Fact]
    public void TheOldNameOfThePageLeadsToTheShortcutAndThePage() =>
        Assert.Equal([("Shortcuts", "RecorderToggleHotkeys"), ("Recorder", "")], Find("en", "Recorder").Take(2).Select(entry => (entry.Category, entry.Key)));

    [Theory]
    // More to change than there is room for: the last line leads to the large window.
    [InlineData(7, new[] { "Volume", "Keys page" }, "Key 1|Key 2|Key 3|Key 4|Key 5|Keys page")]
    [InlineData(7, new[] { "Volume", "Volume 2" }, "Key 1|Key 2|Key 3|Key 4|Key 5|Volume")]
    [InlineData(7, new[] { "Volume page", "Any sound" }, "Key 1|Key 2|Key 3|Key 4|Key 5|Any sound")]
    [InlineData(7, new string[0], "Key 1|Key 2|Key 3|Key 4|Key 5|Key 6")]
    // Everything to change fits.
    [InlineData(6, new[] { "Volume", "Keys page" }, "Key 1|Key 2|Key 3|Key 4|Key 5|Key 6")]
    [InlineData(5, new[] { "Volume", "Volume 2" }, "Key 1|Key 2|Key 3|Key 4|Key 5|Volume")]
    [InlineData(2, new[] { "Volume", "Volume 2" }, "Key 1|Key 2|Volume|Volume 2")]
    // The way to the large window is there already.
    [InlineData(7, new[] { "Volume", "Any" }, "Any|Key 1|Key 2|Key 3|Key 4|Key 5")]
    public void TheLastLineLeadsToTheLargeWindowWhenMoreCanBeChangedThanFits(int here, string[] others, string expected)
    {
        var entries = Enumerable.Range(1, here).Select(number => new SettingSearchEntry("Shortcuts", "Hotkey" + number, "Key " + number, "any", ""))
            .Concat(others.Select(name => new SettingSearchEntry("Audio", name.EndsWith("page", StringComparison.Ordinal) || name == "Any" ? "" : name, name, "any", "")));
        Assert.Equal(expected.Split('|'), FlyoutSettings.Find(entries, "any").Select(entry => entry.Label));
    }

    [Theory]
    [InlineData("en", "Display")]
    [InlineData("en", "Model")]
    [InlineData("de", "Anzeige")]
    [InlineData("de", "Modell")]
    [InlineData("de", "Audio")]
    public void TheOtherSettingsKeepTheOrderOfTheLargeWindow(string language, string query)
    {
        var found = Find(language, query);
        static bool OpensLarge(SettingSearchEntry entry) => FlyoutSettings.KindOf(entry.Category, entry.Key) is null or FlyoutSettingKind.TextModel;
        var others = found.Where(OpensLarge).ToArray();
        Assert.NotEmpty(others);
        Assert.Equal(SettingsSearchIndex.Find(Entries(language), query).Where(OpensLarge).Take(others.Length), others);
        Assert.Equal(found.Count - others.Length, found.TakeWhile(entry => !OpensLarge(entry)).Count());
    }

    [Theory]
    [InlineData("en", "")]
    [InlineData("en", "  ")]
    [InlineData("en", "nothing is called this")]
    public void NothingIsFoundWithoutAMatch(string language, string query) => Assert.Empty(Find(language, query));

    // Enter runs the first hit. Whoever looks for a shortcut must not turn all of them off with that.
    [Theory]
    [InlineData("de", "Kürzel", "Hauptdiktat", "Diktat-Tastenkürzel pausieren")]
    [InlineData("de", "Tastenkürzel", "Hauptdiktat", "Diktat-Tastenkürzel pausieren")]
    [InlineData("en", "Hotkey", "Main dictation", "Pause dictation hotkeys")]
    [InlineData("en", "hotkeys", "Main dictation", "Pause dictation hotkeys")]
    // The name of a setting starts like that of the command.
    [InlineData("de", "Diktat", "Diktatmodell", "Diktat-Tastenkürzel pausieren")]
    [InlineData("de", "dik", "Diktatmodell", "Diktat-Tastenkürzel pausieren")]
    [InlineData("en", "Dictation", "Dictation model", "Pause dictation hotkeys")]
    [InlineData("en", "Shortcut", "Main dictation", null)]
    [InlineData("de", "Shortcut", "Hauptdiktat", null)]
    [InlineData("de", "Hotkey", "Hauptdiktat", null)]
    public void PausingTheShortcutsComesBelowTheShortcuts(string language, string query, string first, string? last)
    {
        var (above, settings, below) = List(language, query);
        Assert.Empty(above);
        Assert.Equal(first, settings[0]);
        Assert.Equal(last is null ? [] : [last], below);
    }

    [Theory]
    // Its own name is typed.
    [InlineData("de", "Diktat-T", "Diktat-Tastenkürzel pausieren")]
    [InlineData("en", "Pause", "Pause dictation hotkeys")]
    [InlineData("en", " pause dictation h", "Pause dictation hotkeys")]
    // Nothing that can be changed here fits.
    [InlineData("de", "Pause", "Diktat-Tastenkürzel pausieren")]
    [InlineData("de", "pausieren", "Diktat-Tastenkürzel pausieren")]
    // Every other command stays above a setting that can be changed.
    [InlineData("de", "Recorder", "Recorder starten")]
    [InlineData("en", "Recorder", "Start recorder")]
    [InlineData("de", "Transkription einfügen", "Letzte Transkription einfügen")]
    [InlineData("en", "Paste last", "Paste last transcription")]
    public void CommandsStayAboveTheSettings(string language, string query, string first)
    {
        var (above, _, below) = List(language, query);
        Assert.Equal(first, above[0]);
        Assert.Empty(below);
    }

    [Theory]
    [InlineData("de", "Kürzel", "Diktat-Tastenkürzel fortsetzen")]
    [InlineData("en", "Hotkey", "Resume dictation hotkeys")]
    public void TurningTheShortcutsOnAgainStaysOnTop(string language, string query, string first)
    {
        var (above, settings, below) = List(language, query, paused: true);
        Assert.Equal([first], above);
        Assert.NotEmpty(settings);
        Assert.Empty(below);
    }

    [Theory]
    [InlineData(" pause d", "Shortcut", true)]
    [InlineData("pause", "Pause key", false)]
    [InlineData("dictation", "Shortcut", false)]
    public void ItsOwnNameBringsTheCommandToTheTopUnlessASettingStartsTheSame(string query, string setting, bool top)
    {
        FlyoutCommand[] pause = [new("Pause dictation hotkeys", "", () => { }, AfterSettings: true)];
        var (above, below) = FlyoutContents.Places(pause, query, [new("Shortcuts", "TestHotkeys", setting, "pause d dictation", "")]);
        Assert.Equal((top ? 1 : 0, top ? 0 : 1), (above.Count, below.Count));
        // A setting that only the large window changes does not count.
        Assert.Single(FlyoutContents.Places(pause, query, [new("Audio", "Pause", setting, "pause d dictation", "")]).Above);
    }

    [Fact]
    public void OnlyTheCommandThatPausesTheShortcutsGoesBelowTheSettings()
    {
        var line = Assert.Single(Source("MainWindow.Flyout.cs").Split('\n'), line => line.Contains("AfterSettings", StringComparison.Ordinal));
        Assert.Contains("Loc.T(\"Pause dictation hotkeys\")", line, StringComparison.Ordinal);
    }

    private static (string[] Above, string[] Settings, string[] Below) List(string language, string query, bool paused = false)
    {
        var settings = Find(language, query);
        FlyoutCommand[] commands =
        [
            new(Loc.T("Settings"), "", () => { }), new(Loc.T("Start recorder"), "", () => { }),
            paused ? new(Loc.T("Resume dictation hotkeys"), "", () => { }) : new(Loc.T("Pause dictation hotkeys"), "", () => { }, "pause", AfterSettings: true),
            new(Loc.T("Paste last transcription"), "", () => { }), new(Loc.T("Copy last transcription"), "", () => { })
        ];
        var (above, below) = FlyoutContents.Places(FlyoutContents.Commands(commands, query), query, settings);
        return ([.. above.Select(command => command.Title)], [.. settings.Select(entry => entry.Label)], [.. below.Select(command => command.Title)]);
    }

    private static IReadOnlyList<SettingSearchEntry> Find(string language, string query) => FlyoutSettings.Find(Entries(language), query);

    // The names of some settings are read once. The other tests expect them in English, so they are translated here.
    private static SettingSearchEntry[] Entries(string language)
    {
        _ = SettingsCatalog.SearchEntries.Count();
        Loc.Use(language);
        return [.. SettingsCatalog.SearchEntries.Select(entry => entry with { Label = Loc.T(entry.Label), Description = Loc.T(entry.Description) })];
    }

    [Theory]
    [InlineData("Gemma 3 4B", false, null, "Gemma 3 4B")]
    // The model in use goes on writing while another one loads.
    [InlineData("Gemma 3 4B", true, null, "Gemma 3 4B")]
    [InlineData(null, true, null, "Getting ready…")]
    [InlineData(null, false, "The selected provider is unavailable.", "The selected provider is unavailable.")]
    [InlineData(null, false, null, "No model writes for your workflows yet.")]
    public void TheTextModelShowsItsNameOrWhyNoneWrites(string? writer, bool loading, string? issue, string value)
    {
        var view = FlyoutSettings.TextModel(writer, loading, issue);
        Assert.Equal(value, view.Value);
        // It is chosen in the large window.
        Assert.Empty(view.Choices);
    }

    private static DictationProviderOption Provider(string id, bool cloud, string? selected, params DictationModelOption[] models) => new(id, id, id, true, true, cloud, selected, models);

    private static IReadOnlyList<FlyoutChoice> Models((string, string)? active, params DictationProviderOption[] providers) => FlyoutSettings.Models(providers,
        provider => !provider.Cloud ? ContentLocality.Local : provider.Id == "Own server" ? ContentLocality.Configurable : ContentLocality.Cloud, (_, model) => model.Name, active);

    [Fact]
    public void OnlyModelsThatWorkRightAwayAreOffered()
    {
        var choices = Models(("Local", "parakeet"),
            Provider("Groq", true, "turbo", new("large", "Whisper Large", true), new("turbo", "Whisper Turbo", true)),
            Provider("Local", false, "parakeet", new("parakeet", "Parakeet TDT 0.6B", true), new("canary", "Canary 180M Flash", true), new("granite", "Granite", false)),
            Provider("Off", false, null, new DictationModelOption("a", "A", true)) with { Enabled = false },
            Provider("Without key", true, null, new DictationModelOption("b", "B", true)) with { Configured = false },
            Provider("Refused", true, null, new DictationModelOption("c", "C", true)) with { Refusal = "Your organization does not allow this." },
            Provider("Not downloaded", false, null, new DictationModelOption("d", "D", false)));
        // Those on this PC come first. A service is one line, as on the page with the models.
        Assert.Equal(["Parakeet TDT 0.6B", "Canary 180M Flash", "Groq"], choices.Select(choice => choice.Title));
        Assert.Equal([true, false, false], choices.Select(choice => choice.Current));
        Assert.Equal(["On this PC", "On this PC", "In the cloud, your recording leaves this PC"], choices.Select(choice => choice.Detail));
        Assert.Equal(("Local", "canary"), FlyoutSettings.ModelOf(choices[1].Id));
        // The service uses the model that was chosen for it, not its first one.
        Assert.Equal(("Groq", "turbo"), FlyoutSettings.ModelOf(choices[2].Id));
    }

    [Fact]
    public void ADownloadedModelIsOfferedBeforeItWasEverChosen()
    {
        // Voxtral (Local) and GigaAM count as set up only once their model was chosen. The page with the models calls it ready before that.
        var voxtral = Provider("Voxtral (Local)", false, null, new("voxtral", "Voxtral Mini 3B", true), new("other", "Not downloaded", false)) with { Configured = false };
        var groq = Provider("Groq", true, null, new DictationModelOption("turbo", "Whisper Turbo", true)) with { Configured = false };
        var choice = Assert.Single(Models(("Local", "parakeet"), voxtral, groq));
        Assert.Equal(("Voxtral Mini 3B", false), (choice.Title, choice.Current));
        Assert.Equal(("Voxtral (Local)", "voxtral"), FlyoutSettings.ModelOf(choice.Id));
        // Turned off or not allowed, it cannot be used.
        Assert.Empty(Models(null, voxtral with { Enabled = false }, voxtral with { Refusal = "Your organization does not allow this." }));
    }

    [Fact]
    public void TheModelInUseIsMarkedWhateverItWasCalledBefore()
    {
        var groq = Provider("Groq", true, "turbo", new DictationModelOption("turbo", "Whisper Turbo", true));
        var local = Provider("Local", false, "new", new DictationModelOption("new", "Parakeet", true) { FormerIds = ["old"] });
        Assert.Equal([false, true], Models(("Groq", "turbo"), groq, local).Select(choice => choice.Current));
        Assert.Equal([true, false], Models(("Local", "old"), groq, local).Select(choice => choice.Current));
        // Without a ready model nothing is in use, so every line can be chosen.
        Assert.All(Models(null, groq, local), choice => Assert.False(choice.Current));
        Assert.Empty(Models(null));
    }

    [Fact]
    public void ServersOfTheUserAreNotCalledCloud() =>
        Assert.Equal("Where you set it up", Assert.Single(Models(null, Provider("Own server", true, null, new DictationModelOption("x", "X", true)))).Detail);

    [Fact]
    public void TheSameModelFromTwoPluginsSaysWhichPlugin()
    {
        var choices = Models(null, Provider("One", false, null, new("p", "Parakeet", true), new("c", "Canary", true)), Provider("Two", false, null, new DictationModelOption("p", "Parakeet", true)));
        Assert.Equal(["One, on this PC", "On this PC", "Two, on this PC"], choices.Select(choice => choice.Detail));
        Assert.Equal(3, choices.Select(choice => choice.Id).Distinct().Count());
    }

    [Fact]
    public void ALockedSettingSaysWhyAndOffersNothingElse()
    {
        var view = FlyoutSettings.DictationView(OverlayMode.Minimal).Locked("Managed by your organization");
        Assert.Equal("Minimal", Assert.Single(view.Choices).Title);
        Assert.Equal("Managed by your organization", view.Note);
    }

    [Fact]
    public void EveryDictationViewCanBeChosen()
    {
        foreach (var mode in Enum.GetValues<OverlayMode>())
        {
            var view = FlyoutSettings.DictationView(mode);
            var current = Assert.Single(view.Choices, choice => choice.Current);
            Assert.Equal(mode, Enum.Parse<OverlayMode>(current.Id));
            Assert.Equal(current.Title, view.Value);
            Assert.Equal(Enum.GetValues<OverlayMode>().Length, view.Choices.Count);
        }
    }

    [Fact]
    public void AutostartFollowsWindowsAndThePolicy()
    {
        // Nobody has asked Windows yet, so neither value is claimed.
        Assert.Equal(new("", []), FlyoutSettings.Autostart(null));

        var on = FlyoutSettings.Autostart(new(new(true, true, null), false, null));
        Assert.Equal(("On", ""), (on.Value, on.Note));
        Assert.Equal([true, false], on.Choices.Select(choice => choice.Current));
        Assert.Equal(FlyoutSettings.On, on.Choices[0].Id);

        var managed = FlyoutSettings.Autostart(new(new(true, true, null), true, "Managed by your organization"));
        Assert.Equal(("On", "Managed by your organization"), (managed.Value, managed.Note));
        Assert.Equal("On", Assert.Single(managed.Choices).Title);

        var refused = FlyoutSettings.Autostart(new(new(false, false, "Windows does not allow it."), false, null));
        Assert.Equal(("Off", "Windows does not allow it."), (refused.Value, refused.Note));
        Assert.Equal("Off", Assert.Single(refused.Choices).Title);

        // A choice that was not recorded can still be made again.
        var notRecorded = FlyoutSettings.Autostart(new(new(true, true, null), false, null, "Not saved."));
        Assert.Equal((2, "Not saved."), (notRecorded.Choices.Count, notRecorded.Note));
    }

    [Fact]
    public async Task AutostartCanBeChosenAgainUntilTheChoiceIsSaved()
    {
        var folder = Directory.CreateTempSubdirectory("typewhisper-flyout-");
        try
        {
            // A file is where the folder has to be, so nothing can be saved there.
            var blocked = Path.Join(folder.FullName, "state");
            await File.WriteAllTextAsync(blocked, "");
            var store = new StartupPolicyStore(Path.Join(blocked, "startup-policy.json"));
            var startup = new StartupPolicyReconciler(new NoRegistration(), store);
            FlyoutSettingView Read() => FlyoutSettings.Autostart(new(new(true, true, null), false, null), store.Error is not null);
            Assert.False(startup.RecordUserChoice(true));

            // Windows already starts TypeWhisper, but the choice can be made again.
            var failed = Read();
            Assert.Equal([true, true], failed.Choices.Select(failed.Applies));
            Assert.Equal([true, false], failed.Choices.Select(choice => choice.Current));

            File.Delete(blocked);
            Assert.True(startup.RecordUserChoice(true));
            Assert.True(store.Current.UserChoice);
            var saved = Read();
            Assert.Equal([false, true], saved.Choices.Select(saved.Applies));
            // The window draws a setting again only when its view changed.
            Assert.NotEqual(failed, saved);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void NothingIsChosenAgainWhereTheOrganizationDecides()
    {
        var managed = FlyoutSettings.Autostart(new(new(true, true, null), true, "Managed by your organization"), unsaved: true);
        Assert.False(managed.Applies(Assert.Single(managed.Choices)));
    }

    private sealed class NoRegistration : IStartupRegistration
    {
        public Task<StartupRegistrationState> ReadAsync() => throw new NotSupportedException();
        public Task<StartupRegistrationState> SetEnabledAsync(bool enabled) => throw new NotSupportedException();
    }

    [Fact]
    public void AnUnreadableStartWithWindowsIsNotShownAsOff()
    {
        var view = FlyoutSettings.Autostart(new(new(false, false, "Could not be read.", Unknown: true), false, null));
        Assert.Equal(("", "Could not be read."), (view.Value, view.Note));
        Assert.Empty(view.Choices);
    }

    [Theory]
    [InlineData("", "Not set")]
    [InlineData("Ctrl+Shift+Space", "Ctrl + Shift + Space")]
    [InlineData("Ctrl+Shift+Space,F9", "Ctrl + Shift + Space, F9")]
    public void AShortcutShowsAllItsKeys(string value, string shown) => Assert.Equal(shown, FlyoutSettings.Shortcut(value).Value);

    [Fact]
    public void ViewsWithTheSameContentAreEqual()
    {
        // The window draws a setting again only when something changed, so the selection stays.
        Assert.Equal(FlyoutSettings.DictationView(OverlayMode.Overlay), FlyoutSettings.DictationView(OverlayMode.Overlay));
        Assert.NotEqual(FlyoutSettings.DictationView(OverlayMode.Overlay), FlyoutSettings.DictationView(OverlayMode.Minimal));
        Assert.NotEqual(FlyoutSettings.DictationView(OverlayMode.Overlay), FlyoutSettings.DictationView(OverlayMode.Overlay) with { Note = "x" });
    }

    [Fact]
    public void OneStepBackLeadsToWhatWasSearched()
    {
        var steps = new FlyoutSteps();
        Assert.True(steps.Typed("mod"));
        Assert.Null(steps.Back());
        steps.Open("model", "Dictation model");
        Assert.Equal(("model", "Dictation model"), (steps.Setting, steps.Text));
        Assert.Equal("model", steps.Back());
        Assert.Equal((null, "mod"), (steps.Setting, steps.Text));
        // The next step back is not here any more: the window closes.
        Assert.Null(steps.Back());
    }

    [Fact]
    public void WindowsReportsAChangeOfTheFieldLate()
    {
        var steps = new FlyoutSteps();
        steps.Typed("mod");
        steps.Open("model", "Dictation model");
        // The report for the name the window put into the field must not lead back to the list.
        Assert.False(steps.Typed("Dictation model"));
        Assert.Equal("model", steps.Setting);
        // Typing does.
        Assert.True(steps.Typed("k"));
        Assert.Equal((null, "k"), (steps.Setting, steps.Text));
        steps.Reset();
        Assert.False(steps.Typed(""));
    }

    [Fact]
    public async Task OnlyOneChoiceIsAppliedAtATime()
    {
        var steps = new FlyoutSteps();
        steps.Open("model", "Dictation model");
        var loading = new TaskCompletionSource<string?>();
        var calls = 0;
        var first = steps.ChooseAsync(() => { calls++; return loading.Task; });
        Assert.True(steps.Choosing);
        Assert.False((await steps.ChooseAsync(() => { calls++; return Task.FromResult<string?>(null); })).Tried);
        loading.SetResult(null);
        Assert.Equal((true, null, true), await first);
        Assert.Equal(1, calls);
        Assert.False(steps.Choosing);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("The model could not be loaded.")]
    public async Task AChoiceThatEndsLaterDoesNotMoveTheUser(string? error)
    {
        var steps = new FlyoutSteps();
        steps.Open("model", "Dictation model");
        var loading = new TaskCompletionSource<string?>();
        var first = steps.ChooseAsync(() => loading.Task);
        steps.Back();
        steps.Open("autostart", "Start with Windows");
        var second = steps.ChooseAsync(() => Task.FromResult<string?>("Not saved."));
        Assert.Equal((true, "Not saved.", true), await second);
        loading.SetResult(error);
        // What went wrong is still told, but the user stays where they are.
        Assert.Equal((true, error, false), await first);
        Assert.Equal("autostart", steps.Setting);
        Assert.False(steps.Choosing);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NobodyWaitsForAChoiceInASettingTheyLeft(bool closed)
    {
        var steps = new FlyoutSteps();
        steps.Open("model", "Dictation model");
        var loading = new TaskCompletionSource<string?>();
        var first = steps.ChooseAsync(() => loading.Task);
        if (closed) steps.Reset(); else steps.Back();
        steps.Open("autostart", "Start with Windows");
        loading.SetResult(null);
        Assert.False((await first).Waiting);
        Assert.Equal("autostart", steps.Setting);
    }

    [Fact]
    public async Task AFailedChoiceLeavesRoomForTheNextOne()
    {
        var steps = new FlyoutSteps();
        steps.Open("model", "Dictation model");
        await Assert.ThrowsAsync<InvalidOperationException>(() => steps.ChooseAsync(() => throw new InvalidOperationException()));
        Assert.False(steps.Choosing);
        Assert.True((await steps.ChooseAsync(() => Task.FromResult<string?>(null))).Waiting);
    }

    private static string Source(string file)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (Path.Join(folder.FullName, "src", "TypeWhisper.WinUI", file) is var path && File.Exists(path)) return File.ReadAllText(path);
        throw new FileNotFoundException(file);
    }
}
