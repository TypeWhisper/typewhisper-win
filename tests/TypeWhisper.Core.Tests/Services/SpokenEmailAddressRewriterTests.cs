using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.SpokenFormatting;

namespace TypeWhisper.Core.Tests.Services;

// The cases of SpokenEmailAddressRewriterTests in TypeWhisper for Mac, so all platforms write the same addresses.
public sealed class SpokenEmailAddressRewriterTests
{
    private static string Rewrite(string text, params string[] addresses) => new SpokenEmailAddressRewriter(addresses).Rewrite(text);

    [Theory]
    [InlineData("My email is Anna at Example Labs dot com.", "My email is anna@examplelabs.com.")]
    [InlineData("anna at examplelabs dot com", "anna@examplelabs.com")]
    [InlineData("ANNA AT EXAMPLE-LABS DOT COM", "anna@examplelabs.com")]
    [InlineData("Anna at examplelabs.com, thanks", "anna@examplelabs.com, thanks")]
    // Engines that hear the dot as a sentence period.
    [InlineData("Anna at Example Labs. Com.", "anna@examplelabs.com.")]
    [InlineData("Anna@Example Labs dot com", "anna@examplelabs.com")]
    [InlineData("Write to Anna at Example Labs dot com or call.", "Write to anna@examplelabs.com or call.")]
    [InlineData("Reach me at Anna at Example Labs dot com", "Reach me at anna@examplelabs.com")]
    [InlineData("My address. Anna at Example Labs dot com", "My address. anna@examplelabs.com")]
    [InlineData("anna at examplelabs dot com and Anna at Example Labs dot com", "anna@examplelabs.com and anna@examplelabs.com")]
    public void WritesDictatedFormsOfAStoredAddress(string spoken, string expected) =>
        Assert.Equal(expected, Rewrite(spoken, "anna@examplelabs.com"));

    [Theory]
    [InlineData("anna dot lee at example dot com", "anna.lee@example.com")]
    [InlineData("Anna Lee at example dot com", "anna.lee@example.com")]
    [InlineData("Lee at example dot com", "lee@example.com")]
    public void SeparatorsBeforeTheAtMayBeSpokenOrLeftOut(string spoken, string expected) =>
        Assert.Equal(expected, Rewrite(spoken, "anna.lee@example.com", "lee@example.com"));

    [Theory]
    [InlineData("anna plus work at example dot com")]
    [InlineData("Anna+Work at example dot com")]
    [InlineData("Anna work at example dot com")]
    public void APlusMayBeSpokenOrLeftOut(string spoken) => Assert.Equal("anna+work@example.com", Rewrite(spoken, "anna+work@example.com"));

    [Theory]
    [InlineData("Schreib an max ät Firma Beispiel Punkt de", "Schreib an max@firma-beispiel.de")]
    [InlineData("Max at Firma Bindestrich Beispiel Punkt DE Punkt", "max@firma-beispiel.de Punkt")]
    // A dictated "Punkt" that ends the sentence is no continuation of the address.
    [InlineData("Max ät Firma Beispiel Punkt de Punkt Danke.", "max@firma-beispiel.de Punkt Danke.")]
    [InlineData("max ät firma beispiel punkt de punkt es geht weiter", "max@firma-beispiel.de punkt es geht weiter")]
    // A longer domain is.
    [InlineData("max ät Firma Beispiel Punkt de Punkt at", null)]
    [InlineData("max ät Firma Beispiel Punkt de Punkt at\r\nDanke", null)]
    [InlineData("max ät firma beispiel punkt de punkt co punkt uk", null)]
    public void WritesGermanDictation(string spoken, string? expected) => Assert.Equal(expected ?? spoken, Rewrite(spoken, "max@firma-beispiel.de"));

    [Theory]
    [InlineData("Anna@ExampleLabs.com")]
    [InlineData("Mail anna@examplelabs.com.")]
    [InlineData("ANNA@EXAMPLELABS.COM")]
    public void KeepsAStoredAddressTheEngineWrote(string text) => Assert.Equal(text, Rewrite(text, "anna@examplelabs.com"));

    [Fact]
    public void KeepsOtherWrittenAddresses()
    {
        // Another domain may be a different recipient.
        Assert.Equal("Send to anna@examplelabs.com", Rewrite("Send to anna@examplelabs.com", "anna.lee@example.com", "anna@example-labs.com"));
        // So is one that a word before it would complete to the stored address.
        Assert.Equal("Email anna@example.com", Rewrite("Email anna@example.com", "emailanna@example.com"));
        Assert.Equal("Email anna@example.com and emailanna@example.com", Rewrite("Email anna@example.com and emailanna at example dot com", "emailanna@example.com"));
    }

