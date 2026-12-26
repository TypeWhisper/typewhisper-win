using TypeWhisper.Core;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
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
    [InlineData("en", "Russian, 216 MB, on this PC")]
    [InlineData("de", "Russisch, 216 MB, auf diesem PC")]
    public void AModelForOneLanguageSaysWhichOne(string language, string line)
    {
        Loc.Use(language);
        Assert.Equal(line, ModelTexts.Detail(new(true, ContentLocality.Local, 1, "~216 MB") { Language = ModelTexts.OnlyLanguage(1, ["ru"]) }));
    }

    [Fact]
    public void OnlyAKnownSingleLanguageIsNamed()
    {
        Assert.Null(ModelTexts.OnlyLanguage(2, ["ru", "en"]));
        // What the plugin counts and what it lists do not fit together.
        Assert.Null(ModelTexts.OnlyLanguage(1, ["ru", "en"]));
        Assert.Null(ModelTexts.OnlyLanguage(25, ["ru"]));
        Assert.Null(ModelTexts.OnlyLanguage(1, []));
        Assert.Null(ModelTexts.OnlyLanguage(1, ["multi"]));
        Assert.Null(ModelTexts.OnlyLanguage(1, ["not a language"]));
    }

    [Theory]
    [InlineData("Gemma 3 4B (Q4_K_M)", "Gemma 3 4B", "Gemma 3 4B")]
    [InlineData("Qwen (IQ3_XS)", "Qwen", "Qwen")]
    [InlineData("GigaAM v3 (Russian, with punctuation)", "GigaAM v3", "GigaAM v3 (Russian, with punctuation)")]
    [InlineData("Gemma 4 26B-A4B (Q4_K_M, MoE)", "Gemma 4 26B-A4B", "Gemma 4 26B-A4B (Q4_K_M, MoE)")]
    [InlineData("Llama 4 [free]", "Llama 4", "Llama 4 [free]")]
    [InlineData("Llama (2) 7B", "Llama (2) 7B", "Llama (2) 7B")]
    [InlineData("(Test)", "(Test)", "(Test)")]
    [InlineData("Canary 180M Flash", "Canary 180M Flash", "Canary 180M Flash")]
    public void ANameLeavesOutWhatIsInBrackets(string name, string local, string service)
    {
        Assert.Equal(local, ModelTexts.Name(name, true));
        Assert.Equal(service, ModelTexts.Name(name, false));
    }

    [Fact]
    public void TwoModelsThatWouldBeCalledTheSameKeepHowTheirNumbersAreStored()
    {
        (string Id, string Name)[] all = [("e4b-q4", "Gemma 4 E4B (Q4_K_M)"), ("e4b-q8", "Gemma 4 E4B (Q8_0)"), ("e2b-q4", "Gemma 4 E2B (Q4_K_M)")];
        Assert.Equal(["Gemma 4 E4B (Q4_K_M)", "Gemma 4 E4B (Q8_0)", "Gemma 4 E2B"], all.Select(model => ModelTexts.Name(model.Id, model.Name, true, all)));
        // The same model from two sources is no other one.
        Assert.Equal("Gemma 4 E2B", ModelTexts.Name("e2b-q4", "Gemma 4 E2B (Q4_K_M)", true, [("e2b-q4", "Gemma 4 E2B")]));
        Assert.Equal("GigaAM v3 (Russian, with punctuation)", ModelTexts.Name("rnnt", "GigaAM v3 (Russian, with punctuation)", true, [("ctc", "GigaAM v3 (Russian)")]));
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
    public void ADownloadDoesNotReplaceTheModelThePluginOffers()
    {
        Assert.False(ModelTexts.LoadsAfterDownload("b", ["a"]));
        // The first one is loaded, so it can be used at once.
        Assert.True(ModelTexts.LoadsAfterDownload("b", []));
        Assert.True(ModelTexts.LoadsAfterDownload("b", ["b"]));
    }

    [Theory]
    [InlineData(true, true, ModelState.InUse)]
    [InlineData(true, false, ModelState.Ready)]
    [InlineData(false, true, ModelState.Ready)]
    public void OnlyAModelThatIsOfferedIsInUse(bool chosen, bool offered, object state) => Assert.Equal((ModelState)state, ModelTexts.Standing(chosen, offered));

    [Fact]
    public void AChosenModelThatCannotWriteSaysWhy()
    {
        Assert.Equal("Gemma is downloaded. Load it to use it in a workflow.", ModelTexts.NotOffered("Gemma", true, false));
        Assert.Equal("The selected provider is unavailable.", ModelTexts.NotOffered(null, false, false));
        Assert.Equal("This model is no longer available. Refresh its provider settings.", ModelTexts.NotOffered(null, false, true));
        // Removed by the user.
        Assert.Null(ModelTexts.NotOffered(null, true, false));
    }

    [Fact]
    public void ADownloadedModelThatDoesNotLoadSaysWhy()
    {
        Assert.Equal("Gemma could not be loaded: Not enough memory.", ModelTexts.NotLoaded("llm", "q4", "Gemma", ("llm", "q4", false, "Gemma could not be loaded: Not enough memory.")));
        // A model that is loaded needs no message, also not that it worked.
        Assert.Null(ModelTexts.NotLoaded("llm", "q4", "Gemma", ("llm", "q4", true, "Gemma is loaded. Choose it in a workflow or as the default LLM.")));
        // What happened to another model says nothing about this one.
        foreach (var (plugin, model) in new[] { ("llm", "q8"), ("other", "q4") })
            Assert.Equal("Gemma is downloaded but not loaded.", ModelTexts.NotLoaded("llm", "q4", "Gemma", (plugin, model, true, "Another model is loaded.")));
        Assert.Equal("Gemma is downloaded but not loaded.", ModelTexts.NotLoaded("llm", "q4", "Gemma", null));
    }

    [Fact]
    public void OnlyWhatTheUserStoppedStaysWithoutANote()
    {
        Assert.Null(ModelTexts.Note(null, false, ModelState.Loading));
        Assert.Null(ModelTexts.Note("Gemma could not be loaded.", true, ModelState.Loading));
        Assert.Equal("Gemma could not be loaded.", ModelTexts.Note("Gemma could not be loaded.", false, ModelState.Loading));
        // A recording stopped it.
        Assert.Equal("Loading Gemma was cancelled.", ModelTexts.Note(ModelTexts.Stopped(ModelState.Loading, "Gemma"), false, ModelState.Loading));
        Assert.StartsWith("Removal canceled.", ModelTexts.Note(ModelTexts.Stopped(ModelState.Removing, "Gemma"), false, ModelState.Removing));
        Assert.StartsWith("The model could not be removed.", ModelTexts.Note("", false, ModelState.Removing));
    }

    [Fact]
    public void ARefusalSaysItsReasonAndAnyOtherErrorDoesNot()
    {
        Assert.Equal("Finish the current model operation first.", ModelTexts.Reason(new InvalidOperationException("Finish the current model operation first.")));
        Assert.Equal("Your organization does not allow it.", ModelTexts.Reason(new ManagedPolicyDeniedException("model-download", "Your organization does not allow it.")));
        Assert.Equal("", ModelTexts.Reason(new ObjectDisposedException("session")));
        Assert.Equal("", ModelTexts.Reason(new IOException("C:\\file")));
    }

    [Theory]
    [InlineData("en", "This model could not be started. Try again, restart TypeWhisper or choose another model.", "Loading Canary was cancelled.")]
    [InlineData("de", "Dieses Modell konnte nicht gestartet werden. Versuche es noch einmal, starte TypeWhisper neu oder wähle ein anderes Modell.", "Das Laden von Canary wurde abgebrochen.")]
    public void AModelThatDoesNotStartSaysWhatToDoInsteadOfTheError(string language, string sentence, string stopped)
    {
        Loc.Use(language);
        // A broken file, seen by the engine or by its own process.
        foreach (Exception error in new Exception[] { new InvalidOperationException("Protobuf parsing failed."), new InvalidDataException("bad header"), new IOException("C:\\models\\a.onnx") })
            Assert.Equal(sentence, ModelTexts.NotStarted(error, "Canary"));
        // What TypeWhisper itself knows says more.
        Assert.Equal("Windows blocked a file.", ModelTexts.NotStarted(new AppControlBlockedException("Windows blocked a file."), "Canary"));
        Assert.Equal("Your organization does not allow it.", ModelTexts.NotStarted(new ManagedPolicyDeniedException("model", "Your organization does not allow it."), "Canary"));
        Assert.Equal(stopped, ModelTexts.NotStarted(new TaskCanceledException(), "Canary"));
    }

    // The start page, the small window and the page with the models all show what the session returns, the start page in red.
    [Theory]
    [InlineData("LocalDictationSession.cs", "loadingModel is not null ? ModelTexts.NotStarted(ex, loadingModel)")]
    [InlineData("LocalDictationSession.cs", "ReferenceEquals(ex, Models.LoadFailure)")]
    [InlineData("StartPage.cs", "_model.Problem(_modelError ?? \"\")")]
    [InlineData("StartPage.cs", "_microphone.Problem(_microphoneError ?? \"\")")]
    public void EveryPageShowsWhatWentWrong(string file, string part) => Assert.Contains(part, SettingsPlacesTests.Source(file), StringComparison.Ordinal);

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
    [InlineData("Gemma could not be loaded: Failed to load model 'C:\\Users\\Someone\\Models\\gemma.gguf'")]
    [InlineData("")]
    [InlineData(null)]
    public void AFailureNeverNamesATechnicalError(string? reason) =>
        Assert.Equal("This model could not be started. Try again, restart TypeWhisper or choose another model.", ModelTexts.Failure(reason));

    [Fact]
    public void AFailureKeepsAReasonThatHelps() => Assert.All(["Finish dictation first.", "Free up space on C:\\ and try again."], reason => Assert.Equal(reason, ModelTexts.Failure(reason)));

    [Fact]
    public void EveryStateHasAButtonOrAWord()
    {
        foreach (var state in Enum.GetValues<ModelState>().Where(state => state != ModelState.Refused))
            Assert.True(ModelTexts.Action(state) is not null ^ ModelTexts.State(state) is not null, state.ToString());
    }
}
