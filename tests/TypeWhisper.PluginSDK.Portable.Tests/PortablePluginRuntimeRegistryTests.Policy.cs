using System.Security.Cryptography;
using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.PortableFixture;

// Machine policy at the registry and store boundaries: refused packages never load, refused content never leaves.
public sealed partial class PortablePluginRuntimeRegistryTests
{
    private static readonly IReadOnlySet<string> NoKeys = new HashSet<string>(StringComparer.Ordinal);

    private static ManagedProviderPolicy Policy(bool? cloudTranscription = null, bool? cloudText = null,
        string[]? transcriptionProviders = null, string[]? llmProviders = null, string[]? plugins = null,
        bool? pluginDownloads = null, bool? modelDownloads = null,
        ManagedSelection? transcription = null, ManagedSelection? llm = null) => new(
        cloudTranscription, cloudText,
        transcriptionProviders is null ? null : new HashSet<string>(transcriptionProviders, StringComparer.OrdinalIgnoreCase),
        llmProviders is null ? null : new HashSet<string>(llmProviders, StringComparer.OrdinalIgnoreCase),
        plugins is null ? null : new HashSet<string>(plugins, StringComparer.OrdinalIgnoreCase),
        pluginDownloads, modelDownloads, NoKeys) { EnforcedTranscription = transcription, EnforcedLlm = llm };

    // Like Store(), but with the fixture package declaring a locality through the manifest.
    private async Task<PortablePluginStore> LocalityStore(string locality, string[]? categories = null, string? category = null)
    {
        var bundles = Path.Combine(_root, "bundles");
        var folder = Path.Combine(bundles, Id); Directory.CreateDirectory(folder);
        File.Copy(typeof(RuntimeProbePlugin).Assembly.Location, Path.Combine(folder, "fixture.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new PluginManifest
        {
            Id = Id, Name = "Runtime fixture", Version = "1.0.0", Locality = locality, Categories = categories, Category = category, AssemblyName = "fixture.dll", PluginClass = typeof(RuntimeProbePlugin).FullName!
        }));
        var store = new PortablePluginStore(Path.Combine(_root, "store"), Version, _http);
        await store.InitializeAsync(bundles);
        return store;
    }

    private PortablePluginRuntimeRegistry PolicyRegistry(PortablePluginStore store, Func<ManagedProviderPolicy> policy) =>
        new(store, Version, id => Host(id), null, policy);

    [Fact]
    public async Task PackageOutsideTheAllowlistIsNeverLoaded()
    {
        var store = await Store();
        Host(Id).SetSetting("Enabled", true);
        await using var registry = PolicyRegistry(store, () => Policy(plugins: ["com.typewhisper.sherpa-onnx"]));

        await registry.InitializeAsync();

        var state = Assert.Single(registry.Snapshot());
        Assert.False(state.Enabled);
        Assert.Contains("not allowed", state.Error);
        Assert.Equal(0, Host(Id).GetSetting<int>("activations"));
        Assert.Contains("not allowed", await registry.SetEnabledAsync(Id, true));
        Assert.Empty(registry.TranscriptionProviders);
        Assert.Equal(0, Host(Id).GetSetting<int>("activations"));
        Assert.Null(await registry.SetEnabledAsync(Id, false));
    }

    [Fact]
    public async Task PolicyChangeUnloadsARefusedPackageAndReloadsItOnceAllowed()
    {
        var store = await Store();
        Host(Id).SetSetting("Enabled", true);
        var policy = Policy();
        await using var registry = PolicyRegistry(store, () => policy);
        await registry.InitializeAsync();
        Assert.True(Assert.Single(registry.Snapshot()).Enabled);
        Assert.Equal(1, Host(Id).GetSetting<int>("activations"));

        policy = Policy(plugins: ["com.typewhisper.sherpa-onnx"]);
        Assert.Equal([Id], await registry.ReapplyPolicyAsync());

        var refused = Assert.Single(registry.Snapshot());
        Assert.False(refused.Enabled);
        Assert.Contains("not allowed", refused.Error);
        Assert.Empty(registry.TranscriptionProviders);
        // The preference is the user's; only the policy keeps the package out.
        Assert.True(Host(Id).GetSetting<bool?>("Enabled"));
        Assert.Empty(await registry.ReapplyPolicyAsync());

        policy = Policy();
        Assert.Equal([Id], await registry.ReapplyPolicyAsync());
        var restored = Assert.Single(registry.Snapshot());
        Assert.True(restored.Enabled);
        Assert.Null(restored.Error);
        Assert.Equal(2, Host(Id).GetSetting<int>("activations"));
    }

