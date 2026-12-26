using TypeWhisper.Core;
using TypeWhisper.Core.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class ModelTextsTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public ModelTextsTests() => Loc.Use("en");
    public void Dispose() => Loc.Use(_language);

    [Fact]
    public void ALineSaysWhatMattersAboutAModel()
    {
        Assert.Equal("25 languages, 900 MB, on this PC, recommended", ModelTexts.Detail(new(true, ContentLocality.Local, 25, "~900 MB", true)));
        Assert.Equal("One language, on this PC", ModelTexts.Detail(new(true, ContentLocality.Local, 1)));
        Assert.Equal("In the cloud, your recording leaves this PC", ModelTexts.Detail(new(true, ContentLocality.Cloud)));
        Assert.Equal("Whisper Large, in the cloud, your text leaves this PC", ModelTexts.Detail(new(false, ContentLocality.Cloud, Model: "Whisper Large")));
        // Nobody knows where a server of the user's own is.
        Assert.Equal("Where you set it up", ModelTexts.Detail(new(false, ContentLocality.Configurable)));
    }

    [Theory]
    [InlineData("Gemma 3 4B (Q4_K_M)", "Gemma 3 4B")]
    [InlineData("Qwen (IQ3_XS)", "Qwen")]
    [InlineData("GigaAM v3 (Russian, with punctuation)", "GigaAM v3 (Russian, with punctuation)")]
    [InlineData("Canary 180M Flash", "Canary 180M Flash")]
    public void ANameLeavesOutHowTheNumbersAreStored(string name, string shown) => Assert.Equal(shown, ModelTexts.Name(name));

    [Fact]
    public void TwoModelsThatWouldBeCalledTheSameKeepHowTheirNumbersAreStored()
    {
        (string Id, string Name)[] all = [("e4b-q4", "Gemma 4 E4B (Q4_K_M)"), ("e4b-q8", "Gemma 4 E4B (Q8_0)"), ("e2b-q4", "Gemma 4 E2B (Q4_K_M)")];
        Assert.Equal(["Gemma 4 E4B (Q4_K_M)", "Gemma 4 E4B (Q8_0)", "Gemma 4 E2B"], all.Select(model => ModelTexts.Name(model.Id, model.Name, all)));
        // The same model from two sources is no other one.
        Assert.Equal("Gemma 4 E2B", ModelTexts.Name("e2b-q4", "Gemma 4 E2B (Q4_K_M)", [("e2b-q4", "Gemma 4 E2B")]));
    }

    [Fact]
    public void ADownloadShowsOnlyAtItsOwnModel()
    {
        Assert.True(ModelTexts.Downloads("llm", "e4b-q8", "llm", "e4b-q8"));
        Assert.False(ModelTexts.Downloads("llm", "e4b-q8", "llm", "e4b-q4"));
        Assert.False(ModelTexts.Downloads("other", "e4b-q8", "llm", "e4b-q8"));
        Assert.False(ModelTexts.Downloads(null, null, "llm", "e4b-q8"));
    }

    [Fact]
    public async Task ARemovalStopsWhenItIsCanceled()
    {
        var removal = new ModelRemoval();
        var deleted = false;
        removal.Cancel();
        var running = removal.RunAsync(async ct => { await Task.Delay(TimeSpan.FromSeconds(5), ct); deleted = true; });
        removal.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.False(deleted);
        // The next one starts afresh.
        await removal.RunAsync(ct => { deleted = !ct.IsCancellationRequested; return Task.CompletedTask; });
        Assert.True(deleted);
    }

    [Theory]
    [InlineData(ContentLocality.Local, "", "TypeWhisper understands you with Canary on this PC and detects the language.")]
    [InlineData(ContentLocality.Local, "German", "TypeWhisper understands you with Canary on this PC in German.")]
    [InlineData(ContentLocality.Cloud, "German,English", "TypeWhisper understands you in German and English with Canary in the cloud.")]
    [InlineData(ContentLocality.Configurable, "German,English,French", "TypeWhisper understands you in German and 2 more with Canary.")]
    public void ASentenceSaysWhoListens(ContentLocality place, string languages, string sentence) =>
        Assert.Equal(sentence, WorkflowSentence.Text(ModelTexts.Speech("Canary", place, languages.Split(',', StringSplitOptions.RemoveEmptyEntries))));

    [Fact]
    public void AClickKnowsWhatItsWordsSay()
    {
        Assert.Equal([SentencePart.SpeechModel, SentencePart.SpeechPlace, SentencePart.Language],
            ModelTexts.Speech("Canary", ContentLocality.Local, ["German"]).Select(words => words.Part).Where(part => part != SentencePart.Plain));
        Assert.Equal([SentencePart.TextModel, SentencePart.TextPlace],
            ModelTexts.Writer("Gemma", ContentLocality.Local, true).Select(words => words.Part).Where(part => part != SentencePart.Plain));
        // Without a model there is only something to click when one can be chosen.
        Assert.Contains(ModelTexts.Writer(null, ContentLocality.Unknown, true), words => words.Part == SentencePart.TextModel);
        Assert.All(ModelTexts.Writer(null, ContentLocality.Unknown, false), words => Assert.Equal(SentencePart.Plain, words.Part));
        Assert.All(ModelTexts.Speech(null, ContentLocality.Unknown, []), words => Assert.Equal(SentencePart.Plain, words.Part));
    }

    [Theory]
    [InlineData("de"), InlineData("ja"), InlineData("ru"), InlineData("zh-Hans")]
    public void EveryLanguageKeepsWhatCanBeClicked(string language)
    {
        Loc.Use(language);
        foreach (var place in new[] { ContentLocality.Local, ContentLocality.Cloud, ContentLocality.Configurable })
        {
            SentencePart[] speech = place == ContentLocality.Configurable ? [SentencePart.SpeechModel, SentencePart.Language] : [SentencePart.SpeechModel, SentencePart.SpeechPlace, SentencePart.Language];
            foreach (string[] languages in new[] { [], new[] { "X" } })
                Assert.Equal(speech, Clickable(ModelTexts.Speech("M", place, languages)));
            Assert.Equal(place == ContentLocality.Configurable ? [SentencePart.TextModel] : [SentencePart.TextModel, SentencePart.TextPlace], Clickable(ModelTexts.Writer("M", place, true)));
        }
        Assert.Equal([SentencePart.TextModel], Clickable(ModelTexts.Writer(null, ContentLocality.Unknown, true)));

        static IEnumerable<SentencePart> Clickable(IEnumerable<SentenceWords> words) => words.Select(item => item.Part).Where(part => part != SentencePart.Plain).Order();
    }

    [Fact]
    public void ASearchFindsAModelByItsNameItsPluginAndItsPlace()
    {
        var entry = new ModelEntry("a", "local", "parakeet", "ultra", "Ultra 0.6B", "NVIDIA Parakeet", new(true, ContentLocality.Local, 25), ModelState.Ready);
        Assert.True(entry.Matches(""));
        Assert.True(entry.Matches("parakeet ultra"));
        Assert.True(entry.Matches("this pc"));
        Assert.False(entry.Matches("ultra cloud"));
    }

    [Theory]
    [InlineData("Plugin operation could not be completed (InvalidOperationException). Check the plugin's configuration and try again.")]
    [InlineData("")]
    [InlineData(null)]
    public void AFailureNeverNamesATechnicalError(string? reason) =>
        Assert.Equal("This model could not be started. Try again, restart TypeWhisper or choose another model.", ModelTexts.Failure(reason));

    [Fact]
    public void AFailureKeepsAReasonThatHelps() => Assert.Equal("Finish dictation first.", ModelTexts.Failure("Finish dictation first."));

    [Fact]
    public void EveryStateHasAButtonOrAWord()
    {
        foreach (var state in Enum.GetValues<ModelState>().Where(state => state != ModelState.Refused))
            Assert.True(ModelTexts.Action(state) is not null ^ ModelTexts.State(state) is not null, state.ToString());
    }
}