    [Theory]
    [InlineData("We met Anna at Example Labs.")]
    [InlineData("Look at Example Labs dot com.")]
    [InlineData("Anna is at Example Labs dot com today.")]
    [InlineData("Joanna at Example Labs dot com")]
    [InlineData("anna at examplelabs dot company")]
    [InlineData("anna at examplelabs dot com dot au")]
    [InlineData("anna at examplelabs dot com dot\nau")]
    [InlineData("anna at examplelabs.com.au")]
    [InlineData("anna at examplelabs dot co")]
    [InlineData("anna at examplelabs dot com punkt au")]
    [InlineData("anna at examplelabs dot com dash labs dot org")]
    [InlineData("anna at examplelabs dot com . au")]
    [InlineData("anna at examplelabs dot com punkt travel")]
    [InlineData("bob . anna at examplelabs dot com")]
    // The tail of a longer spoken local part belongs to a different address.
    [InlineData("bob dot anna at examplelabs dot com")]
    [InlineData("bob plus anna at examplelabs dot com")]
    [InlineData("bob underscore anna at examplelabs dot com")]
    public void LeavesTextThatDoesNotSpellTheWholeAddress(string text) => Assert.Equal(text, Rewrite(text, "anna@examplelabs.com"));

    [Theory]
    [InlineData("My email is annalisevandenberg at example dot com.", "My email is anneliese.vandenberg@example.com.")]
    [InlineData("my email is Annalise van den Berg at example.com", "my email is anneliese.vandenberg@example.com")]
    [InlineData("Reach me at annalise dot vandenberg at example dot com", "Reach me at anneliese.vandenberg@example.com")]
    [InlineData("Meine Adresse ist Katrin Meierhof ät beispiel Punkt de.", "Meine Adresse ist kathrin.meyerhoff@beispiel.de.")]
    // An address the engine wrote follows the same rule.
    [InlineData("Send it to annalisevandenberg@example.com and anna_lise.vanden-berg@example.com.", "Send it to anneliese.vandenberg@example.com and anneliese.vandenberg@example.com.")]
    [InlineData("Mail (annalisevandenberg@example.com) or mailto:annalisevandenberg@example.com", "Mail (anneliese.vandenberg@example.com) or mailto:anneliese.vandenberg@example.com")]
    [InlineData("annalisevandenberg@example.com,annalisevandenberg@example.com", "anneliese.vandenberg@example.com,anneliese.vandenberg@example.com")]
    public void WritesAnAddressWhoseNameSoundsAlike(string spoken, string expected) =>
        Assert.Equal(expected, Rewrite(spoken, "anneliese.vandenberg@example.com", "kathrin.meyerhoff@beispiel.de"));

    [Theory]
    [InlineData("Meet Sam at example.com headquarters.")]
    [InlineData("Write to Marcus at example dot com.")]
    [InlineData("Write to Annabel Vandenberg at example dot com.")]
    [InlineData("Anneliese at example dot com sent the slides.")]
    [InlineData("Annalise Vandenberg at example dot org")]
    [InlineData("Annalise Vandenberg at example dot com dot au")]
    [InlineData("Send it to annalisevandenberg@example.org")]
    [InlineData("Send it to annalisevandenberg@example.com dot au")]
    [InlineData("Send it to annalisevandenberg@example.com \ndot au")]
    [InlineData("Schick es an annalisevandenberg@example.com Punkt de")]
    [InlineData("Send it to bob dot annalisevandenberg@example.com")]
    [InlineData("Send it to o'annalisevandenberg@example.com")]
    [InlineData("first@example.org,dot annalisevandenberg@example.com")]
    [InlineData("Send it to Anneliese.Vandenberg@Example.com")]
    [InlineData("bob dot annalise vandenberg at example dot com")]
    [InlineData("bob _annalise vandenberg at example dot com")]
    [InlineData("Annalise,Vandenberg at example dot com")]
    // Too short to go by sound.
    [InlineData("Anne at example dot com")]
    public void KeepsTextWhenNoStoredNameSoundsAlike(string text) =>
        Assert.Equal(text, Rewrite(text, "anneliese.vandenberg@example.com", "anna@example.com"));

    [Fact]
    public void KeepsTextWhenTwoStoredAddressesSoundAlike()
    {
        string[] similar = ["mario.ferretti@example.com", "maria.ferretti@example.com"];
        Assert.Equal("Marie Feretti at example dot com", Rewrite("Marie Feretti at example dot com", similar));
        Assert.Equal("marie.feretti@example.com", Rewrite("marie.feretti@example.com", similar));
        Assert.Equal("maria.ferretti@example.com", Rewrite("Maria Ferretti at example dot com", similar));
        // A stored address too short to go by sound still counts as a second match.
        string[] small = ["steeve@example.com", "steve@example.com"];
        Assert.Equal("Stieve at example dot com", Rewrite("Stieve at example dot com", small));
        Assert.Equal("Send it to stieve@example.com", Rewrite("Send it to stieve@example.com", small));
    }

    [Fact]
    public void IgnoresTermsThatAreNoAddresses() =>
        Assert.Equal("Anna at Example dot com", Rewrite("Anna at Example dot com", "Example Labs", "anna@", "@example.com", "anna@example", "", "anna@example.com\n x"));

