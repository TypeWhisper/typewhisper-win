using System.Buffers.Binary;
using Microsoft.UI.Xaml;
using TypeWhisper.Core.Models;
using TypeWhisper.ModuleKit;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

// A module's transcription engine as the host runs it: wrapped in its adapter and registered with the plugin registry
// as a built-in plugin, with a test engine in place of a module's.
public sealed class ModuleTranscriptionEngineTests
{
    private static readonly ModuleTranscriptionModel Small = new("small", "Small", ["de", "en"], false, ModuleTranscriptionModelState.Downloaded)
    { Detail = "120 MB", Features = ModuleTranscriptionFeatures.Vocabulary | ModuleTranscriptionFeatures.WordTimestamps };
    private static readonly ModuleTranscriptionModel Plain = new("plain", "Plain", ["de", "en"], false, ModuleTranscriptionModelState.Downloaded);
    private static readonly ModuleTranscriptionModel Large = new("large", "Large", ["de", "en", "fr"], true, ModuleTranscriptionModelState.NotDownloaded);

    [Fact]
    public async Task AnEngineIsListedAsALocalTranscriptionProviderThatRunsInThisProcess()
    {
        await using var rig = await Rig.StartAsync(new TestEngine(Small, Large));

        var provider = Assert.Single(rig.Registry.TranscriptionProviders);
        Assert.Equal("test-engine", provider.PluginId);
        Assert.Equal("Test engine", provider.Name);
        Assert.True(provider.Ready);
        Assert.True(provider.SupportsPcm);
        Assert.Equal(ContentLocality.Local, provider.Locality);
        Assert.Equal("small", provider.SelectedModelId);
        Assert.Equal(["small", "large"], provider.Models.Select(model => model.Id));
        Assert.Equal(["de", "en"], provider.Models[0].LanguageCodes);
        Assert.Equal("120 MB", provider.Models[0].SizeDescription);
        Assert.Equal([true, false], provider.ModelStates.Select(model => model.Downloaded));
        Assert.Equal(["de", "en"], provider.SupportedLanguages);
        Assert.True(Assert.Single(rig.Registry.Snapshot()).BuiltIn);
        Assert.Same(rig.Adapter, await rig.Registry.UseTranscriptionAsync(provider.SelectionId, (engine, _) => Task.FromResult(engine)));
        var manifest = rig.Adapter.Manifest;
        Assert.Equal(PluginLocality.Local, manifest.ResolvedLocality);
        Assert.Equal(["transcription"], manifest.ResolvedCategories);
    }

    [Fact]
    public async Task DictionaryTermsAreOfferedOnlyWhileTheSelectedModelFavorsThem()
    {
        var engine = new TestEngine(Small, Plain);
        await using var rig = await Rig.StartAsync(engine);
        Assert.True(rig.Adapter.SupportsDictionaryTerms);

        await rig.Registry.SelectModelAsync(rig.Registry.TranscriptionProviders.Single().ModelStates.Single(model => model.ModelId == "plain"));

        Assert.Equal("plain", engine.SelectedModelId);
        Assert.Contains("prepare plain", engine.Calls);
        Assert.False(rig.Adapter.SupportsDictionaryTerms);
    }

    [Fact]
    public async Task ATranscriptionLoadsTheModelAndPassesTheLanguageTermsAndTimestampRequest()
    {
        var engine = new TestEngine(Small);
        await using var rig = await Rig.StartAsync(engine);

        var result = await rig.TranscribeAsync("de-DE", ["TypeWhisper", "Acme, Inc."]);

        Assert.Equal(["prepare small", "transcribe"], engine.Calls);
        var request = Assert.Single(engine.Requests);
        Assert.Equal("small", request.ModelId);
        Assert.Equal(1600, request.Samples.Length);
        Assert.Equal("de", request.Language);
        Assert.Equal(["TypeWhisper", "Acme, Inc."], request.Vocabulary);
        Assert.True(request.WantsWordTimestamps);
        Assert.Equal("hello world", result.Text);
        Assert.Equal(["hello", "world"], result.TokenTimings.Select(word => word.Text));
        Assert.Equal(0.5, result.TokenTimings[1].StartSeconds);
        Assert.Equal(("hello world", 0.0, 1.0), (result.Segments[0].Text, result.Segments[0].Start, result.Segments[0].End));
    }

