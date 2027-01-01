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
    public void TheLargeFileOfAModelIsCalledThat()
    {
        (string Id, string Name)[] all = [("e4b-q4", "Gemma 4 E4B (Q4_K_M)"), ("e4b-q8", "Gemma 4 E4B (Q8_0)"), ("e2b-q4", "Gemma 4 E2B (Q4_K_M)")];
        Assert.Equal(["Gemma 4 E4B", "Gemma 4 E4B, large file", "Gemma 4 E2B"], all.Select(model => ModelTexts.Name(model.Id, model.Name, true, all)));
        Assert.Equal([null, "e4b-q4", null], all.Select(model => ModelTexts.SmallerOf(model.Id, model.Name, all)));
        // The name of a service's model can be one that somebody typed.
        Assert.Equal("Gemma 4 E4B (Q8_0)", ModelTexts.Name("e4b-q8", "Gemma 4 E4B (Q8_0)", false, all));
        // The same model from two sources is no other one.
        Assert.Equal("Gemma 4 E2B", ModelTexts.Name("e2b-q4", "Gemma 4 E2B (Q4_K_M)", true, [("e2b-q4", "Gemma 4 E2B")]));
        Assert.Equal("GigaAM v3 (Russian, with punctuation)", ModelTexts.Name("rnnt", "GigaAM v3 (Russian, with punctuation)", true, [("ctc", "GigaAM v3 (Russian)")]));
    }

    [Fact]
    public void ModelsThatWouldBeCalledTheSameKeepWhatIsInBrackets()
    {
        (string Id, string Name)[] three = [("q4", "Cohere (Q4_K)"), ("q5", "Cohere (Q5_0)"), ("q8", "Cohere (Q8_0)")];
        Assert.Equal(three.Select(model => model.Name), three.Select(model => ModelTexts.Name(model.Id, model.Name, true, three)));
        (string Id, string Name)[] whole = [("base", "Base"), ("base-q5", "Base (Q5_0)")];
        Assert.Equal(whole.Select(model => model.Name), whole.Select(model => ModelTexts.Name(model.Id, model.Name, true, whole)));
        Assert.All(three.Concat(whole), model => Assert.Null(ModelTexts.SmallerOf(model.Id, model.Name, model.Id.StartsWith('q') ? three : whole)));
    }

    [Fact]
    public void ManyFilesOfAModelStandInOneRow()
    {
        (string Id, string Name)[] all = [("q4", "Cohere (Q4_K)"), ("q5", "Cohere (Q5_0)"), ("q8", "Cohere (Q8_0)"), ("2-q5", "Cohere 2 (Q5_K)"), ("2-q8", "Cohere 2 (Q8_0)")];
        Assert.Equal(["Cohere", "Cohere", "Cohere", null, null], all.Select(model => ModelTexts.OneOf(model.Id, model.Name, all)));
        ModelEntry File(string name, ModelState state = ModelState.Available) => Entry(name, ContentLocality.Local, state) with { OneOf = "Cohere" };
        var q4 = File("q4"); var q5 = File("q5"); var alone = Entry("2-q5", ContentLocality.Local, ModelState.Available);
        Assert.Equal([q4, q5], ModelTexts.Folded([q4, alone, q5]));
        // One that is downloading, recommended or could not be downloaded stays visible, and a single one needs no other row.
        Assert.Equal([q4, q5], ModelTexts.Folded([q4, q5, File("q8", ModelState.Downloading)]));
        Assert.Empty(ModelTexts.Folded([q4, q5 with { Note = "No room" }, File("q8") with { Facts = q4.Facts with { Recommended = true } }]));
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

    private static ModelEntry Entry(string name, ContentLocality place, ModelState state = ModelState.Ready) => new(name, "local", "plugin", name, name, "Plugin", new(true, place, 25, "~1.5 GB + local runtime"), state);

    [Fact]
    public void AModelStandsWhereItWorksAndADownloadStaysWhereItWas()
    {
        Assert.Equal(ModelPlace.Here, ModelTexts.PlaceOf(Entry("a", ContentLocality.Local)));
        Assert.Equal(ModelPlace.Cloud, ModelTexts.PlaceOf(Entry("a", ContentLocality.Cloud, ModelState.NeedsKey)));
        // Nobody knows where a server of the user's own is.
        Assert.Equal(ModelPlace.Own, ModelTexts.PlaceOf(Entry("a", ContentLocality.Configurable)));
        foreach (var state in new[] { ModelState.Available, ModelState.Downloading, ModelState.Loading, ModelState.Refused })
            Assert.Equal(ModelPlace.More, ModelTexts.PlaceOf(Entry("a", ContentLocality.Local, state) with { Downloaded = false }));
        Assert.Equal(ModelPlace.Here, ModelTexts.PlaceOf(Entry("a", ContentLocality.Local, ModelState.Removing)));
    }

    [Fact]
    public void RecommendedModelsComeFirstThenThoseWithFewErrors()
    {
        var good = Entry("good", ContentLocality.Local); var bad = Entry("bad", ContentLocality.Local); var unknown = Entry("unknown", ContentLocality.Local);
        var recommended = Entry("recommended", ContentLocality.Local); recommended = recommended with { Facts = recommended.Facts with { Recommended = true } };
        var large = Entry("large", ContentLocality.Local) with { SmallerModelId = "recommended" };
        var errors = new Dictionary<string, ModelErrors> { ["good"] = new(7), ["bad"] = new(15), ["recommended"] = new(9), ["large"] = new(6) };
        Assert.Equal(["recommended", "good", "bad", "unknown", "large"],
            ModelTexts.Ordered([large, unknown, bad, good, recommended], entry => errors.TryGetValue(entry.Name, out var known) ? known : null).Select(entry => entry.Name));
    }

    [Fact]
    public void ARowSaysOnlyWhatStandsNowhereElse()
    {
        var entry = Entry("Cohere", ContentLocality.Local);
        Assert.Equal("25 languages", ModelTexts.Line(entry, false));
        Assert.Equal("25 languages, same accuracy, also downloads its program", ModelTexts.Line(entry with { Downloaded = false }, true));
        Assert.Equal("Needs your API key", ModelTexts.Line(new("g", "groq", "groq", null, "Groq", "Groq", new(true, ContentLocality.Cloud), ModelState.NeedsKey), false));
        Assert.Equal("1.5 GB", ModelTexts.Size("~1.5 GB + local runtime"));
        Assert.Equal("1,5 GB", ModelTexts.Size("~1.5 GB", "de"));
        Assert.Equal("670 MB", ModelTexts.Size("~670 MB", "de"));
        Assert.Null(ModelTexts.Size(null));
    }

    [Fact]
    public void TheModelInUseSaysWhereItWorks()
    {
        Assert.Equal("25 languages, on this PC", ModelTexts.InUse(Entry("Cohere", ContentLocality.Local, ModelState.InUse)));
        Assert.Equal("ElevenLabs, in the cloud, your recording leaves this PC",
            ModelTexts.InUse(new("e", "elevenlabs", "elevenlabs", null, "ElevenLabs", "ElevenLabs", new(true, ContentLocality.Cloud, Model: "Scribe v3"), ModelState.InUse)));
    }

    [Fact]
    public void OnlyServicesTheUserDoesNotHaveAreSuggested()
    {
        Assert.Equal("Deepgram, OpenAI, Soniox and more", ModelTexts.OtherServices([]));
        Assert.Equal("OpenAI, ElevenLabs, Groq and more", ModelTexts.OtherServices(["com.typewhisper.deepgram", "com.typewhisper.soniox"]));
        Assert.Equal("", ModelTexts.OtherServices(["com.typewhisper.deepgram", "com.typewhisper.soniox", "com.typewhisper.openai", "com.typewhisper.groq"]));
    }

    [Theory]
    [InlineData("de-DE,en", "en", "de")]
    [InlineData("en", "de", "en")]
    // Without a language the model finds out by itself.
    [InlineData("", "de", "de")]
    [InlineData("", "ja", null)]
    // German recordings say nothing about French.
    [InlineData("fr,de", "de", null)]
    public void ErrorsAreThoseOfTheLanguageTheUserSpeaks(string spoken, string app, string? tested) =>
        Assert.Equal(tested, ModelAccuracy.Tested(spoken.Split(',', StringSplitOptions.RemoveEmptyEntries), app));

    [Fact]
    public void OnlyMeasuredModelsShowErrors()
    {
        Assert.Equal("", ModelAccuracy.Text(ModelAccuracy.Of("com.typewhisper.assemblyai", "assemblyai-stt-3-7", "de")));
        Assert.Equal("", ModelAccuracy.Short(null));
        Assert.Null(ModelAccuracy.Of("com.typewhisper.elevenlabs", null, "de"));
        // ElevenLabs hears a dictation live or as a whole.
        Assert.Equal("7 to 9 errors in 100 words", ModelAccuracy.Text(ModelAccuracy.Of("com.typewhisper.elevenlabs", "scribe_v3", "de")));
        Assert.Equal("11 errors in 100 words", ModelAccuracy.Text(ModelAccuracy.Of("com.typewhisper.sherpa-onnx", "parakeet-tdt-0.6b", "de")));
        // The service hears only English.
        Assert.Null(ModelAccuracy.Of("com.typewhisper.speechify", "homer-1.0", "de"));
        Assert.Equal("5–7% errors", ModelAccuracy.Short(ModelAccuracy.Of("com.typewhisper.speechify", "homer-1.0", "en")));
        // Only measured on another system so far.
        Assert.Equal("8 errors in 100 words", ModelAccuracy.Text(ModelAccuracy.Of("com.typewhisper.cohere-transcribe", "cohere-transcribe-2-nano-q8_0", "de")));
        // This size was not measured, although others of the same model were.
        Assert.Null(ModelAccuracy.Of("com.typewhisper.cohere-transcribe", "cohere-transcribe-03-2026-q4_k", "de"));
        Assert.Equal("5% errors", ModelAccuracy.Short(new(5)));
        Assert.Equal("7–9% errors", ModelAccuracy.Short(new(7, 9)));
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
    public void ANewerVersionIsOfferedForAModelOnThisPcWhereDownloadsAreAllowed()
    {
        const string summary = "A little faster, needs less memory.";
        foreach (var state in new[] { ModelState.Ready, ModelState.InUse })
        {
            Assert.Equal(new ModelNewerVersion(622_000_000, summary), ModelTexts.Newer(state, 622_000_000, summary, null, false, null));
            Assert.Null(ModelTexts.Newer(state, null, null, null, false, null));
            Assert.Null(ModelTexts.Newer(state, 622_000_000, summary, "Your organization turned this off.", false, null));
            Assert.Equal(new ModelNewerVersion(622_000_000, summary, true, .5), ModelTexts.Newer(state, 622_000_000, summary, null, true, .5));
        }
        Assert.All(new[] { ModelState.Available, ModelState.Downloading, ModelState.Removing, ModelState.Refused },
            state => Assert.Null(ModelTexts.Newer(state, 622_000_000, summary, null, false, null)));
        Loc.Use("de");
        Assert.Equal("Etwas schneller, braucht weniger Arbeitsspeicher.", ModelTexts.Newer(ModelState.Ready, 1, summary, null, false, null)!.Benefit);
        Assert.Equal("From another plugin.", ModelTexts.Newer(ModelState.Ready, 1, "From another plugin.", null, false, null)!.Benefit);
    }

    [Theory]
    [InlineData("en", null, 652_000_000, "652 MB")]
    [InlineData("en", .5, 652_000_000, "326 of 652 MB")]
    [InlineData("en", null, 989_800_000, "990 MB")]
    [InlineData("en", .999, 989_800_000, "988 of 990 MB")]
    [InlineData("en", 0.0, 2_409_000_000, "0.0 of 2.4 GB")]
    [InlineData("en", 1.0, 2_409_000_000, "2.4 of 2.4 GB")]
    [InlineData("de", .5, 2_409_000_000, "1,2 von 2,4 GB")]
    public void AnAmountUsesTheUnitOfTheWholeDownload(string language, double? share, long bytes, string expected)
    { Loc.Use(language); Assert.Equal(expected, ModelTexts.Amount(share, bytes)); }

    [Fact]
    public void EveryStateHasAButtonOrAWord()
    {
        foreach (var state in Enum.GetValues<ModelState>().Where(state => state != ModelState.Refused))
            Assert.True(ModelTexts.Action(state) is not null ^ ModelTexts.State(state) is not null, state.ToString());
    }
}
