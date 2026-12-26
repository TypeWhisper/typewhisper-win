using Xunit;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI;

namespace TypeWhisper.Presentation.Tests;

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
    [InlineData("diagnostics", "Advanced")]
    [InlineData("statistics", "Statistics")]
    [InlineData("backup", "Sync & backup")]
    public void OldNamesStillFindTheirPage(string query, string page) =>
        Assert.Contains(SettingsSearchIndex.Find(SettingsCatalog.SearchEntries, query), entry => entry.Category == page);

    [Theory]
    [InlineData("General", "AutostartEnabled", SettingsPlaces.Start)]
    [InlineData("Dictation", "Mode", "Shortcuts")]
    [InlineData("Audio", "SelectedMicrophoneDevice", SettingsPlaces.Start)]
    [InlineData("Advanced", "ModelAutoUnloadSeconds", SettingsPlaces.Memory)]
    [InlineData("Advanced", "WhisperModeEnabled", "Audio")]
    [InlineData("Dictation", "AutoPaste", "Dictation")]
    [InlineData("Recorder", "Mode", "Recorder")]
    [InlineData("General", null, "General")]
    public void OldLinksReachARowOnItsNewPage(string page, string? key, string expected)
    {
        Assert.Equal(expected, SettingsPlaces.PageOfRow(page, key));
        if (key is not null && page != expected) Assert.Contains(SettingsCatalog.SearchEntries, entry => entry.Category == expected && entry.Key == key);
    }

    [Theory]
    [InlineData("plugin:openai", "Integrations")]
    [InlineData(SettingsPlaces.Discover, "Integrations")]
    [InlineData(SettingsPlaces.OverlayEditor, "Appearance")]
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
}