    [Fact]
    public async Task AModelWithoutFeaturesGetsNeitherTermsNorTimestampRequests()
    {
        var engine = new TestEngine(Plain);
        await using var rig = await Rig.StartAsync(engine);

        var result = await rig.TranscribeAsync("de", ["TypeWhisper"]);

        var request = Assert.Single(engine.Requests);
        Assert.Empty(request.Vocabulary);
        Assert.False(request.WantsWordTimestamps);
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public async Task TermsArriveWholeFromTheStructuredPromptAndFromAnOlderDelimitedOne()
    {
        var engine = new TestEngine(Small with { State = ModuleTranscriptionModelState.Loaded });
        await using var rig = await Rig.StartAsync(engine);
        Assert.True(rig.Adapter.SupportsStructuredDictionaryTerms);

        await rig.Adapter.TranscribePcmWithPromptAsync(new float[16], "de", false, PluginDictionaryTerms.CreateStructuredPrompt(["Acme, Inc.", "C#"]), default);
        await rig.Adapter.TranscribePcmWithPromptAsync(new float[16], "de", false, "Alpha, Beta", default);

        Assert.Equal(["Acme, Inc.", "C#"], engine.Requests[0].Vocabulary);
        Assert.Equal(["Alpha", "Beta"], engine.Requests[1].Vocabulary);
    }

    [Theory]
    [InlineData("de", "de,en", false, "", "de")]
    [InlineData("de-DE", "de,en", false, "", "de")]
    [InlineData("en-US", "en-US,de", false, "", "en-US")]
    [InlineData(null, "de,en", false, "en", "en")]
    [InlineData("auto", "de,en", false, "", "de")]
    [InlineData("fr", "de,en", false, "fr,en", "en")]
    [InlineData("fr", "de,en", true, "en", null)]
    [InlineData(null, "de,en", true, "en", null)]
    public void AModelAlwaysGetsOneOfItsLanguagesUnlessItDetectsTheLanguage(string? language, string languages, bool detects, string preferred,
        string? expected)
    {
        var model = new ModuleTranscriptionModel("model", "Model", languages.Split(','), detects, ModuleTranscriptionModelState.Loaded);

        Assert.Equal(expected, ModuleTranscriptionEngineAdapter.RequestLanguage(language, model,
            preferred.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    [Fact]
    public async Task ProgressCarriesThePreviewAndStopsTheEngineWhenTheHostNoLongerWantsTheResult()
    {
        var seen = new List<bool>();
        var engine = new TestEngine(Small with { State = ModuleTranscriptionModelState.Loaded })
        {
            Transcribe = (_, progress, _) =>
            {
                seen.Add(progress(new(0.5, 1, null)));
                seen.Add(progress(new(0.5, 1, "hel")));
                seen.Add(progress(new(1, 1, "hello")));
                return Task.FromResult(new ModuleTranscriptionResult("hello"));
            }
        };
        await using var rig = await Rig.StartAsync(engine);
        var previews = new List<string>();

        await rig.Adapter.TranscribeStreamingAsync(Wave(new float[160]), "de", false, null, preview => { previews.Add(preview); return preview != "hello"; }, default);

        Assert.Equal([true, true, false], seen);
        Assert.Equal(["hel", "hello"], previews);
        Assert.Equal(160, Assert.Single(engine.Requests).Samples.Length);

        // A cancelled transcription answers every progress report with false; the engine stops with a cancellation.
        using var cancellation = new CancellationTokenSource();
        seen.Clear();
        engine.Transcribe = (_, progress, ct) =>
        {
            cancellation.Cancel();
            seen.Add(progress(new(0, 1)));
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new ModuleTranscriptionResult("never"));
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Adapter.TranscribePcmAsync(new float[16], "de", false, cancellation.Token));
        Assert.Equal([false], seen);
    }

    [Fact]
    public async Task AnUnavailableEngineIsNotReadyNamesItsReasonAndReturnsOnceAvailable()
    {
        var engine = new TestEngine(Small);
        await using var rig = await Rig.StartAsync(engine);
        var changes = 0;
        rig.Adapter.StateChanged += () => changes++;

        engine.SetAvailability(ModuleTranscriptionAvailability.Unavailable("This PC lacks a device the engine needs."));
        await rig.Registry.RefreshCapabilitiesAsync();

        Assert.Equal(1, changes);
        Assert.False(rig.Registry.TranscriptionProviders.Single().Ready);
        Assert.Equal("This PC lacks a device the engine needs.", rig.Adapter.UnavailableReason);
        var unavailable = await Assert.ThrowsAsync<ModuleEngineUnavailableException>(() => rig.TranscribeAsync("de"));
        Assert.Equal("This PC lacks a device the engine needs.", unavailable.Message);
        Assert.DoesNotContain("transcribe", engine.Calls);

        engine.SetAvailability(ModuleTranscriptionAvailability.Available);
        await rig.Registry.RefreshCapabilitiesAsync();

        Assert.Equal(2, changes);
        Assert.True(rig.Registry.TranscriptionProviders.Single().Ready);
        Assert.Equal("hello world", (await rig.TranscribeAsync("de")).Text);
    }

    [Fact]
    public void AnotherLocalProviderStandsInOnlyWhileTheChosenEngineIsUnavailable()
    {
        var unavailable = new HashSet<string>(StringComparer.Ordinal) { "test-engine" };
        string? Reason(string id) => unavailable.Contains(id) ? "unavailable" : null;
        DictationProviderOption Provider(string id, bool cloud = false, bool ready = true, string? refusal = null) =>
            new(id, id, id, true, true, cloud, "model", [new("model", "Model", ready)]) { Refusal = refusal };
        var providers = new[]
        {
            Provider("test-engine"), Provider("cloud", cloud: true), Provider("not-ready", ready: false), Provider("refused", refusal: "Not allowed"),
            Provider("other-engine"), Provider("local")
        };
        unavailable.Add("other-engine");

        Assert.Equal("local", ModuleEngineFallback.Choose("test-engine", Reason, providers));
        // Audio never moves to a cloud service; without a stand-in the choice stays and names its reason.
        Assert.Equal("test-engine", ModuleEngineFallback.Choose("test-engine", Reason, providers.Where(item => item.Id != "local").ToArray()));
        // The user's choice applies again once the engine is available, and other providers are never replaced.
        unavailable.Remove("test-engine");
        Assert.Equal("test-engine", ModuleEngineFallback.Choose("test-engine", Reason, providers));
        Assert.Equal("cloud", ModuleEngineFallback.Choose("cloud", Reason, providers));
    }

    [Fact]
    public async Task AnIdleModelIsReleasedAndTheNextTranscriptionLoadsItAgain()
    {
        var engine = new TestEngine(Small);
        await using var rig = await Rig.StartAsync(engine);
        await rig.TranscribeAsync("de");
        Assert.Equal(["prepare small", "transcribe"], engine.Calls);

        rig.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.DoesNotContain("unload", engine.Calls);
        await AdvanceUntilAsync(rig, () => engine.Calls.Contains("unload"));
        Assert.Equal(ModuleTranscriptionModelStateKind.Downloaded, engine.Models.Single().State.Kind);

        await rig.TranscribeAsync("de");
        Assert.Equal(["prepare small", "transcribe", "unload", "prepare small", "transcribe"], engine.Calls);
    }

    [Fact]
    public async Task AFailedPreparationIsTheTranscriptionsError()
    {
        var engine = new TestEngine(Small) { PrepareFailure = new InvalidOperationException("The model files are damaged.") };
        await using var rig = await Rig.StartAsync(engine);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.TranscribeAsync("de"));

        Assert.Equal("The model files are damaged.", failure.Message);
        Assert.DoesNotContain("transcribe", engine.Calls);
    }

    [Fact]
    public async Task TheManagedSettingsDecideWhetherAModelDownloads()
    {
        var engine = new TestEngine(Small, Large);
        await using var rig = await Rig.StartAsync(engine);
        rig.Policy = ManagedProviderPolicy.None with { ModelDownloadsAllowed = false };
        var large = rig.Registry.TranscriptionProviders.Single().ModelStates.Single(model => model.ModelId == "large");

        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => rig.Registry.DownloadModelAsync(large));
        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => rig.Adapter.LoadModelAsync("large", default));
        Assert.DoesNotContain("prepare large", engine.Calls);

        rig.Policy = ManagedProviderPolicy.None;
        var progress = new List<double>();
        await rig.Registry.DownloadModelAsync(large, new SynchronousProgress(progress.Add));
        await rig.Registry.RefreshCapabilitiesAsync();

        Assert.Contains("prepare large", engine.Calls);
        Assert.Contains(0.5, progress);
        Assert.True(rig.Registry.TranscriptionProviders.Single().ModelStates.Single(model => model.ModelId == "large").Downloaded);
    }

