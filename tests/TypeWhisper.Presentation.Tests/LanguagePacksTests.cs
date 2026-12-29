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
    [InlineData("de", "en", "de-pack")]
    [InlineData("ru", "de en", "")]
    [InlineData("fr", "de en", "")]
    [InlineData("es", "en de", "es-pack")]
    [InlineData("xx", "de", "")]
    [InlineData("en", "", "de-pack en-pack es-pack")]
    public void Only_packs_that_no_other_language_needs_can_go(string removed, string remaining, string unneeded) =>
        Assert.Equal(unneeded, string.Join(' ', LanguagePacks.Unneeded(removed, remaining.Split(' ', StringSplitOptions.RemoveEmptyEntries), Packs("de", "en", "es")).Select(pack => pack.ModelId)));
}
