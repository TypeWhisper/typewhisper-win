using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.PortableFixture;

// Plugins whose code is part of the host, such as the transcription engines modules add.
public sealed partial class PortablePluginRuntimeRegistryTests
{
    private static PluginManifest BuiltInManifest(string id) => new()
    {
        Id = id, Name = "Built-in engine", Version = "1.0.0", AssemblyName = "host.dll", PluginClass = "Host.Engine",
        Categories = ["transcription"], Locality = PluginLocalityValues.Local, IsLocal = true
    };

    [Fact]
    public async Task ABuiltInPluginStartsEnabledAndIsListedAsALocalEngine()
    {
        var store = await Store();
        var engine = new BuiltInEngine("test-engine");
        await using var registry = Registry(store);
        Assert.True(registry.RegisterBuiltIn(BuiltInManifest(engine.PluginId), engine));
        await registry.InitializeAsync();

        var state = Assert.Single(registry.Snapshot(), item => item.PluginId == engine.PluginId);
        Assert.True(state.Enabled);
        Assert.True(state.BuiltIn);
        Assert.True(registry.IsBuiltIn("TEST-ENGINE"));
        var provider = Assert.Single(registry.TranscriptionProviders);
        Assert.Equal(engine.PluginId, provider.PluginId);
        Assert.Equal(TypeWhisper.Core.Models.ContentLocality.Local, provider.Locality);
        // It runs in this process: the registry hands out the engine itself.
        Assert.Same(engine, await registry.UseTranscriptionAsync(provider.SelectionId, (used, _) => Task.FromResult(used)));
    }

    [Fact]
    public async Task AnIdentifierIsTakenByOneBuiltInPluginIgnoringCase()
    {
        var store = await Store();
        await using var registry = Registry(store);
        Assert.True(registry.RegisterBuiltIn(BuiltInManifest("test-engine"), new BuiltInEngine("test-engine")));

        Assert.False(registry.RegisterBuiltIn(BuiltInManifest("Test-Engine"), new BuiltInEngine("Test-Engine")));
        Assert.Throws<ArgumentException>(() => registry.RegisterBuiltIn(BuiltInManifest("other-engine"), new BuiltInEngine("test-engine")));
    }

    [Fact]
    public async Task AnInstalledPackageWithTheIdentifierOfABuiltInPluginNeverLoads()
    {
        var store = await Store();
        // The package was enabled before a module added an engine with its identifier.
        Host(Id).SetSetting("Enabled", true);
        var engine = new BuiltInEngine(Id);
        await using var registry = Registry(store);
        Assert.True(registry.RegisterBuiltIn(BuiltInManifest(Id), engine));
        await registry.InitializeAsync();

        Assert.True(Assert.Single(registry.Snapshot()).BuiltIn);
        Assert.Same(engine, await registry.UseTranscriptionAsync(Assert.Single(registry.TranscriptionProviders).SelectionId,
            (used, _) => Task.FromResult(used)));
        // The package's other roles would be listed had its code run.
        Assert.Empty(registry.LlmProviders);
    }

    [Fact]
    public async Task TheStoreNeitherBootstrapsNorInstallsAReservedIdentifier()
    {
        var bundles = Path.Combine(_root, "bundles");
        Package(bundles, Id, typeof(RuntimeProbePlugin));
        var store = new PortablePluginStore(Path.Combine(_root, "store"), Version, _http)
        {
            IsReservedId = id => string.Equals(id, Id, StringComparison.OrdinalIgnoreCase)
        };
        await store.InitializeAsync(bundles);

        Assert.False(store.IsInstalled(Id));
        var entry = new PortableCatalogEntry
        {
            Id = Id, Name = "Runtime fixture", Version = "1.0.0", Size = 1, Sha256 = new string('a', 64),
            DownloadUrl = PortableCatalogEntry.ReleaseDownloadPrefix + "plugin-fixture-v1.0.0/fixture.zip", SupportedArchitectures = [PortablePluginCatalog.Architecture]
        };
        Assert.Equal(PortablePluginRuntimeRegistry.BuiltInIdentifierTaken, store.InstallRefusal(entry));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InstallAsync(entry));
        Assert.False(store.IsInstalled(Id));
    }

    [Fact]
    public async Task TurningABuiltInPluginOffKeepsItsCodeAndTheChoiceLastsAcrossRuns()
    {
        var store = await Store();
        var engine = new BuiltInEngine("test-engine");
        await using (var registry = Registry(store))
        {
            registry.RegisterBuiltIn(BuiltInManifest(engine.PluginId), engine);
            await registry.InitializeAsync();
            Assert.Null(await registry.SetEnabledAsync(engine.PluginId, false));

            Assert.Empty(registry.TranscriptionProviders);
            Assert.Equal(1, engine.Deactivations);
            Assert.Equal(0, engine.Disposals);
            Assert.Null(await registry.SetEnabledAsync(engine.PluginId, true));
            Assert.Same(engine, await registry.UseTranscriptionAsync(Assert.Single(registry.TranscriptionProviders).SelectionId,
                (used, _) => Task.FromResult(used)));
            Assert.Null(await registry.SetEnabledAsync(engine.PluginId, false));
        }
        // The module's engine outlives the registry: shutting down deactivates it without disposing it.
        Assert.Equal(0, engine.Disposals);

        await using var next = Registry(store);
        next.RegisterBuiltIn(BuiltInManifest(engine.PluginId), engine);
        await next.InitializeAsync();
        Assert.False(Assert.Single(next.Snapshot(), item => item.PluginId == engine.PluginId).Enabled);
        Assert.Empty(next.TranscriptionProviders);
    }

    [Fact]
    public async Task APolicyThatRefusesABuiltInPluginTakesItOutUntilItAllowsItAgain()
    {
        var store = await Store();
        var policy = TypeWhisper.Core.Models.ManagedProviderPolicy.None;
        var engine = new BuiltInEngine("test-engine");
        await using var registry = new PortablePluginRuntimeRegistry(store, Version, id => Host(id), policy: () => policy);
        registry.RegisterBuiltIn(BuiltInManifest(engine.PluginId), engine);
        await registry.InitializeAsync();
        Assert.Single(registry.TranscriptionProviders);

        policy = policy with { AllowedPlugins = new HashSet<string>(["another-plugin"], StringComparer.OrdinalIgnoreCase) };
        await registry.ReapplyPolicyAsync();
        Assert.Empty(registry.TranscriptionProviders);
        Assert.NotNull(Assert.Single(registry.Snapshot(), item => item.PluginId == engine.PluginId).Error);
        Assert.Equal(0, engine.Disposals);

        policy = TypeWhisper.Core.Models.ManagedProviderPolicy.None;
        await registry.ReapplyPolicyAsync();
        Assert.Same(engine, await registry.UseTranscriptionAsync(Assert.Single(registry.TranscriptionProviders).SelectionId,
            (used, _) => Task.FromResult(used)));
    }

    private sealed class BuiltInEngine(string id) : ITranscriptionEnginePlugin
    {
        internal int Deactivations;
        internal int Disposals;
        public string PluginId => id;
        public string PluginName => "Built-in engine";
        public string PluginVersion => "1.0.0";
        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() { Deactivations++; return Task.CompletedTask; }
        public void Dispose() => Disposals++;
        public string ProviderId => id;
        public string ProviderDisplayName => "Built-in engine";
        public bool IsConfigured => true;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("model", "Model")];
        public string? SelectedModelId => "model";
        public bool SupportsTranslation => false;
        public void SelectModel(string modelId) { }
        public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
            Task.FromResult(new PluginTranscriptionResult("text", language, 1));
    }
}
