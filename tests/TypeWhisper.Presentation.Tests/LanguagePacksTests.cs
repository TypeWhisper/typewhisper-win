using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class LanguagePacksTests
{
    private static LanguagePack[] Packs(params string[] downloaded) =>
        [.. new[] { "de fr", "en ru uk", "es it en", "zh zh-Hans zh-Hant", "sr sr-Latn hr" }.Select(codes => new LanguagePack(codes.Split(' ')[0] + "-pack", codes.Split(' '), downloaded.Contains(codes.Split(' ')[0])))];

    [Fact]
    public void Automatic_detection_shows_every_language_of_the_downloaded_packs()
    {
        Assert.Equal(["de", "fr", "en", "ru", "uk"], LanguagePacks.Spoken([], Packs("de", "en")));
        Assert.Equal(["zh"], LanguagePacks.Spoken([], Packs("zh")));
        Assert.Empty(LanguagePacks.Spoken([], Packs()));
    }

    [Theory]
    // A pack for German and one for English on a German PC: French, Russian and Ukrainian only came along.
    [InlineData("", "de en", "de en", "de en")]
    [InlineData("", "en", "de en", "de fr en")]
    [InlineData("", "pl", "de en", "")]
    [InlineData("", "de en", "", "")]
    [InlineData("", "zh", "zh", "zh")]
    // Languages chosen in an earlier version come first, without those the engine does not have.
    [InlineData("en-US xx it", "de", "de", "en-US it")]
    [InlineData("xx", "de", "de", "de")]
    public void Until_a_choice_only_the_languages_of_this_pc_count(string hints, string likely, string downloaded, string expected) =>
        Assert.Equal(expected, string.Join(' ', LanguagePacks.Preset(Codes(hints), Codes(likely), Packs(Codes(downloaded)))));

    [Fact]
    public void The_languages_of_this_pc_are_those_of_windows_and_of_the_region()
    {
        var german = LanguagePacks.Likely(["en-US"], "DE");
        Assert.Contains("en", german); Assert.Contains("de", german);
        Assert.DoesNotContain("fr", german); Assert.DoesNotContain("ru", german); Assert.DoesNotContain("uk", german);
        Assert.Equal(["de", "en"], LanguagePacks.Likely(["de-DE", "en_GB", "de"], ""));
    }

    private static string[] Codes(string codes) => codes.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void A_choice_is_shown_as_made_also_without_its_pack() => Assert.Equal(["en", "it", "xx"], LanguagePacks.Spoken(["en", "it", "xx"], Packs("en")));

    [Fact]
    public void Offers_what_is_not_spoken_yet_and_without_downloads_only_what_is_there()
    {
        Assert.Equal(["fr", "ru", "uk", "es", "it", "zh", "sr", "hr"], LanguagePacks.Offered(["de", "EN"], Packs("de"), download: true));
        Assert.Equal(["fr"], LanguagePacks.Offered(["de"], Packs("de"), download: false));
    }

    [Fact]
    public void A_language_uses_the_pack_on_this_pc_before_the_preferred_one()
    {
        Assert.Equal("en-pack", LanguagePacks.For("en", Packs())?.ModelId);
        Assert.Equal("es-pack", LanguagePacks.For("en", Packs("es"))?.ModelId);
        Assert.Equal("en-pack", LanguagePacks.For("en-GB", Packs("en", "es"))?.ModelId);
        Assert.Null(LanguagePacks.For("xx", Packs("en")));
    }

    [Theory]
    // The last language goes with its pack.
    [InlineData("de", "", "", "")]
    // The pack is still there, for example because a file is in use: its language stays in the list instead of all it knows.
    [InlineData("de", "", "de", "de")]
    [InlineData("en it", "", "en", "en")]
    // Another language is left, so a pack that stayed behind is simply not used.
    [InlineData("de en", "en", "de en", "en")]
    public void A_pack_that_cannot_be_removed_keeps_its_language_only_after_the_last_one(string before, string remaining, string downloaded, string expected) =>
        Assert.Equal(expected, string.Join(' ', LanguagePacks.AfterRemoval(Codes(before), Codes(remaining), Packs(Codes(downloaded)))));

    [Fact]
    public void A_download_goes_on_while_another_language_needs_the_pack()
    {
        Assert.True(LanguagePacks.Need(["ru", "de"], "en-pack", Packs()));
        Assert.False(LanguagePacks.Need(["de"], "en-pack", Packs()));
        // English is transcribed by the pack that is there already.
        Assert.False(LanguagePacks.Need(["en"], "en-pack", Packs("es")));
        Assert.False(LanguagePacks.Need([], "en-pack", Packs()));
    }

    [Theory]
    [InlineData("de", "en", "de-pack")]
    [InlineData("ru", "de en", "")]
    [InlineData("fr", "de en", "")]
    [InlineData("es", "en de", "es-pack")]
    [InlineData("xx", "de", "")]
    [InlineData("en", "", "de-pack en-pack es-pack")]
    public void Only_packs_that_no_other_language_needs_can_go(string removed, string remaining, string unneeded) =>
        Assert.Equal(unneeded, string.Join(' ', LanguagePacks.Unneeded(removed, remaining.Split(' ', StringSplitOptions.RemoveEmptyEntries), Packs("de", "en", "es")).Select(pack => pack.ModelId)));

    [Fact]
    public async Task Packs_are_removed_one_after_the_other_also_while_the_session_still_finishes_the_one_before()
    {
        List<string> removed = [];
        var busy = 0;
        var error = await LanguagePacks.RemoveAsync(Packs("de", "en")[..2], () => busy-- <= 0, id =>
        {
            Assert.True(busy < 0, "The session is still busy.");
            removed.Add(id); busy = 3;
            return Task.FromResult<string?>(null);
        }, TimeSpan.Zero);
        Assert.Null(error);
        Assert.Equal(["de-pack", "en-pack"], removed);
    }

    [Fact]
    public async Task A_pack_that_cannot_be_removed_does_not_keep_the_others()
    {
        List<string> asked = [];
        var error = await LanguagePacks.RemoveAsync(Packs("de", "en", "es")[..3], () => true, id =>
        {
            asked.Add(id);
            return Task.FromResult(id == "en-pack" ? null : id + " is in use");
        }, TimeSpan.Zero);
        Assert.Equal("de-pack is in use", error);
        Assert.Equal(["de-pack", "en-pack", "es-pack"], asked);
    }

    [Fact]
    public async Task A_session_that_stays_busy_is_asked_once_and_says_why()
    {
        var asked = 0;
        Assert.Equal("busy", await LanguagePacks.RemoveAsync(Packs("de")[..1], () => false, _ => { asked++; return Task.FromResult<string?>("busy"); }, TimeSpan.Zero));
        Assert.Equal(1, asked);
    }
}
