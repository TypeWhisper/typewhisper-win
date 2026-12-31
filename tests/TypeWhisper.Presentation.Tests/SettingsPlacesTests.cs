using Xunit;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class SettingsPlacesTests
{
    [Fact]
    public void EveryPageHasOnePlace()
    {
        var pages = SettingsPlaces.Tiles.Concat(SettingsPlaces.Topics.SelectMany(topic => topic.Places)).SelectMany(place => place.Pages).ToArray();
        Assert.Equal(pages.Distinct(), pages);
        Assert.Equal(4, SettingsPlaces.Tiles.Count);
        Assert.Equal(4, SettingsPlaces.Topics.Count);
        Assert.Equal(13, SettingsPlaces.Topics.Sum(topic => topic.Places.Length));
        Assert.All(pages, page => Assert.True(SettingsPlaces.Has(page), page));
    }

    [Fact]
    public void EverySearchResultLeadsToAPageOfTheWindow()
    {
        var entries = SettingsCatalog.SearchEntries.ToArray();
        Assert.NotEmpty(entries);
        Assert.All(entries, entry => Assert.True(SettingsPlaces.Has(entry.Category), $"{entry.Label}: {entry.Category}"));
        // No entry names a page that its row has left, and none is in the list twice.
        Assert.All(entries, entry => Assert.Equal(entry.Category, SettingsPlaces.PageOfRow(entry.Category, entry.Key)));
        Assert.Empty(entries.GroupBy(entry => (entry.Category, entry.Key, entry.Label)).Where(group => group.Count() > 1).Select(group => group.Key));
    }

    [Fact]
    public void EveryPlaceIsFoundByItsName()
    {
        foreach (var place in SettingsPlaces.Topics.SelectMany(topic => topic.Places))
            Assert.Contains(SettingsSearchIndex.Find(SettingsCatalog.SearchEntries, Loc.T(place.Name)), entry => SettingsPlaces.PageOf(entry.Category) is var page && place.Pages.Contains(page));
    }

    // People look for the pages by the names they had before.
    [Fact]
    public void WhatHearsAndWhatWritesAreTabsOfOnePage()
    {
        Assert.Equal(["Models", SettingsPlaces.TextModels], SettingsPlaces.Tabs("Models"));
        Assert.Equal(["Dictation", "Workflows"], SettingsPlaces.Tabs("Models").Select(SettingsPlaces.Tab));
        Assert.All(SettingsPlaces.Tabs("Models"), page => Assert.Equal("Models", SettingsPlaces.Name(page)));
        // The window and its back button name the page as its head does, whichever tab is open.
        Assert.All(SettingsPlaces.Tabs("Dictionary"), page => Assert.Equal("Words", SettingsPlaces.Title(page)));
        // Links from before name the page that had both.
        Assert.Equal(SettingsPlaces.TextModels, SettingsPlaces.PageOfRow("Models", "DefaultTextModel"));
        // Other tabs keep the names of their pages.
        Assert.Equal("Snippets", SettingsPlaces.Tab("Snippets"));
    }

    [Theory]
    [InlineData("General", "General")]
    [InlineData("Speech recognition", "Dictation")]
    [InlineData("Speech recognition", SettingsPlaces.Start)]
    [InlineData("Speech recognition", "Models")]
    [InlineData("Microphone & sound", "Audio")]
    [InlineData("Display", "Appearance")]
    [InlineData("Advanced", "Advanced")]
    [InlineData("Account & about", "Account & about")]
    [InlineData("Files & recovery", "Files & recovery")]
    [InlineData("Dictation view", "Appearance")]
    [InlineData("Standard", "Appearance")]
    [InlineData("Compact", "Appearance")]
    [InlineData("Profile", "Appearance")]
    [InlineData("diagnostics", "Advanced")]
    [InlineData("statistics", "Statistics")]
    [InlineData("backup", "Sync & backup")]
    public void OldNamesStillFindTheirPage(string query, string page) =>
        Assert.Contains(SettingsSearchIndex.Find(SettingsCatalog.SearchEntries, query), entry => entry.Category == page);

    [Theory]
    [InlineData("Aussehen", "General")]
    [InlineData("Erscheinungsbild", "General")]
    [InlineData("Textgröße", "Appearance")]
    [InlineData("Kommandozeile", "Advanced")]
    [InlineData("Befehlszeile", "Advanced")]
    [InlineData("Backup", "Sync & backup")]
    [InlineData("Sicherung", "Sync & backup")]
    public void GermanWordsForTheSameThingFindIt(string query, string page)
    {
        // The names of the settings are read once, and the other tests expect them in English.
        _ = SettingsCatalog.SearchEntries.Count();
        var language = Loc.Language;
        try
        {
            Loc.Use("de");
            Assert.Contains(SettingsSearchIndex.Find(SettingsCatalog.SearchEntries, query), entry => entry.Category == page);
        }
        finally { Loc.Use(language); }
    }

    // The first result is selected. What a page was called leads to what people looked for there, and the page is found, too.
    [Theory]
    [InlineData("en", "Speech recognition", "DictationModel", "Dictation")]
    [InlineData("de", "Spracherkennung", "DictationModel", "Dictation")]
    [InlineData("en", "speech rec", "DictationModel", "Dictation")]
    [InlineData("de", "Spracherk", "DictationModel", "Dictation")]
    [InlineData("en", "Microphone & sound", "", "Audio")]
    [InlineData("de", "Mikrofon & Ton", "", "Audio")]
    [InlineData("en", "General", "", "General")]
    [InlineData("de", "Allgemein", "", "General")]
    [InlineData("en", "Display", "", "Appearance")]
    [InlineData("de", "Anzeige", "", "Appearance")]
    [InlineData("en", "Appearance", "", "Appearance")]
    [InlineData("de", "Darstellung", "", "Appearance")]
    [InlineData("ja", "外観", "", "Appearance")]
    [InlineData("ru", "Внешний вид", "", "Appearance")]
    [InlineData("zh-Hans", "外观", "", "Appearance")]
    [InlineData("en", "History & Sync", "", "Privacy")]
    [InlineData("de", "Verlauf & Sync", "", "Privacy")]
    [InlineData("ja", "履歴と同期", "", "Privacy")]
    [InlineData("zh-Hans", "历史记录与同步", "", "Privacy")]
    // In Russian it had the name that the history has now.
    [InlineData("ru", "История", "", "Home")]
    [InlineData("en", "Models", "", "Models")]
    [InlineData("de", "Modelle", "", "Models")]
    [InlineData("en", "Account & about", "", "Account & about")]
    [InlineData("de", "Konto & Info", "", "Account & about")]
    [InlineData("en", "Integrations", "", "Integrations")]
    [InlineData("de", "Integrationen", "", "Integrations")]
    [InlineData("en", "Advanced", "", "Advanced")]
    [InlineData("de", "Erweitert", "", "Advanced")]
    [InlineData("en", "Files & recovery", "DictationRecoveryRetentionDays", "Files & recovery")]
    [InlineData("de", "Dateien & Wiederherstellung", "DictationRecoveryRetentionDays", "Files & recovery")]
    public void AnOldNameSelectsWhatPeopleLookForWithIt(string language, string query, string key, string page) => In(language, entries =>
    {
        var found = SettingsSearchIndex.Find(entries, query);
        Assert.Equal(key, found[0].Key);
        if (key.Length == 0) Assert.Equal(page, found[0].Category);
        Assert.Contains(found, entry => entry.Category == page);
    });

    [Theory]
    [InlineData("de", "Diktat", "DictationModel")]
    [InlineData("en", "Dictation", "DictationModel")]
    [InlineData("de", "Mikrofon", "SelectedMicrophoneDevice")]
    [InlineData("en", "Microphone", "SelectedMicrophoneDevice")]
    // A name that fits better still comes first.
    [InlineData("de", "Diktat-Audio", "SaveHistoryAudio")]
    [InlineData("en", "Keep dictation", "SaveHistoryAudio")]
    public void ASettingOfTheStartPageIsSelectedAmongEquallyGoodOnes(string language, string query, string key) => In(language, entries =>
        Assert.Equal(key, SettingsSearchIndex.Find(entries, query)[0].Key));

    [Fact]
    public void TheSettingsOfTheStartPageComeFirstInItsOrderAndTheRestAsBefore()
    {
        SettingSearchEntry Entry(string page, string key) => new(page, key, "Name " + key, "", "");
        var entries = SettingsPlaces.StartSettings.Reverse().Select(key => Entry(SettingsPlaces.Start, key)).Concat([Entry("B", "1"), Entry("A", "3"), Entry("A", "2")]);
        Assert.Equal([.. SettingsPlaces.StartSettings, "2", "3", "1"], SettingsSearchIndex.Find(entries, "name").Select(entry => entry.Key));
    }

    [Fact]
    public void TheSearchKnowsEverySettingOfTheStartPage()
    {
        Assert.Equal(6, SettingsPlaces.StartSettings.Count);
        Assert.All(SettingsPlaces.StartSettings, key => Assert.Single(SettingsCatalog.SearchEntries, entry => entry.Key == key));
    }

    [Theory]
    [InlineData("en", "Convert numbers to digits")]
    [InlineData("en", "numbers")]
    [InlineData("en", "digits")]
    [InlineData("de", "Zahlen in Ziffern umwandeln")]
    [InlineData("de", "Zahlen")]
    [InlineData("de", "Ziffern")]
    public void FromWhichNumberOnDigitsAreWrittenIsFound(string language, string query) => In(language, entries =>
        Assert.Contains(SettingsSearchIndex.Find(entries, query), entry =>
            entry is { Key: "TranscriptionNumberNormalizationMinimumValue", Category: "Dictation" }));

    [Theory]
    [InlineData("en", "retention")]
    [InlineData("en", "recovery retention")]
    [InlineData("en", "keep recovery")]
    [InlineData("de", "Aufbewahrung")]
    [InlineData("de", "Aufbewahrung der Wiederherstellung")]
    [InlineData("de", "Wiederherstellung")]
    public void HowLongRecoveryAudioStaysIsFound(string language, string query) => In(language, entries =>
        Assert.Contains(SettingsSearchIndex.Find(entries, query), entry => entry.Key == "DictationRecoveryRetentionDays"));

    [Fact]
    public void AnotherNameNeverComesBeforeTheRowThatHasThatName()
    {
        SettingSearchEntry named = new("Z", "a", "Sound", "", ""), other = new("A", "b", "Audio", "", "", AlsoCalled: "Other\nSound"), part = new("A", "c", "Sound check", "", "");
        Assert.Equal(["a", "b", "c"], SettingsSearchIndex.Find([part, other, named], "sound").Select(entry => entry.Key));
        Assert.Equal((3, 2, 1, 0), (SettingsSearchIndex.Match(named, "Sound"), SettingsSearchIndex.Match(other, "Sound"), SettingsSearchIndex.Match(other, "Sou"), SettingsSearchIndex.Match(other, "und")));
    }

    // A result opens its page and goes to the row, which needs the key that the search has.
    [Fact]
    public void EveryResultUnderRecordingsHasARowToGoTo()
    {
        var rows = new[] { "RecorderView.Card.cs", "RecorderView.Watch.cs", "DictationRecoveryView.cs" }
            .SelectMany(file => System.Text.RegularExpressions.Regex.Matches(Source(file), @"(?:new SettingsRow\(|\bTag = )(?:""(\w+)""|SettingsPlaces\.(\w+))"))
            .Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value switch
            {
                nameof(SettingsPlaces.RecorderSources) => SettingsPlaces.RecorderSources,
                nameof(SettingsPlaces.WatchedFolder) => SettingsPlaces.WatchedFolder,
                var other => other
            }).ToHashSet();
        var place = SettingsPlaces.Of("Recorder")!;
        var pages = place.Pages.Concat(place.Behind).ToArray();
        var keys = SettingsCatalog.SearchEntries.Where(entry => pages.Contains(entry.Category) && entry.Key.Length > 0).Select(entry => entry.Key).ToArray();
        Assert.Equal(10, keys.Length);
        Assert.All(keys, key => Assert.Contains(SettingsPlaces.RowOf(key), rows));
    }

    [Theory]
    [InlineData("General", "AutostartEnabled", SettingsPlaces.Start)]
    [InlineData("Dictation", "Mode", "Shortcuts")]
    [InlineData("Audio", "SelectedMicrophoneDevice", SettingsPlaces.Start)]
    [InlineData("Advanced", "ModelAutoUnloadSeconds", SettingsPlaces.Memory)]
    [InlineData("Advanced", "WhisperModeEnabled", "Audio")]
    [InlineData("Dictation", "AutoPaste", "Dictation")]
    [InlineData("Recorder", "Mode", "Recorder")]
    [InlineData("Watch folder", "", "Recorder")]
    [InlineData("General", null, "General")]
    public void OldLinksReachARowOnItsNewPage(string page, string? key, string expected)
    {
        Assert.Equal(expected, SettingsPlaces.PageOfRow(page, key));
        if (key is not null && page != expected) Assert.Contains(SettingsCatalog.SearchEntries, entry => entry.Category == expected && entry.Key == key);
    }

    [Theory]
    [InlineData("StageChoice")]
    [InlineData("standardchoice")]
    [InlineData("CompactChoice")]
    [InlineData("MinimalChoice")]
    public void ALinkToAFormerStyleReachesTheStyles(string key)
    {
        Assert.Equal(SettingsPlaces.DisplayStyle, SettingsPlaces.RowOf(key));
        Assert.Contains(SettingsCatalog.SearchEntries, entry => entry is { Category: "Appearance", Key: SettingsPlaces.DisplayStyle });
        Assert.Equal("OverlayAnchor", SettingsPlaces.RowOf("OverlayAnchor"));
    }

    [Theory]
    [InlineData("plugin:openai", "Integrations")]
    [InlineData(SettingsPlaces.Discover, "Integrations")]
    [InlineData("Models", "Models")]
    public void PagesBehindAPageBelongToIt(string page, string expected) => Assert.Equal(expected, SettingsPlaces.PageOf(page));

    [Fact]
    public void EachStepBackLeadsToThePageBeforeAndTheLastOneToTheStart()
    {
        var trail = new PageTrail<string>();
        Assert.Null(trail.Go("", SettingsPlaces.Start, null));
        Assert.Null(trail.Previous(SettingsPlaces.Start));
        trail.Go(SettingsPlaces.Start, SettingsPlaces.More, "more");
        trail.Go(SettingsPlaces.More, "Integrations", "plugins");
        // Tabs are one page.
        trail.Go("Integrations", SettingsPlaces.Discover, "tab");
        trail.Go(SettingsPlaces.Discover, "plugin:openai", "openai");
        Assert.Equal(SettingsPlaces.Discover, trail.Previous("plugin:openai"));
        Assert.Equal("openai", trail.Go("plugin:openai", SettingsPlaces.Discover, null));
        Assert.Equal("plugins", trail.Go(SettingsPlaces.Discover, SettingsPlaces.More, null));
        Assert.Equal("more", trail.Go(SettingsPlaces.More, SettingsPlaces.Start, null));
        Assert.Null(trail.Previous(SettingsPlaces.Start));
    }

    [Fact]
    public void AStepBackClosesWhatIsOpenBeforeItLeavesThePage()
    {
        var trail = new PageTrail<string>();
        trail.Go("", SettingsPlaces.Start, null);
        Assert.Equal(BackStep.None, trail.Next(SettingsPlaces.Start, searching: false, open: false));
        Assert.Equal(BackStep.Search, trail.Next(SettingsPlaces.Start, searching: true, open: false));
        trail.Go(SettingsPlaces.Start, "Recorder", null);
        // Found settings cover an open recording, and that belongs to the list.
        Assert.Equal(BackStep.Search, trail.Next("Recorder", searching: true, open: true));
        Assert.Equal(BackStep.Inside, trail.Next("Recorder", searching: false, open: true));
        Assert.Equal(BackStep.Page, trail.Next("Recorder", searching: false, open: false));
        Assert.Equal(SettingsPlaces.Start, trail.Previous("Recorder"));
    }

    // Pages where Esc closes something first. The arrow, Alt+Left and the mouse have to know the same ones.
    [Theory]
    [InlineData("\"Home\" => _history?.Editing == true")]
    [InlineData("\"Recorder\" => RecorderView.ShowsText")]
    [InlineData("\"Sync & backup\" => _backup?.ShowsPreview == true")]
    [InlineData("category == \"Workflows\" ? WorkflowsView.IsDetail")]
    public void EveryPageWithAStepOfItsOwnTellsAboutIt(string part) => Assert.Contains(part, Source("MainWindow.SettingsPages.cs"), StringComparison.Ordinal);

    [Fact]
    public void APageOpenedDirectlyLeadsBackToTheStart()
    {
        var trail = new PageTrail<string>();
        trail.Go("", "Home", null);
        Assert.Equal(SettingsPlaces.Start, trail.Previous("Home"));
        trail.Go("Home", "Dictionary", null);
        Assert.Equal("Home", trail.Previous("Dictionary"));
        // The start page ends the way, wherever it was opened from.
        trail.Go("Dictionary", SettingsPlaces.Start, null);
        trail.Go(SettingsPlaces.Start, "Models", null);
        Assert.Equal(SettingsPlaces.Start, trail.Previous("Models"));
    }

    [Fact]
    public void TheStartPageTellsAboutProblemsFirstAndThenAboutNews()
    {
        PlaceNotice plugin = new("Integrations", "A plugin does not work", NoticeMood.Problem), update = new("Account & about", "TypeWhisper 9 is ready", NoticeMood.News),
            premium = new("Premium", "Premium is active", NoticeMood.Plain);
        Assert.Equal((plugin.Text, NoticeMood.Problem), PlaceNotices.Summary([premium, update, plugin]));
        Assert.Equal((update.Text, NoticeMood.News), PlaceNotices.Summary([premium, update]));
        Assert.Equal(NoticeMood.Plain, PlaceNotices.Summary([premium]).Mood);
        Assert.Equal(NoticeMood.Plain, PlaceNotices.Summary([]).Mood);

        // Premium and the account share a row, which shows what matters more.
        Assert.Equal(update, PlaceNotices.Of([premium, update, plugin], SettingsPlaces.Of("Premium")!));
        Assert.Equal(plugin, PlaceNotices.Of([premium, update, plugin], SettingsPlaces.Of("plugin:openai")!));
        Assert.Null(PlaceNotices.Of([premium], SettingsPlaces.Of("Audio")!));
    }

    [Fact]
    public void TheTilesSayWhyThereIsNothing()
    {
        Assert.Equal("Turned off", StartPageCounts.History(12, saves: false));
        Assert.Equal("Nothing yet", StartPageCounts.History(0, saves: true));
        Assert.Equal("1 dictation", StartPageCounts.History(1, saves: true));
        Assert.Equal("12 dictations", StartPageCounts.History(12, saves: true));
        Assert.Equal("None yet", StartPageCounts.Workflows(0, 0));
        Assert.Equal("None active", StartPageCounts.Workflows(3, 0));
        Assert.Equal("2 active", StartPageCounts.Workflows(3, 2));
        Assert.Equal("1 entry", StartPageCounts.Words(1));
    }

    // The names of the settings are read once, and the other tests expect them in English.
    private static void In(string language, Action<SettingSearchEntry[]> test)
    {
        _ = SettingsCatalog.SearchEntries.Count();
        var before = Loc.Language;
        try
        {
            Loc.Use(language);
            test([.. SettingsCatalog.SearchEntries.Select(entry => entry with { Label = Loc.T(entry.Label) })]);
        }
        finally { Loc.Use(before); }
    }

    internal static string Source(string file)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (Path.Join(folder.FullName, "src", "TypeWhisper.WinUI", file) is var path && File.Exists(path)) return File.ReadAllText(path);
        throw new FileNotFoundException(file);
    }
}
