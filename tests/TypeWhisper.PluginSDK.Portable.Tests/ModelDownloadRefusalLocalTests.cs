using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.Plugin.ParakeetCtc;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.WinUI;

/// <summary>Parakeet and its dictionary boosting while the organization refuses downloads.</summary>
public sealed class ModelDownloadRefusalLocalTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    // The rule is process-wide in the app; each test sets its own. Null leaves every other test without a rule.
    private static readonly AsyncLocal<StrongBox<long?>?> Rule = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "download-refusal-" + Guid.NewGuid());
    private readonly StrongBox<long?> _rule = new(null);
    private readonly List<TranscriptionAccelerationPreference> _started = [];
    private TranscriptionAccelerationPreference _chosen;
    private bool _cpuFiles = true, _downloading, _offline;
    private readonly List<FakeTranscriptionWorker> _workers = [];
    private const string OtherModel = "parakeet-ultra-0.6b";
    private string? _damaged;
    private const string NoConnection = "No connection could be made because the target machine actively refused it. (127.0.0.1:9)";

    static ModelDownloadRefusalLocalTests()
    {
        LocalTranscriptionPlugin.ModelDownloadRefusal = () => Rule.Value is { } rule ? DownloadRule.Refusal(rule.Value) : null;
        LocalCtcVocabulary.ModelDownloadRefusal = LocalTranscriptionPlugin.ModelDownloadRefusal;
    }
    public ModelDownloadRefusalLocalTests() => Rule.Value = _rule;
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    // Parakeet with its CPU files: Vulkan would download its own, which only an allowed worker does.
    private LocalTranscriptionPlugin Parakeet()
    {
        var engine = new Mock<IPcmTranscriptionEnginePlugin>();
        engine.SetupGet(e => e.PluginId).Returns(LocalTranscriptionPlugin.PluginId);
        engine.SetupGet(e => e.TranscriptionModels).Returns([new(LocalTranscriptionPlugin.ModelId, "Parakeet"), new(OtherModel, "Other")]);
        engine.SetupGet(e => e.SupportsModelDownload).Returns(true);
        engine.SetupGet(e => e.SelectedModelId).Returns(LocalTranscriptionPlugin.ModelId);
        engine.Setup(e => e.IsModelDownloaded(It.IsAny<string>())).Returns(true);
        engine.SetupGet(e => e.AccelerationPreference).Returns(() => _chosen);
        engine.Setup(e => e.SetAccelerationPreference(It.IsAny<TranscriptionAccelerationPreference>()))
            .Callback((TranscriptionAccelerationPreference value) => _chosen = value);
        engine.SetupGet(e => e.SupportedAccelerationBackends).Returns([TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.AmdVulkan]);
        var isolated = new IsolatedTranscriptionEngine(engine.Object, (device, _) =>
        {
            _started.Add(device);
            var worker = new FakeTranscriptionWorker(device) { DamagedModelId = _damaged };
            if (device == TranscriptionAccelerationPreference.AmdVulkan)
            {
                worker.Backend = TranscriptionAccelerationBackend.AmdVulkan;
                worker.DisplayText = "Using GPU";
                worker.DownloadsOnLoad = _downloading;
                if (_offline) worker.LoadError = TranscriptionWorkerProtocol.ToError(new HttpRequestException(NoConnection));
            }
            _workers.Add(worker);
            if (device == TranscriptionAccelerationPreference.Cpu && !_cpuFiles)
                worker.LoadError = TranscriptionWorkerProtocol.ToError(new ManagedPolicyDeniedException("model-download", DownloadRule.Off));
            return Task.FromResult<ITranscriptionWorkerConnection>(worker);
        }, (_, _) => { }, modelDownloadRefusal: LocalTranscriptionPlugin.ModelDownloadRefusal);
        return new(new VocabularyHostServices(_root), () => Task.FromResult(new LocalTranscriptionLease(isolated, isolated)));
    }

    private string? SavedDevice => new VocabularyHostServices(_root).GetSetting<string>(LocalTranscriptionPlugin.AccelerationSetting);

    [Theory]
    [InlineData(0L)]
    [InlineData(DownloadRule.Invalid)]
    public async Task ChoosingTheGraphicsCardKeepsTheChoiceAndSaysItRunsOnTheCpu(long value)
    {
        _rule.Value = value;
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        Assert.Null(runtime.DeviceNote);
        var shown = new List<string?>();
        runtime.Changed += () => shown.Add(runtime.Feedback);
        await runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.AmdVulkan);
        Assert.Equal("AmdVulkan", SavedDevice);
        Assert.Equal(TranscriptionAccelerationPreference.AmdVulkan, runtime.Acceleration);
        Assert.Equal([TranscriptionAccelerationPreference.Auto], _started);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, runtime.ActiveBackend);
        Assert.EndsWith(DownloadRule.Refusal(value)!, runtime.DeviceNote);
        Assert.Equal("In use: CPU · " + runtime.DeviceNote, runtime.DeviceInUse);
        // The device row says it already, and this line stays when the reason ends.
        Assert.Equal("Model ready for dictation.", runtime.Feedback);
        // No text announces a download that does not happen.
        Assert.DoesNotContain(shown, text => text?.Contains("MB", StringComparison.Ordinal) == true);

        // Once downloads are allowed again the saved choice counts without a restart, and nothing is left to explain.
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Changed += () => { if (runtime.ActiveBackend == TranscriptionAccelerationBackend.AmdVulkan) told.TrySetResult(); };
        _rule.Value = null;
        runtime.ApplyDownloadRule();
        await told.Task.WaitAsync(Limit);
        Assert.Equal([TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.AmdVulkan], _started);
        Assert.Null(runtime.DeviceNote);
        Assert.Equal("In use: Graphics card", runtime.DeviceInUse);
        Assert.Equal("Model ready for dictation.", runtime.Feedback);
    }

    [Fact]
    public async Task WithoutARefusalTheGraphicsCardIsUsedAndItsDownloadAnnounced()
    {
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        var shown = new List<string?>();
        runtime.Changed += () => shown.Add(runtime.Feedback);
        await runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.AmdVulkan);
        Assert.Equal(TranscriptionAccelerationBackend.AmdVulkan, runtime.ActiveBackend);
        Assert.Contains(shown, text => text?.Contains("760 MB", StringComparison.Ordinal) == true);
        Assert.Null(runtime.DeviceNote);
    }

    [Fact]
    public async Task ADeviceWithoutFilesKeepsThePreviousOneAndNamesTheOrganization()
    {
        (_rule.Value, _cpuFiles) = (0, false);
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        var refused = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.Cpu));
        Assert.Equal("model-download", refused.PolicyKey);
        Assert.True(runtime.Ready);
        Assert.False(runtime.Busy);
        Assert.Null(runtime.Feedback);
        Assert.Equal(TranscriptionAccelerationPreference.Auto, runtime.Acceleration);
        Assert.Equal("Could not change the processing device: " + DownloadRule.Off, runtime.Error);
    }

    [Fact]
    public async Task AStartWithoutFilesReportsTheOrganizationInsteadOfFailingSilently()
    {
        (_rule.Value, _cpuFiles) = (0, false);
        new VocabularyHostServices(_root).SetSetting(LocalTranscriptionPlugin.AccelerationSetting, "Cpu");
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        Assert.True(runtime.Enabled);
        Assert.False(runtime.Ready);
        Assert.Equal("Could not load model: " + DownloadRule.Off, runtime.Error);
        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => runtime.ActivateAsync(LocalTranscriptionPlugin.ModelId));
        Assert.Equal("Could not load model: " + DownloadRule.Off, runtime.Error);
    }

    // The choice is saved before its download, so an app that ends during it starts with a graphics card without files.
    [Fact]
    public async Task AStartWithoutInternetUsesTheCpuWhenTheGraphicsCardDownloadWasNeverFinished()
    {
        _downloading = true;
        var ended = Parakeet();
        await ended.InitializeAsync();
        var change = ended.SetAccelerationAsync(TranscriptionAccelerationPreference.AmdVulkan);
        await ManualTimeProvider.WaitUntilAsync(() => _workers.Count == 2);
        await _workers[1].Loading.Task.WaitAsync(Limit);
        Assert.Equal("AmdVulkan", SavedDevice);
        // Dictations go on with the model that is loaded.
        Assert.True(ended.Ready);
        Assert.StartsWith("In use: CPU · ", ended.DeviceInUse);
        Assert.False(change.IsCompleted);

        (_downloading, _offline) = (false, true);
        _started.Clear();
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        Assert.True(runtime.Ready);
        Assert.Null(runtime.Error);
        await ManualTimeProvider.WaitUntilAsync(() => runtime.DeviceNote?.Contains("could not be downloaded", StringComparison.Ordinal) == true);
        Assert.Equal([TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.AmdVulkan], _started);
        Assert.Equal("In use: CPU · The files for the graphics card could not be downloaded. TypeWhisper tries again the next time it starts.", runtime.DeviceInUse);
        Assert.Equal("AmdVulkan", SavedDevice);
        Assert.Equal("Model ready for dictation.", runtime.Feedback);
        await ended.DisposeAsync().AsTask().WaitAsync(Limit);
        await Assert.ThrowsAnyAsync<Exception>(() => change);
        Assert.Equal("AmdVulkan", SavedDevice);
    }

    [Fact]
    public async Task ParakeetThatThePolicyRefusesSetsUpNoGraphicsCard()
    {
        new VocabularyHostServices(_root).SetSetting(LocalTranscriptionPlugin.AccelerationSetting, "AmdVulkan");
        _rule.Value = 0;
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        var package = LocalStartLoadTests.Refused.Value = new("Not allowed");
        _rule.Value = null;
        runtime.ApplyDownloadRule();
        await Task.Delay(100);
        Assert.Equal([TranscriptionAccelerationPreference.Auto], _started);
        package.Value = null;
        runtime.ApplyDownloadRule();
        await ManualTimeProvider.WaitUntilAsync(() => runtime.ActiveBackend == TranscriptionAccelerationBackend.AmdVulkan);
    }

    // A workflow's own model is loaded for one dictation and the saved one again afterwards.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWorkflowsOwnModelDoesNotTryTheDownloadAgain(bool damaged)
    {
        new VocabularyHostServices(_root).SetSetting(LocalTranscriptionPlugin.AccelerationSetting, "AmdVulkan");
        _offline = true;
        if (damaged) _damaged = OtherModel;
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        await ManualTimeProvider.WaitUntilAsync(() => runtime.DeviceNote?.Contains("could not be downloaded", StringComparison.Ordinal) == true);
        var workflow = runtime.ActivateAsync(OtherModel, persistSelection: false, forRequest: true);
        if (damaged) await Assert.ThrowsAsync<InvalidDataException>(() => workflow); else await workflow;
        await runtime.RestoreRequestModelAsync(LocalTranscriptionPlugin.ModelId, LocalTranscriptionPlugin.ModelId);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        await Task.Delay(50);
        Assert.Single(_started, TranscriptionAccelerationPreference.AmdVulkan);
        if (damaged) return;
        // The user's own choice of a model does.
        await runtime.ActivateAsync(OtherModel);
        await ManualTimeProvider.WaitUntilAsync(() => _started.Count(device => device == TranscriptionAccelerationPreference.AmdVulkan) == 2);
    }

    [Fact]
    public async Task AFailedSwitchToTheGraphicsCardSaysWhyWithoutTechnicalWordsAndKeepsThePreviousDevice()
    {
        _offline = true;
        await using var runtime = Parakeet();
        await runtime.InitializeAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.AmdVulkan));
        Assert.Equal("Could not change the processing device: The server could not be reached. Check your internet connection and try again.", runtime.Error);
        Assert.Equal(TranscriptionAccelerationPreference.Auto, runtime.Acceleration);
        Assert.True(runtime.Ready);
        Assert.Equal("In use: CPU", runtime.DeviceInUse);
        Assert.False(_workers[1].IsAlive);
    }

    private sealed class Lease : IVocabularyPluginLease
    {
        public IVocabularyRescorerPlugin Plugin { get; } = Mock.Of<IVocabularyRescorerPlugin>();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private string Install(params string[] files)
    {
        var folder = Path.Combine(_root, "model");
        Directory.CreateDirectory(folder);
        foreach (var file in files) File.WriteAllText(Path.Combine(folder, file), "content");
        return folder;
    }
    private static readonly string[] BoostingFiles = ["model.int8.onnx", "tokens.txt", "tokenizer.json"];
    // The receipt as the plugin writes it: with a stamp for each file once it has checked them again.
    private string InstallBoosting(bool stamps = false)
    {
        var folder = Install(BoostingFiles);
        var files = BoostingFiles.ToDictionary(name => name, name => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, name)))));
        var known = stamps ? BoostingFiles.ToDictionary(name => name, name => new FileInfo(Path.Combine(folder, name)))
            .ToDictionary(entry => entry.Key, entry => new { Size = entry.Value.Length, ModifiedTicks = entry.Value.LastWriteTimeUtc.Ticks }) : null;
        File.WriteAllText(Path.Combine(folder, "verified-assets.json"), JsonSerializer.Serialize(new { ArchiveHash = "a", TokenizerHash = "t", Files = files, Stamps = known }));
        return folder;
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(DownloadRule.Invalid, false)]
    [InlineData(0L, true)]
    public async Task MissingBoostingFilesAreNotDownloadedAndNoRetryIsOffered(long value, bool partly)
    {
        _rule.Value = value;
        if (partly) Install("model.int8.onnx", "tokens.txt");
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, _ => { loads++; return Task.FromResult<IVocabularyPluginLease>(new Lease()); });
        var expected = "Dictionary boosting unavailable: " + DownloadRule.Refusal(value);
        Assert.Equal(expected, await runtime.SetEnabledAsync(true));
        Assert.Equal(expected, runtime.Error);
        Assert.False(runtime.Enabled);

        // The same when the start enabled it without its model and a dictionary term needs it.
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        await runtime.LoadReleasedAsync();
        Assert.Equal(expected, runtime.Error);
        // And when only a dictation asks for it.
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        runtime.PrepareForDictation();
        await ManualTimeProvider.WaitUntilAsync(() => runtime.Error is not null);
        Assert.Equal(expected, runtime.Error);
        Assert.Equal(0, loads);

        _rule.Value = null;
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.Equal(1, loads);
        Assert.Null(runtime.Error);
    }

    [Fact]
    public async Task InstalledBoostingFilesKeepWorkingAndTheSettingStaysUnwritten()
    {
        _rule.Value = 0;
        var folder = InstallBoosting();
        IPluginHostServices? services = null;
        await using var runtime = new LocalCtcVocabulary(_root, host => { services = host; return Task.FromResult<IVocabularyPluginLease>(new Lease()); });
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.True(runtime.Loaded);
        Assert.Equal(folder, services!.GetSetting<string>("ModelDirectory"));
        Assert.False(services.AllowLegacyDataMigration);
        Assert.Null(new VocabularyHostServices(_root).GetSetting<string>("ModelDirectory"));

        // Without the rule the plugin decides itself, and a folder the user set stays the user's.
        _rule.Value = null;
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.Null(services.GetSetting<string>("ModelDirectory"));
        _rule.Value = 0;
        new VocabularyHostServices(_root).SetSetting("ModelDirectory", "own-folder");
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.Equal("own-folder", services.GetSetting<string>("ModelDirectory"));
    }

    // The plugin would fetch these files again. While that is refused, a model that changed must not run.
    [Theory]
    [InlineData("model.int8.onnx", false)]
    [InlineData("model.int8.onnx", true)]
    [InlineData("tokenizer.json", true)]
    [InlineData("receipt", false)]
    [InlineData("no-hash", false)]
    [InlineData("missing", true)]
    public async Task DamagedBoostingFilesAreNotLoadedAndNamedAsUnavailable(string what, bool stamps)
    {
        _rule.Value = 0;
        var folder = InstallBoosting(stamps);
        var receipt = Path.Combine(folder, "verified-assets.json");
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, _ => { loads++; return Task.FromResult<IVocabularyPluginLease>(new Lease()); });
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.Null(await runtime.SetEnabledAsync(false));
        switch (what)
        {
            case "receipt": File.WriteAllText(receipt, "{ \"Files\": "); break;
            case "no-hash": File.WriteAllText(receipt, "{ \"Files\": {} }"); break;
            case "missing": File.Delete(Path.Combine(folder, "tokens.txt")); break;
            // As long as before, as after a bad sector.
            default: File.WriteAllText(Path.Combine(folder, what), "c0ntent"); File.SetLastWriteTimeUtc(Path.Combine(folder, what), DateTime.UtcNow.AddMinutes(-1)); break;
        }
        var expected = "Dictionary boosting unavailable: " + DownloadRule.Off;
        Assert.Equal(expected, await runtime.SetEnabledAsync(true));
        Assert.False(runtime.Enabled);
        Assert.Equal(1, loads);
        // Once downloads are allowed the plugin decides itself, which replaces the files.
        _rule.Value = null;
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.Equal(2, loads);
    }

    // 126 MB are read once and not at every load, as in the plugin.
    [Fact]
    public async Task BoostingFilesAreReadAgainOnlyWhenTheyChanged()
    {
        var folder = InstallBoosting();
        var model = Path.Combine(folder, "model.int8.onnx");
        var written = DateTime.UtcNow.AddMinutes(-1);
        foreach (var name in BoostingFiles) File.SetLastWriteTimeUtc(Path.Combine(folder, name), written);
        var files = new InstalledBoostingFiles();
        Assert.True(await files.AreIntactAsync(folder));
        File.WriteAllText(model, "c0ntent");
        File.SetLastWriteTimeUtc(model, written);
        Assert.True(await files.AreIntactAsync(folder));
        Assert.False(await new InstalledBoostingFiles().AreIntactAsync(folder));
        File.SetLastWriteTimeUtc(model, written.AddSeconds(1));
        Assert.False(await files.AreIntactAsync(folder));
    }

    // The published plugin: with the folder it is told it neither checks nor replaces the files, so it opens no connection.
    [Fact]
    public async Task ThePublishedPluginDownloadsNothingWhileRefused()
    {
        _rule.Value = 0;
        var folder = InstallBoosting();
        await using var runtime = new LocalCtcVocabulary(_root, async host =>
        {
            using var plugin = new ParakeetCtcPlugin();
            await plugin.ActivateAsync(host);
            return new Lease();
        });
        var error = await runtime.SetEnabledAsync(true);
        Assert.StartsWith("Dictionary boosting unavailable: ", error);
        Assert.EndsWith(DownloadRule.Off, error);
        Assert.False(File.Exists(Path.Combine(_root, ".ctc-assets.lock")));
        Assert.All(BoostingFiles, file => Assert.Equal("content", File.ReadAllText(Path.Combine(folder, file))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARunningBoostingDownloadEndsWithTheRefusalAndTheNextEnableDoesNotStartOne(bool atStart)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, _ => { loads++; entered.SetResult(); return ended.Task; });
        Task setup, stopped;
        try
        {
            if (!atStart) Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
            setup = atStart ? runtime.SetEnabledAsync(true) : runtime.LoadReleasedAsync();
            await entered.Task.WaitAsync(Limit);
            // Allowed: nothing is stopped.
            await runtime.StopRefusedDownloadAsync().WaitAsync(Limit);
            Assert.True(runtime.Busy);
            _rule.Value = 0;
            stopped = runtime.StopRefusedDownloadAsync();
            Assert.False(stopped.IsCompleted);
        }
        // Also after a failed check, or the runtime would wait for this load.
        finally { ended.TrySetCanceled(); }
        await Task.WhenAll(setup, stopped).WaitAsync(Limit);
        Assert.False(runtime.Busy);
        Assert.False(runtime.Enabled);
        Assert.Equal("Dictionary boosting unavailable: " + DownloadRule.Off, runtime.Error);
        // What the policy pass does next.
        Assert.Equal("Dictionary boosting unavailable: " + DownloadRule.Off, await runtime.SetEnabledAsync(true));
        Assert.Equal(1, loads);
    }

    // The load a dictation starts is not one of the settings, and may be the one that downloads.
    [Fact]
    public async Task RefusingDownloadsAlsoWaitsForTheLoadOfADictation()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new LocalCtcVocabulary(_root, _ => { entered.SetResult(); return ended.Task; });
        Task stopped;
        try
        {
            Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
            runtime.PrepareForDictation();
            await entered.Task.WaitAsync(Limit);
            _rule.Value = 0;
            stopped = runtime.StopRefusedDownloadAsync();
            await Task.Delay(100);
            Assert.False(stopped.IsCompleted);
        }
        finally { ended.TrySetCanceled(); }
        await stopped.WaitAsync(Limit);
        Assert.False(runtime.Loaded);
    }
}