    // The key the Mac app documents for its example.
    [Theory]
    [InlineData("Annalise Vandenberg", "analasafantanbark")]
    [InlineData("anneliese.vandenberg", "analasafantanbark")]
    // A final "ar" of a key longer than three letters loses its "r".
    [InlineData("Müller", "mala")]
    [InlineData("xaver2", "safar2")]
    public void TheSoundKeyIsThatOfTheMacApp(string text, string key) => Assert.Equal(key, SpokenEmailAddressRewriter.SoundKey(text));

    [Fact]
    public void ADictionaryKnowsEnabledTermsAndTheResultsOfPlainCorrections()
    {
        static DictionaryEntry Entry(DictionaryEntryType type, string original, string? replacement = null, bool regex = false, bool enabled = true) =>
            new() { Id = Guid.NewGuid().ToString(), EntryType = type, Original = original, Replacement = replacement, IsRegex = regex, IsEnabled = enabled };
        var rewriter = SpokenEmailAddressRewriter.ForDictionary(
        [
            Entry(DictionaryEntryType.Term, "anna@example.com"),
            Entry(DictionaryEntryType.Term, "bob@example.com", enabled: false),
            Entry(DictionaryEntryType.Correction, "Max at Firma", "max@firma.de"),
            Entry(DictionaryEntryType.Correction, "eva.*", "eva@firma.de", regex: true),
            Entry(DictionaryEntryType.Correction, "tom@firma.de", "Tom")
        ]);
        Assert.Equal("anna@example.com, Bob at example dot com, max@firma.de, Eva at firma dot de, Tom at firma dot de",
            rewriter.Rewrite("Anna at example dot com, Bob at example dot com, Max at firma dot de, Eva at firma dot de, Tom at firma dot de"));
    }

    [Fact]
    public async Task TheLanguageModelGetsTheAddress()
    {
        string? input = null;
        var result = await new PostProcessingPipeline().ProcessAsync("Please write to Anna at Example Labs dot com.", new PipelineOptions
        {
            EmailAddressRewriter = new SpokenEmailAddressRewriter(["anna@examplelabs.com"]).Rewrite,
            LlmHandler = (text, _) => { input = text; return Task.FromResult(text); }
        });
        Assert.Equal("Please write to anna@examplelabs.com.", input);
        Assert.Equal(input, result.Text);
    }

    [Theory]
    [InlineData("de", "max@firma.de", "Schreib an max ät firma punkt de punkt", "Schreib an max@firma.de.")]
    [InlineData("en", "anna@my-hashtag.com", "Mail Anna at My Hashtag dot com period", "Mail anna@my-hashtag.com.")]
    // Written by the engine already.
    [InlineData("en", "anna@my-hashtag.com", "Mail anna@my-hashtag.com period", "Mail anna@my-hashtag.com.")]
    [InlineData("en", "", "Mail anna@period.comma.com comma please", "Mail anna@period.comma.com, please")]
    public async Task SpokenPunctuationLeavesAddressesAlone(string language, string stored, string spoken, string expected)
    {
        var formatting = new SpokenFormattingService(new SpokenFormattingRulesLoader());
        var result = await new PostProcessingPipeline().ProcessAsync(spoken, new PipelineOptions
        {
            EmailAddressRewriter = new SpokenEmailAddressRewriter([stored]).Rewrite,
            SpokenFormatter = text => formatting.Normalize(text, language)
        });
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public async Task RegionalSpellingLeavesAddressesAlone()
    {
        var american = await new PostProcessingPipeline().ProcessAsync("Send the colour chart to Anna at colour dot com", new PipelineOptions
        {
            EmailAddressRewriter = new SpokenEmailAddressRewriter(["anna@colour.com"]).Rewrite,
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates, ConfiguredLanguage = "en"
        });
        Assert.Equal("Send the color chart to anna@colour.com", american.Text);
        var swiss = await new PostProcessingPipeline().ProcessAsync("Grüße an eva@straße.de", new PipelineOptions
        {
            GermanOutputVariant = GermanOutputVariant.Switzerland, ConfiguredLanguage = "de"
        });
        Assert.Equal("Grüsse an eva@straße.de", swiss.Text);
    }

    // A hyphen between spaces is a dash in the sentence, as in the Mac app.
    [Fact]
    public void ADashBeforeTheAddressDoesNotBelongToIt() =>
        Assert.Equal("My address - anna@example.com", Rewrite("My address - Anna at example dot com", "anna@example.com"));

    [Fact]
    public void ALongTranscriptWithManyAddressesIsSearchedQuickly()
    {
        var rewriter = new SpokenEmailAddressRewriter(Enumerable.Range(0, 200).Select(index => $"person{index}.example@company{index % 40}.com"));
        var text = string.Concat(Enumerable.Repeat("We met at the office and looked at the plan. ", 4000));
        rewriter.Rewrite(text);
        var clock = Stopwatch.StartNew();
        Assert.Equal(text + "person7.example@company7.com", rewriter.Rewrite(text + "Person 7 example at company 7 dot com"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }
}