    [Fact]
    public async Task PolicyChangeLeavesAPackageTheUserDisabledAlone()
    {
        var store = await Store();
        Host(Id).SetSetting("Enabled", false);
        var policy = Policy(plugins: ["com.typewhisper.sherpa-onnx"]);
        await using var registry = PolicyRegistry(store, () => policy);
        await registry.InitializeAsync();
        Assert.Contains("not allowed", Assert.Single(registry.Snapshot()).Error);

        policy = Policy();
        Assert.Empty(await registry.ReapplyPolicyAsync());

        var state = Assert.Single(registry.Snapshot());
        Assert.False(state.Enabled);
        Assert.Null(state.Error);
        Assert.Equal(0, Host(Id).GetSetting<int>("activations"));
    }

    [Fact]
    public async Task LocalityDeclaredOnlyThroughTheManifestCountsAsLocal()
    {
        var store = await LocalityStore("local");
        await using var registry = PolicyRegistry(store, () => Policy());
        Assert.Null(await registry.SetEnabledAsync(Id, true));

        var provider = Assert.Single(registry.LlmProviders);
        Assert.True(provider.IsLocal);
        Assert.Equal(Id, await registry.UseLocalLlmAsync(provider.SelectionId, (plugin, _) => Task.FromResult(plugin.PluginId)));
    }

    [Fact]
    public async Task CloudPackageWithNoAllowedCapabilityIsNeverLoaded()
    {
        var store = await LocalityStore("cloud", ["transcription"]);
        Host(Id).SetSetting("Enabled", true);
        await using var registry = PolicyRegistry(store, () => Policy(cloudTranscription: false));

        await registry.InitializeAsync();

        var state = Assert.Single(registry.Snapshot());
        Assert.False(state.Enabled);
        Assert.Contains("cloud", state.Error);
        Assert.Equal(0, Host(Id).GetSetting<int>("activations"));
        Assert.Contains("cloud", await registry.SetEnabledAsync(Id, true));
        Assert.Contains("cloud", registry.PackageRefusal(Id));
        Assert.Empty(registry.TranscriptionProviders);
    }

    [Fact]
    public async Task LegacySingularCategoryCountsForPackagePolicy()
    {
        var store = await LocalityStore("cloud", category: "llm");
        Host(Id).SetSetting("Enabled", true);
        await using var registry = PolicyRegistry(store, () => Policy(cloudText: false));

        await registry.InitializeAsync();

        var state = Assert.Single(registry.Snapshot());
        Assert.False(state.Enabled);
        Assert.Contains("cloud", state.Error);
        Assert.Equal(0, Host(Id).GetSetting<int>("activations"));
    }

    [Fact]
    public async Task CloudPackageWithAnAllowedCapabilityStillLoads()
    {
        var store = await LocalityStore("cloud", ["transcription", "llm"]);
        await using var registry = PolicyRegistry(store, () => Policy(cloudTranscription: false));

        Assert.Null(await registry.SetEnabledAsync(Id, true));

        Assert.Null(registry.PackageRefusal(Id));
        Assert.Contains("Cloud transcription is turned off", registry.TranscriptionRefusal(Id));
        Assert.Null(registry.LlmRefusal(Id));
    }