    [Fact]
    public async Task ADeletedModelIsNotDownloadedAgainByATranscription()
    {
        var engine = new TestEngine(Small);
        await using var rig = await Rig.StartAsync(engine);
        var small = rig.Registry.TranscriptionProviders.Single().ModelStates.Single();

        await rig.Registry.RemoveModelAsync(small);
        await rig.Registry.RefreshCapabilitiesAsync();

        Assert.Equal(["unload", "delete small"], engine.Calls);
        Assert.False(rig.Registry.TranscriptionProviders.Single().Ready);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Adapter.TranscribePcmAsync(new float[16], "de", false, default));
        Assert.Equal(["unload", "delete small"], engine.Calls);
    }

    [Fact]
    public async Task TurningTheEngineOffOnlyTakesItOutOfTheListsAndItsCodeStaysLoaded()
    {
        var engine = new TestEngine(Small);
        await using var rig = await Rig.StartAsync(engine);

        Assert.Null(await rig.Registry.SetEnabledAsync("test-engine", false));

        Assert.Empty(rig.Registry.TranscriptionProviders);
        Assert.Equal(["unload"], engine.Calls);
        Assert.Null(await rig.Registry.SetEnabledAsync("test-engine", true));
        Assert.Same(rig.Adapter, await rig.Registry.UseTranscriptionAsync(rig.SelectionId, (used, _) => Task.FromResult(used)));
        Assert.Equal("hello world", (await rig.TranscribeAsync("de")).Text);
    }

    [Fact]
    public async Task AManagedSettingThatRefusesTheEngineTakesItOutUntilItAllowsItAgain()
    {
        var engine = new TestEngine(Small);
        await using var rig = await Rig.StartAsync(engine);

        rig.Policy = ManagedProviderPolicy.None with { AllowedPlugins = new HashSet<string>(["another-plugin"], StringComparer.OrdinalIgnoreCase) };
        await rig.Registry.ReapplyPolicyAsync();
        Assert.Empty(rig.Registry.TranscriptionProviders);

        rig.Policy = ManagedProviderPolicy.None;
        await rig.Registry.ReapplyPolicyAsync();
        Assert.Equal("hello world", (await rig.TranscribeAsync("de")).Text);
    }

    [Fact]
    public async Task ATranscriptionQueuedBeforeTheEngineWasTurnedOffDoesNotRun()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = new TestEngine(Small with { State = ModuleTranscriptionModelState.Loaded })
        {
            Transcribe = async (_, _, _) =>
            {
                started.TrySetResult();
                await release.Task;
                return new ModuleTranscriptionResult("first");
            }
        };
        await using var rig = await Rig.StartAsync(engine);
        var first = rig.TranscribeAsync("de");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = rig.TranscribeAsync("de");

        var disabling = rig.Registry.SetEnabledAsync("test-engine", false);
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        await Assert.ThrowsAnyAsync<Exception>(() => first);
        Assert.Null(await disabling);
        Assert.Single(engine.Requests);
    }

    [Fact]
    public void TheHostReadsTheWaveItSendsAndRefusesOtherFormats()
    {
        Assert.Equal([0f, 0.5f, -0.5f], ModuleTranscriptionEngineAdapter.ReadWave(Wave([0f, 0.5f, -0.5f])));
        Assert.Throws<NotSupportedException>(() => ModuleTranscriptionEngineAdapter.ReadWave(Wave([0f], sampleRate: 44100)));
        Assert.Throws<InvalidDataException>(() => ModuleTranscriptionEngineAdapter.ReadWave([1, 2, 3]));
    }

    [Fact]
    public void TheCatalogAcceptsEnginesWhoseIdentifiersCanNameAFolderOnce()
    {
        var reports = new List<string>();
        var contributions = new ModuleContributions();
        foreach (var id in new[] { "test-engine", "TEST-ENGINE", "not valid!", "CON" })
            contributions.TranscriptionEngines.Add(new TestEngine(Small) { Id = id });
        contributions.TranscriptionEngines.Add(new TestEngine(Small) { Id = null! });

        var catalog = ModuleContributionCatalog.Resolve(contributions, reports.Add);

        Assert.Equal(["test-engine"], catalog.TranscriptionEngines.Select(engine => engine.Id));
        Assert.Equal(
        [
            "modules.contribution.rejected kind=transcription-engine id=CON reason=incomplete",
            "modules.contribution.rejected kind=transcription-engine id=TEST-ENGINE reason=duplicate",
            "modules.contribution.rejected kind=transcription-engine reason=invalid-id",
            "modules.contribution.rejected kind=transcription-engine reason=invalid-id"
        ], reports.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ABuiltInEngineKeepsItsIdentifierIgnoringCase()
    {
        await using var rig = await Rig.StartAsync(new TestEngine(Small));
        var second = new ModuleTranscriptionEngineAdapter(new TestEngine(Small) { Id = "Test-Engine" }, "1.3.2", () => null, () => [], (_, _) => { });

        Assert.False(rig.Registry.RegisterBuiltIn(second.Manifest, second));
        Assert.True(rig.Store.IsReservedId!("TEST-ENGINE"));
    }

    [Fact]
    public void AnEngineIconComesFromTheModuleAndFallsBackWhenItFails()
    {
        var reports = new List<string>();
        var adapter = new ModuleTranscriptionEngineAdapter(new TestEngine(Small) { IconFails = true }, "1.3.2", () => null, () => [],
            (stage, _) => reports.Add(stage));
        ModuleEngineIcons.Register(adapter.Id, adapter.CreateIcon);
        try
        {
            Assert.Null(ModuleEngineIcons.Create("TEST-ENGINE"));
            Assert.Equal(["modules.transcription-engine.icon-failed engine=test-engine"], reports);
            Assert.Null(ModuleEngineIcons.Create("another-engine"));
            Assert.Null(ModuleEngineIcons.Create(null));
        }
        finally
        {
            ModuleEngineIcons.Unregister(adapter.Id);
        }
    }

    [Fact]
    public void TheManifestDescribesTheEngineInItsOwnWordsAndFallsBackToAGenericLine()
    {
        var reports = new List<string>();
        var described = new ModuleTranscriptionEngineAdapter(new TestEngine(Small) { DescriptionText = () => "  Runs on the GPU.  " }, "1.3.2",
            () => null, () => [], (stage, _) => reports.Add(stage));
        var silent = new ModuleTranscriptionEngineAdapter(new TestEngine(Small), "1.3.2", () => null, () => [], (stage, _) => reports.Add(stage));
        var failing = new ModuleTranscriptionEngineAdapter(new TestEngine(Small) { DescriptionText = () => throw new InvalidOperationException("no text") },
            "1.3.2", () => null, () => [], (stage, _) => reports.Add(stage));

        Assert.Equal("Runs on the GPU.", described.Manifest.Description);
        Assert.Equal(silent.Manifest.Description, failing.Manifest.Description);
        Assert.False(string.IsNullOrWhiteSpace(silent.Manifest.Description));
        Assert.Equal(["modules.transcription-engine.description-failed engine=test-engine"], reports);
    }

    [Fact]
    public void OnlyAnEngineThatLacksNothingButPremiumIsOfferedForPremium()
    {
        var engine = new TestEngine(Small);
        var adapter = new ModuleTranscriptionEngineAdapter(engine, "1.3.2", () => null, () => [], (_, _) => { });
        Assert.False(adapter.NeedsPremium);

        engine.SetAvailability(ModuleTranscriptionAvailability.PremiumRequired("Needs Premium."));
        Assert.True(adapter.NeedsPremium);
        Assert.Equal("Needs Premium.", adapter.UnavailableReason);
        Assert.False(adapter.IsConfigured);

        engine.SetAvailability(ModuleTranscriptionAvailability.Unavailable("Needs a newer graphics card."));
        Assert.False(adapter.NeedsPremium);
        Assert.Equal("Needs a newer graphics card.", adapter.UnavailableReason);
        Assert.Throws<ArgumentException>(() => ModuleTranscriptionAvailability.PremiumRequired(" "));
    }

    private static async Task AdvanceUntilAsync(Rig rig, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The idle model was not released.");
            await Task.Delay(10);
            rig.Time.Advance(ModelIdleTimer.RetryDelay);
        }
    }

    private static byte[] Wave(float[] samples, int sampleRate = 16000)
    {
        var data = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), (short)Math.Round(samples[i] * 32768f, MidpointRounding.AwayFromZero));
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8); writer.Write(36 + data.Length); writer.Write("WAVE"u8);
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(sampleRate);
        writer.Write(sampleRate * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(data.Length); writer.Write(data);
        writer.Flush();
        return stream.ToArray();
    }

    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _root = Path.Join(Path.GetTempPath(), "module-engine-" + Guid.NewGuid().ToString("N"));
        private readonly HttpClient _http = new();
        internal ManualTimeProvider Time { get; } = new();
        internal ManagedProviderPolicy Policy { get; set; } = ManagedProviderPolicy.None;
        internal PortablePluginStore Store { get; private set; } = null!;
        internal PortablePluginRuntimeRegistry Registry { get; private set; } = null!;
        internal ModuleTranscriptionEngineAdapter Adapter { get; private set; } = null!;
        internal List<string> Failures { get; } = [];

        internal static async Task<Rig> StartAsync(TestEngine engine)
        {
            var rig = new Rig();
            var version = new Version(1, 3, 2);
            rig.Store = new(Path.Join(rig._root, "store"), version, rig._http);
            rig.Registry = new(rig.Store, version, id => new VocabularyHostServices(Path.Join(rig._root, "data", id)), policy: () => rig.Policy)
            { IdleUnloadPolicy = new(60, rig.Time) };
            rig.Store.IsReservedId = rig.Registry.IsBuiltIn;
            rig.Adapter = new(engine, version.ToString(), () => rig.Policy.ModelDownloadRefusal(), () => [], (stage, _) => rig.Failures.Add(stage));
            Assert.True(rig.Registry.RegisterBuiltIn(rig.Adapter.Manifest, rig.Adapter));
            await rig.Store.InitializeAsync();
            await rig.Registry.InitializeAsync();
            return rig;
        }

        internal string SelectionId => Registry.TranscriptionProviders.Single().SelectionId;

        // As dictation decodes: through the registry's lease and the host's routing of terms and languages.
        internal Task<PluginTranscriptionResult> TranscribeAsync(string? language, IReadOnlyList<string>? terms = null) =>
            Registry.UseTranscriptionAsync(SelectionId, (engine, token) => LanguageHintTranscription.DecodeAsync(engine, new float[1600],
                () => throw new InvalidOperationException("The engine takes samples."), language, [], false, token, terms));

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            _http.Dispose();
            Assert.Empty(Failures);
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // A module's engine as the contract describes it. The host serializes its calls, so plain lists suffice.
    private sealed class TestEngine(params ModuleTranscriptionModel[] models) : IModuleTranscriptionEngine
    {
        private readonly object _sync = new();
        private readonly List<ModuleTranscriptionModel> _models = [.. models];
        private ModuleTranscriptionAvailability _availability = ModuleTranscriptionAvailability.Available;

        public string Id { get; init; } = "test-engine";
        public string DisplayName => "Test engine";
        public ModuleTranscriptionAvailability Availability { get { lock (_sync) return _availability; } }
        public IReadOnlyList<ModuleTranscriptionModel> Models { get { lock (_sync) return [.. _models]; } }
        public string? SelectedModelId { get; private set; } = models.FirstOrDefault()?.Id;
        public event EventHandler? Changed;

        internal List<string> Calls { get; } = [];
        internal List<ModuleTranscriptionRequest> Requests { get; } = [];
        internal Exception? PrepareFailure { get; init; }
        internal Func<ModuleTranscriptionRequest, Func<ModuleTranscriptionProgress, bool>, CancellationToken, Task<ModuleTranscriptionResult>>? Transcribe { get; set; }

        internal void SetAvailability(ModuleTranscriptionAvailability availability)
        {
            lock (_sync) _availability = availability;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        private void SetState(string id, ModuleTranscriptionModelState state)
        {
            lock (_sync)
            {
                var index = _models.FindIndex(model => model.Id == id);
                _models[index] = _models[index] with { State = state };
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void SelectModel(string id)
        {
            SelectedModelId = id;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public Task PrepareAsync(string modelId, CancellationToken cancellationToken)
        {
            Calls.Add("prepare " + modelId);
            if (PrepareFailure is { } failure) throw failure;
            if (!Models.Single(model => model.Id == modelId).State.IsDownloaded)
            {
                SetState(modelId, ModuleTranscriptionModelState.Downloading(0.5));
                SetState(modelId, ModuleTranscriptionModelState.Downloaded);
            }
            SetState(modelId, ModuleTranscriptionModelState.Loading);
            SetState(modelId, ModuleTranscriptionModelState.Loaded);
            return Task.CompletedTask;
        }

        public void Unload()
        {
            Calls.Add("unload");
            foreach (var model in Models.Where(model => model.State.Kind == ModuleTranscriptionModelStateKind.Loaded))
                SetState(model.Id, ModuleTranscriptionModelState.Downloaded);
        }

        public Task DeleteModelAsync(string id, CancellationToken cancellationToken)
        {
            Calls.Add("delete " + id);
            SetState(id, ModuleTranscriptionModelState.NotDownloaded);
            return Task.CompletedTask;
        }

        public Task<ModuleTranscriptionResult> TranscribeAsync(ModuleTranscriptionRequest request, Func<ModuleTranscriptionProgress, bool> progress,
            CancellationToken cancellationToken)
        {
            Calls.Add("transcribe");
            Requests.Add(request);
            return Transcribe?.Invoke(request, progress, cancellationToken) ?? Task.FromResult(new ModuleTranscriptionResult("  hello world  ")
            {
                Segments = [new("hello world", 0, 1)],
                Words = [new("hello", 0, 0.5), new("world", 0.5, 1)]
            });
        }

        public UIElement? CreateSettingsContent() => null;

        internal bool IconFails { get; init; }
        internal Func<string> DescriptionText { get; init; } = () => "";
        public string Description => DescriptionText();

        public UIElement? CreateIcon() => IconFails ? throw new InvalidOperationException("The icon failed.") : null;
    }
}