    [Fact]
    public async Task CloudTranscriptionPolicyRefusesACloudPackage()
    {
        var store = await LocalityStore("cloud");
        await using var registry = PolicyRegistry(store, () => Policy(cloudTranscription: false));
        Assert.Null(await registry.SetEnabledAsync(Id, true));

        var provider = Assert.Single(registry.TranscriptionProviders);
        Assert.Equal(ContentLocality.Cloud, provider.Locality);
        Assert.Contains("Cloud transcription is turned off", registry.TranscriptionRefusal(Id));
        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() =>
            registry.UseTranscriptionAsync(Id, (engine, _) => Task.FromResult(engine.PluginId)));
        Assert.Equal("transcription", denied.PolicyKey);
    }

    [Fact]
    public async Task CloudTranscriptionPolicyPassesALocalPackage()
    {
        var store = await LocalityStore("local");
        await using var registry = PolicyRegistry(store, () => Policy(cloudTranscription: false));
        Assert.Null(await registry.SetEnabledAsync(Id, true));

        Assert.Equal(ContentLocality.Local, Assert.Single(registry.TranscriptionProviders).Locality);
        Assert.Null(registry.TranscriptionRefusal(Id));
        Assert.Equal(Id, await registry.UseTranscriptionAsync(Id, (engine, _) => Task.FromResult(engine.PluginId)));
    }

    [Fact]
    public async Task AllowedTranscriptionProvidersRefuseOtherSelectionIdsEvenWhenLocal()
    {
        var store = await LocalityStore("local");
        await using var registry = PolicyRegistry(store, () => Policy(transcriptionProviders: ["com.typewhisper.sherpa-onnx"]));
        Assert.Null(await registry.SetEnabledAsync(Id, true));

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() =>
            registry.UseTranscriptionAsync(Id, (engine, _) => Task.FromResult(engine.PluginId)));

        Assert.Contains("not allowed", denied.Message);
        Assert.Contains("not allowed", registry.TranscriptionRefusal(Id));
        Assert.Null(registry.TranscriptionRefusal("unknown-role"));
    }

    [Fact]
    public async Task CloudTextPolicyKeepsPromptTextAwayFromCloudTranscription()
    {
        var store = await LocalityStore("cloud", ["transcription"]);
        await using var registry = PolicyRegistry(store, () => Policy(cloudText: false));
        Assert.Null(await registry.SetEnabledAsync(Id, true));

        // Audio may still go to the cloud engine; the dictionary prompt may not.
        Assert.Null(registry.TranscriptionRefusal(Id));
        Assert.Contains("turned off", registry.TranscriptionPromptRefusal(Id));
        Assert.Null(registry.TranscriptionPromptRefusal("unknown-selection"));
    }

    [Fact]
    public async Task EnforcedTranscriptionPairRefusesOtherProvidersAndModelsAtTheLease()
    {
        var store = await LocalityStore("local");
        var policy = Policy(transcription: new("com.typewhisper.sherpa-onnx", "parakeet-tdt-0.6b"));
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));

        // Another provider: refused before queuing, with the required provider in the message.
        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() =>
            registry.UseTranscriptionAsync(Id, (engine, _) => Task.FromResult(engine.PluginId)));
        Assert.Contains("requires the transcription provider com.typewhisper.sherpa-onnx", denied.Message);
        Assert.Contains("requires the transcription provider", registry.TranscriptionRefusal(Id));

        // The required provider with another selected model: refused under the lease, where the model is known.
        policy = Policy(transcription: new(Id, "other-model"));
        Assert.Null(registry.TranscriptionRefusal(Id));
        Assert.Contains("requires the transcription model other-model", registry.TranscriptionRefusal(Id, "transcription"));
        denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() =>
            registry.UseTranscriptionAsync(Id, (engine, _) => Task.FromResult(engine.PluginId)));
        Assert.Contains("requires the transcription model other-model", denied.Message);

        // The exact pair runs.
        policy = Policy(transcription: new(Id, "transcription"));
        Assert.Null(registry.TranscriptionRefusal(Id, "transcription"));
        Assert.Equal(Id, await registry.UseTranscriptionAsync(Id, (engine, _) => Task.FromResult(engine.PluginId)));
    }

    [Fact]
    public async Task EnforcedPairFixesTheModelSelection()
    {
        var store = await LocalityStore("local");
        var policy = Policy(transcription: new(Id, "other-model"));
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var provider = Assert.Single(registry.TranscriptionProviders);
        var model = Assert.Single(provider.ModelStates);

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => registry.SelectModelAsync(model));
        Assert.Contains("requires the transcription model other-model", denied.Message);

        policy = Policy(transcription: new(Id, model.ModelId));
        await registry.SelectModelAsync(model);
    }

    [Fact]
    public async Task EnforcedLlmPairRefusesOtherProvidersAndModels()
    {
        var store = await LocalityStore("local");
        var policy = Policy(llm: new("com.typewhisper.other", "model-a"));
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => registry.UseLlmAsync(Id, (provider, _) => Task.FromResult(provider.PluginId)));
        Assert.Contains("requires the text model provider com.typewhisper.other", denied.Message);

        policy = Policy(llm: new(Id, "model-a"));
        Assert.Null(registry.LlmRefusal(Id));
        Assert.Null(registry.LlmRefusal(Id, "model-a"));
        Assert.Contains("requires the text model model-a", registry.LlmRefusal(Id, "model-b"));
        Assert.Equal(Id, await registry.UseLlmAsync(Id, (provider, _) => Task.FromResult(provider.PluginId)));
        // Audio is governed by the transcription pair only.
        Assert.Null(registry.TranscriptionRefusal(Id, "transcription"));
    }

    [Fact]
    public async Task EnforcedLlmModelChangeCancelsTheRunningRequest()
    {
        var store = await LocalityStore("local");
        var policy = Policy(llm: new(Id, "model-a"));
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = registry.UseLlmAsync(Id, async (provider, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return provider.PluginId;
        }, modelId: "model-a");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Same provider, another model: the running request is cancelled and reports the refusal.
        policy = Policy(llm: new(Id, "model-b"));
        await registry.ReapplyPolicyAsync();
        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("requires the text model model-b", denied.Message);
    }

    // The callback returns normally after the policy pass cancelled its request, so the lease's own cancellation
    // check fails the call: that is reported as the refusal as well. The text rule cancels a transcription that may
    // carry a prompt, so it reports its own key.
    [Theory]
    [InlineData("transcription")]
    [InlineData("transcription-prompt")]
    public async Task TranscriptionPolicyCancellationAfterTheCallbackReturnedIsReportedAsTheRefusal(string policyKey)
    {
        var store = await LocalityStore("cloud");
        var policy = Policy();
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = registry.UseTranscriptionAsync(Id, async (engine, _) =>
        {
            started.SetResult();
            await release.Task;
            return engine.PluginId;
        });
        Task reapplied;
        // Released in any case, so a failed wait cannot leave the lease held while the registry is disposed.
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            policy = policyKey == "transcription" ? Policy(cloudTranscription: false) : Policy(cloudText: false);
            reapplied = registry.ReapplyPolicyAsync();
        }
        finally { release.TrySetResult(); }

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(policyKey, denied.PolicyKey);
        await reapplied.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CallerCancellationOfATranscriptionStaysACancellationWhileThePolicyRefusesIt()
    {
        var store = await LocalityStore("cloud");
        var policy = Policy();
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        var running = registry.UseTranscriptionAsync(Id, async (engine, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return engine.PluginId;
        }, cancellation.Token);
        // Cancelled in any case, so a failed wait cannot leave the lease held while the registry is disposed.
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // The policy would refuse the call now, but the caller cancelled it.
            policy = Policy(cloudTranscription: false);
        }
        finally { await cancellation.CancelAsync(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LlmPolicyCancellationAfterTheCallbackReturnedIsReportedAsTheRefusal(bool localOnly)
    {
        var store = await LocalityStore("local");
        var policy = Policy(llm: new(Id, "model-a"));
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Use(TypeWhisper.PluginSDK.ILlmProviderPlugin provider, CancellationToken _)
        {
            started.SetResult();
            await release.Task;
            return provider.PluginId;
        }

        var running = localOnly ? registry.UseLocalLlmAsync(Id, Use, modelId: "model-a") : registry.UseLlmAsync(Id, Use, modelId: "model-a");
        Task reapplied;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            policy = Policy(llm: new(Id, "model-b"));
            reapplied = registry.ReapplyPolicyAsync();
        }
        finally { release.TrySetResult(); }

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("llm", denied.PolicyKey);
        Assert.Contains("requires the text model model-b", denied.Message);
        await reapplied.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CallerCancellationOfAnLlmRequestStaysACancellationWhileThePolicyRefusesIt()
    {
        var store = await LocalityStore("local");
        var policy = Policy(llm: new(Id, "model-a"));
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        var running = registry.UseLlmAsync(Id, async (provider, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return provider.PluginId;
        }, cancellation.Token, modelId: "model-a");
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            policy = Policy(llm: new(Id, "model-b"));
        }
        finally { await cancellation.CancelAsync(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task CloudTextPolicyRefusesLlmProcessorAndActionOfACloudPackage()
    {
        var store = await LocalityStore("configurable");
        await using var registry = PolicyRegistry(store, () => Policy(cloudText: false));
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var processor = Assert.Single(registry.PostProcessors);
        var action = Assert.Single(registry.Actions);

        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => registry.UseLlmAsync(Id, (provider, _) => Task.FromResult(provider.PluginId)));
        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => registry.ProcessTextAsync(processor, "text", new PostProcessingContext()));
        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => registry.ExecuteActionAsync(action, "text", new ActionContext(null, null, null, null, null)));
        Assert.Contains("turned off", registry.LlmRefusal(Id));
        Assert.Contains("turned off", registry.TextTransferRefusal(Id));
        // Audio is governed by the other key.
        Assert.Null(registry.TranscriptionRefusal(Id));
    }

    [Fact]
    public async Task StoreRefusesInstallsBeforeAnyDownloadWhenPolicySaysSo()
    {
        var requests = 0;
        using var http = new HttpClient(new CountingHandler(() => requests++));
        var policy = Policy(pluginDownloads: false);
        var store = new PortablePluginStore(Path.Combine(_root, "store"), Version, http, policy: () => policy);
        await store.InitializeAsync();
        var entry = new PortableCatalogEntry
        {
            Id = "com.typewhisper.example", Name = "Example", Version = "1.0.0", DownloadUrl = "https://github.com/TypeWhisper/typewhisper-win/releases/download/plugin-fixture-v1.0.0/example.zip",
            Sha256 = Convert.ToHexString(SHA256.HashData([1, 2, 3])), Size = 3, SupportedArchitectures = [PortablePluginCatalog.Architecture]
        };

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => store.InstallAsync(entry));

        Assert.Equal("plugin-download", denied.PolicyKey);
        Assert.Contains("Plugin downloads are turned off", denied.Message);
        Assert.Equal(0, requests);
        Assert.Contains("Plugin downloads are turned off", store.InstallRefusal(entry.Id));

        policy = Policy(plugins: ["com.typewhisper.other"]);
        Assert.Contains("not allowed", store.InstallRefusal(entry.Id));
        policy = Policy();
        Assert.Null(store.InstallRefusal(entry.Id));

        // A remote entry is refused as a whole only when the cloud keys leave it nothing to do.
        var cloud = entry with { Categories = ["transcription"], Locality = "cloud" };
        policy = Policy(cloudTranscription: false);
        Assert.Contains("cloud", store.InstallRefusal(cloud));
        Assert.Null(store.InstallRefusal(cloud with { Categories = ["transcription", "llm"] }));
        Assert.Null(store.InstallRefusal(cloud with { Locality = "local" }));
        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => store.InstallAsync(cloud));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task UpdatesDoNotOfferPackagesPolicyWouldRefuse()
    {
        var policy = ManagedProviderPolicy.None;
        var bundles = Path.Combine(_root, "bundles");
        Package(bundles, Id, typeof(RuntimeProbePlugin));
        var store = new PortablePluginStore(Path.Combine(_root, "store"), Version, _http, policy: () => policy);
        await store.InitializeAsync(bundles);
        var updates = new PortablePluginUpdates(store, new PortablePluginCatalog(_http), Version, PortablePluginCatalog.Architecture);
        var entry = new PortableCatalogEntry
        {
            Id = Id, Name = "Runtime fixture", Version = "1.1.0", DownloadUrl = "https://github.com/TypeWhisper/typewhisper-win/releases/download/plugin-fixture-v1.0.0/fixture.zip",
            Sha256 = new string('a', 64), Size = 10, SupportedArchitectures = [PortablePluginCatalog.Architecture]
        };
        updates.AcceptCatalog([entry]);

        Assert.True(updates.IsAvailable(entry));
        policy = Policy(pluginDownloads: false);
        Assert.False(updates.IsAvailable(entry));
        Assert.Empty(updates.Available);
    }

    [Fact]
    public async Task ModelDownloadPolicyRefusesRegistryDownloads()
    {
        var store = await Store();
        Host(Id).SetSetting("LocalModels", true);
        await using var registry = PolicyRegistry(store, () => Policy(modelDownloads: false));
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var model = Assert.Single(registry.TranscriptionProviders).ModelStates.First();

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => registry.DownloadModelAsync(model));

        Assert.Equal("model-download", denied.PolicyKey);
        Assert.Contains("Model downloads are turned off", denied.Message);
    }

    // A plugin in the app process learns the rule from its host and fails with that text. The registry reports it as the
    // policy's refusal, whose text the app shows; every other message of a plugin stays hidden.
    [Theory]
    [InlineData(0L)]
    [InlineData(DownloadRule.Invalid)]
    [InlineData(null)]
    public async Task APluginThatNeedsARefusedDownloadIsReportedAsTheRefusal(long? value)
    {
        var store = await Store();
        var policy = DownloadRule.Policy(value);
        await using var registry = PolicyRegistry(store, () => policy);
        Host(Id).DownloadRefusal = policy.ModelDownloadRefusal;
        foreach (var setting in new[] { "LocalModels", "Downloaded" }) Host(Id).SetSetting(setting, true);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var model = Assert.Single(registry.TranscriptionProviders).ModelStates.First();
        // A plugin that does not ask works as before.
        await registry.SelectModelAsync(model);
        var selected = Host(Id).GetSetting<int>("selectCalls");
        Host(Id).SetSetting("LoadDownloads", true);
        Task Transcribe() => registry.UseTranscriptionAsync(model.SelectionId, async (engine, ct) => { await engine.LoadModelAsync(model.ModelId, ct); return true; });
        if (value is null)
        {
            await registry.SelectModelAsync(model);
            await Transcribe();
            return;
        }
        foreach (var use in new Func<Task>[] { () => registry.SelectModelAsync(model), Transcribe })
        {
            var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(use);
            Assert.Equal(("model-download", policy.ModelDownloadRefusal()), (denied.PolicyKey, denied.Message));
        }
        Assert.Equal(selected, Host(Id).GetSetting<int>("selectCalls"));
        Host(Id).SetSetting("LoadThrows", true);
        await Assert.ThrowsAsync<IOException>(() => registry.SelectModelAsync(model));
    }

    // The plugin finishes the download after the policy pass cancelled it, so the check after the download fails the
    // call: that is reported as the refusal as well.
    [Fact]
    public async Task ModelDownloadPolicyCancellationAfterTheRegistryDownloadReturnedIsReportedAsTheRefusal()
    {
        var store = await Store();
        Host(Id).SetSetting("LocalModels", true);
        var policy = Policy();
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var model = Assert.Single(registry.TranscriptionProviders).ModelStates.First();
        Host(Id).SetSetting("Hold", true);

        var download = registry.DownloadModelAsync(model);
        Task reapplied;
        try
        {
            await Host(Id).Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            policy = Policy(modelDownloads: false);
            reapplied = registry.ReapplyPolicyAsync();
        }
        finally { Host(Id).Release.TrySetResult(null); }

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => download.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("model-download", denied.PolicyKey);
        await reapplied.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // The rule ends the download of a newer version, and the installed version goes on transcribing.
    [Fact]
    public async Task ModelDownloadPolicyEndsOnlyTheDownloadOfANewerVersion()
    {
        var store = await Store();
        foreach (var setting in new[] { "LocalModels", "Downloaded", "Updatable", "HoldUpdate" }) Host(Id).SetSetting(setting, true);
        var policy = Policy();
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var model = Assert.Single(registry.TranscriptionProviders).ModelStates.First();

        var download = registry.DownloadModelUpdateAsync(model);
        Task reapplied;
        try
        {
            await Host(Id).Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            policy = Policy(modelDownloads: false);
            reapplied = registry.ReapplyPolicyAsync();
        }
        finally { Host(Id).Release.TrySetResult(null); }

        var denied = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => download.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("model-download", denied.PolicyKey);
        await reapplied.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("transcribed", (await registry.UseTranscriptionAsync(Id, (plugin, ct) => plugin.TranscribeAsync([], "de", false, null, ct))).Text);
        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => registry.DownloadModelUpdateAsync(model));
    }

    [Fact]
    public async Task CallerCancellationOfARegistryDownloadStaysACancellationWhileThePolicyRefusesIt()
    {
        var store = await Store();
        Host(Id).SetSetting("LocalModels", true);
        var policy = Policy();
        await using var registry = PolicyRegistry(store, () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        var model = Assert.Single(registry.TranscriptionProviders).ModelStates.First();
        Host(Id).SetSetting("Hold", true);
        using var cancellation = new CancellationTokenSource();

        var download = registry.DownloadModelAsync(model, cancellationToken: cancellation.Token);
        try
        {
            await Host(Id).Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            policy = Policy(modelDownloads: false);
            await cancellation.CancelAsync();
        }
        finally { Host(Id).Release.TrySetResult(null); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private sealed class CountingHandler(Action onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
}
