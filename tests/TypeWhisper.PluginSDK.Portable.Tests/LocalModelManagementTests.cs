using Moq;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.WinUI;
using Xunit;

public sealed class LocalModelManagementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "models-" + Guid.NewGuid());
    private readonly Mock<IPcmTranscriptionEnginePlugin> _engine = new();
    private readonly HashSet<string> _downloaded = [LocalTranscriptionPlugin.ModelId];
    private readonly List<string> _loads = [];
    private readonly Lifetime _lifetime = new();
    private sealed class Lifetime : IAsyncDisposable
    {
        public bool Disposed;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    public LocalModelManagementTests()
    {
        _engine.SetupGet(e => e.TranscriptionModels).Returns([new(LocalTranscriptionPlugin.ModelId, "Parakeet"), new("canary", "Canary")]);
        _engine.SetupGet(e => e.SupportsModelDownload).Returns(true);
        _engine.Setup(e => e.IsModelDownloaded(It.IsAny<string>())).Returns((string id) => _downloaded.Contains(id));
        _engine.Setup(e => e.LoadModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string id, CancellationToken _) => _loads.Add(id)).Returns(Task.CompletedTask);
        _engine.Setup(e => e.UnloadModelAsync()).Returns(Task.CompletedTask);
    }
    private LocalTranscriptionPlugin Create(IPluginHostServices? host = null) => new(host ?? new VocabularyHostServices(_root),
        () => Task.FromResult(new LocalTranscriptionLease(_engine.Object, _lifetime)));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    [Fact]
    public async Task ExplicitUnloadKeepsPluginAndDownloadedModelsAvailableForReload()
    {
        await using var runtime = Create(); await runtime.InitializeAsync();
        Assert.Equal(LocalTranscriptionPlugin.ModelId, await runtime.UnloadAsync(default));
        Assert.True(runtime.Enabled);
        Assert.False(runtime.Ready);
        Assert.Null(runtime.ActiveModelId);
        Assert.False(_lifetime.Disposed);
        Assert.True(runtime.Models.Single(model => model.Model.Id == LocalTranscriptionPlugin.ModelId).Downloaded);
        _engine.Verify(engine => engine.UnloadModelAsync(), Times.Once);
        await runtime.ActivateAsync(LocalTranscriptionPlugin.ModelId);
        Assert.True(runtime.Ready);
        Assert.Equal(2, _loads.Count);
    }

    // Setup cancels a load that is no longer wanted. That is no failure of the plugin.
    [Fact]
    public async Task ACanceledLoadReturnsToTheModelBeforeWithoutAnError()
    {
        _downloaded.Add("canary");
        await using var runtime = Create(); await runtime.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        _engine.Setup(e => e.LoadModelAsync("canary", It.IsAny<CancellationToken>())).Returns((string _, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct));
        var loading = runtime.ActivateAsync("canary", cancellation.Token, persistSelection: false);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        Assert.Equal((LocalTranscriptionPlugin.ModelId, null, false), (runtime.ActiveModelId, runtime.Error, runtime.Busy));
    }

    [Fact]
    public async Task FailedUnloadDoesNotPublishAnUnloadedModel()
    {
        await using var runtime = Create(); await runtime.InitializeAsync();
        _engine.Setup(engine => engine.UnloadModelAsync()).ThrowsAsync(new IOException("Unload failed"));
        await Assert.ThrowsAsync<IOException>(() => runtime.UnloadAsync(default));
        Assert.True(runtime.Ready);
        Assert.False(runtime.Busy);
        Assert.False(_lifetime.Disposed);
    }

    [Fact]
    public async Task CanceledUnloadDoesNotCallNativeEngine()
    {
        await using var runtime = Create(); await runtime.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.UnloadAsync(cancellation.Token));
        Assert.True(runtime.Ready);
        _engine.Verify(engine => engine.UnloadModelAsync(), Times.Never);
    }

    [Fact]
    public async Task CancellationDuringUnloadDrainsNativeWorkAndReflectsReleasedResources()
    {
        await using var runtime = Create(); await runtime.InitializeAsync();
        var native = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.Setup(engine => engine.UnloadModelAsync()).Returns(native.Task);
        using var cancellation = new CancellationTokenSource();
        var unloading = runtime.UnloadAsync(cancellation.Token);
        cancellation.Cancel();
        Assert.False(unloading.IsCompleted);
        Assert.True(runtime.Busy);
        native.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => unloading);
        Assert.False(runtime.Ready);
        Assert.False(runtime.Busy);
        Assert.True(runtime.Enabled);
    }

    [Fact]
    public async Task FullDecodeRetainsSdkSegmentsAndProbabilityWithoutReconstructingTiming()
    {
        var response = new PluginTranscriptionResult("Hallo Welt", "de", 2, 0.2f)
        { Segments = [new("Hallo", 0.12, 0.83), new("Welt", 1.1, 1.72)] };
        _engine.SetupGet(e => e.SupportedLanguages).Returns(["de"]);
        _engine.Setup(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), "de", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(response);
        await using var runtime = Create(); await runtime.InitializeAsync();
        var decoded = await runtime.DecodeResultAsync([0.1f], "de", false, default);
        Assert.Same(response, decoded);
        Assert.Same(response.Segments, decoded.Segments);
        Assert.Empty(decoded.TokenTimings);
    }

    [Fact]
    public async Task CancelDuringNativeDecodeDrainsThenRejectsLateResult()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var native = new TaskCompletionSource<PluginTranscriptionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.Setup(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), null, false, It.IsAny<CancellationToken>()))
            .Returns(() => { entered.SetResult(); return native.Task; });
        await using var runtime = Create(); await runtime.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        var decoding = runtime.DecodeResultAsync([0.1f], null, false, cancellation.Token);
        await entered.Task;
        cancellation.Cancel();
        Assert.False(decoding.IsCompleted);
        native.SetResult(new("Late text", "en", 1, null));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => decoding);
    }

    [Fact]
    public async Task NativeTranslationPassesTranslateFlagOnlyForCapableLoadedModel()
    {
        _downloaded.Add("canary");
        _engine.SetupGet(e => e.SupportsTranslation).Returns(() => _loads.LastOrDefault() == "canary");
        _engine.SetupGet(e => e.SupportedLanguages).Returns(["en", "de"]);
        _engine.Setup(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), "de", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTranscriptionResult("Good morning", "de", 1, null));
        await using var runtime = Create(); await runtime.InitializeAsync();
        Assert.False(runtime.SupportsTranslation);
        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.DecodeAsync([0f], false, translate: true));
        _engine.Verify(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        await runtime.ActivateAsync("canary"); runtime.SelectLanguage("de");
        Assert.True(runtime.SupportsTranslation);
        Assert.Equal("Good morning", (await runtime.DecodeAsync([0f], false, translate: true)).Text);
        _engine.Verify(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), "de", true, It.IsAny<CancellationToken>()), Times.Once);
        await runtime.ActivateAsync(LocalTranscriptionPlugin.ModelId);
        Assert.False(runtime.SupportsTranslation);
        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.DecodeAsync([0f], false, translate: true));
        _engine.Verify(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MissingModelKeepsPluginAvailableForDownload()
    {
        _downloaded.Clear();
        await using var runtime = Create(); await runtime.InitializeAsync();
        Assert.True(runtime.Enabled); Assert.False(runtime.Ready); Assert.Equal(2, runtime.Models.Count);
        Assert.Empty(_loads);
    }
    [Fact]
    public async Task SuccessfulSwitchPersistsAndRestoresSelection()
    {
        _downloaded.Add("canary");
        await using (var runtime = Create()) { await runtime.InitializeAsync(); await runtime.ActivateAsync("canary"); Assert.Equal("canary", runtime.ActiveModelId); }
        _loads.Clear();
        await using var restarted = Create(); await restarted.InitializeAsync();
        Assert.Equal(["canary"], _loads); Assert.Equal("canary", restarted.ActiveModelId);
    }
    [Fact]
    public async Task FailedSwitchRestoresPreviousModelAndSavedSelection()
    {
        _downloaded.Add("canary");
        _engine.Setup(e => e.LoadModelAsync("canary", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("invalid model"));
        await using var runtime = Create(); await runtime.InitializeAsync();
        await Assert.ThrowsAsync<IOException>(() => runtime.ActivateAsync("canary"));
        Assert.True(runtime.Ready); Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
        Assert.Equal(2, _loads.Count);
    }
    [Fact]
    public async Task SavedProcessingDeviceIsAppliedAndDefaultsToAutomatic()
    {
        var applied = new List<TranscriptionAccelerationPreference>();
        _engine.Setup(e => e.SetAccelerationPreference(It.IsAny<TranscriptionAccelerationPreference>())).Callback(applied.Add);
        _engine.SetupGet(e => e.SupportedAccelerationBackends).Returns([TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.AmdVulkan]);
        await using (var runtime = Create()) { await runtime.InitializeAsync(); Assert.Equal(TranscriptionAccelerationPreference.Auto, runtime.Acceleration); }
        new VocabularyHostServices(_root).SetSetting(LocalTranscriptionPlugin.AccelerationSetting, "AmdVulkan");
        await using (var runtime = Create()) await runtime.InitializeAsync();
        // NVIDIA CUDA from an earlier plugin and devices the plugin never offered read as Automatic.
        new VocabularyHostServices(_root).SetSetting(LocalTranscriptionPlugin.AccelerationSetting, "NvidiaCuda");
        await using (var runtime = Create()) await runtime.InitializeAsync();
        new VocabularyHostServices(_root).SetSetting(LocalTranscriptionPlugin.AccelerationSetting, "AmdRocm");
        await using (var runtime = Create()) await runtime.InitializeAsync();
        Assert.Equal([TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.AmdVulkan,
            TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.Auto], applied);
    }
    [Fact]
    public async Task TheGraphicsCardChoiceFollowsWhatThePluginOffers()
    {
        await using var runtime = Create(); await runtime.InitializeAsync();
        Assert.Null(runtime.GpuChoice);
        Assert.False(runtime.SupportsDeviceChoice);
        Assert.Equal([TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.Cpu], runtime.AccelerationChoices);

        _engine.SetupGet(e => e.SupportedAccelerationBackends).Returns([TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.AmdVulkan]);
        Assert.Equal(TranscriptionAccelerationPreference.AmdVulkan, runtime.GpuChoice);

        // Plugin versions before 1.3 offered NVIDIA CUDA, which exists only for x64.
        _engine.SetupGet(e => e.SupportedAccelerationBackends).Returns([TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda]);
        var x64 = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;
        Assert.Equal(x64 ? TranscriptionAccelerationPreference.NvidiaCuda : null, runtime.GpuChoice);
    }
    [Fact]
    public async Task ChangingTheProcessingDeviceSavesItAndLoadsTheActiveModelAgain()
    {
        var current = TranscriptionAccelerationPreference.Auto;
        var loadedWith = new List<TranscriptionAccelerationPreference>();
        _engine.Setup(e => e.SetAccelerationPreference(It.IsAny<TranscriptionAccelerationPreference>())).Callback((TranscriptionAccelerationPreference value) => current = value);
        _engine.Setup(e => e.LoadModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback(() => loadedWith.Add(current)).Returns(Task.CompletedTask);
        _engine.SetupGet(e => e.SupportedAccelerationBackends).Returns([TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.AmdVulkan]);
        await using var runtime = Create(); await runtime.InitializeAsync();
        await runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.Cpu);
        await runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.AmdVulkan);
        Assert.Equal([TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.Cpu, TranscriptionAccelerationPreference.AmdVulkan], loadedWith);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        Assert.Equal("AmdVulkan", new VocabularyHostServices(_root).GetSetting<string>(LocalTranscriptionPlugin.AccelerationSetting));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.NvidiaCuda));
    }
    [Fact]
    public async Task FailedProcessingDeviceChangeRestoresThePreviousDeviceAndModel()
    {
        var current = TranscriptionAccelerationPreference.Auto;
        _engine.Setup(e => e.SetAccelerationPreference(It.IsAny<TranscriptionAccelerationPreference>())).Callback((TranscriptionAccelerationPreference value) => current = value);
        _engine.Setup(e => e.LoadModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => current == TranscriptionAccelerationPreference.Cpu ? Task.FromException(new InvalidOperationException("Worker did not start")) : Task.CompletedTask);
        await using var runtime = Create(); await runtime.InitializeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.Cpu));
        Assert.Equal(TranscriptionAccelerationPreference.Auto, current);
        Assert.Equal(TranscriptionAccelerationPreference.Auto, runtime.Acceleration);
        Assert.True(runtime.Ready); Assert.False(runtime.Busy);
        Assert.Contains("Worker did not start", runtime.Error);
    }
    [Fact]
    public async Task FailedRollbackSaysTheModelIsNotLoaded()
    {
        await using var runtime = Create(); await runtime.InitializeAsync();
        _engine.Setup(e => e.LoadModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("Worker failed"));
        await Assert.ThrowsAsync<IOException>(() => runtime.SetAccelerationAsync(TranscriptionAccelerationPreference.Cpu));
        Assert.False(runtime.Ready);
        Assert.Equal(TranscriptionAccelerationPreference.Auto, runtime.Acceleration);
        Assert.Contains("Worker failed", runtime.Error);
        Assert.Contains("not loaded", runtime.Error);
    }
    [Fact]
    public async Task RequestModelSelectionDoesNotPersistAndCanRestoreAfterCancellation()
    {
        _downloaded.Add("canary");
        await using var runtime = Create(); await runtime.InitializeAsync();
        var previous = runtime.ActiveModelId!;
        using var request = new CancellationTokenSource();
        await runtime.ActivateAsync("canary", request.Token, persistSelection: false);
        Assert.Equal("canary", runtime.ActiveModelId);
        Assert.Equal(previous, new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
        request.Cancel();
        await runtime.ActivateAsync(previous, CancellationToken.None, persistSelection: false);
        Assert.Equal(previous, runtime.ActiveModelId);
        Assert.Equal(previous, new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
    }
    [Fact]
    public async Task CanceledRequestModelLoadRestoresPreviousModelWithoutSaving()
    {
        _downloaded.Add("canary");
        await using var runtime = Create(); await runtime.InitializeAsync();
        using var request = new CancellationTokenSource();
        _engine.Setup(engine => engine.LoadModelAsync("canary", It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken token) => { request.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.ActivateAsync("canary", request.Token, persistSelection: false));
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
    }
    [Fact]
    public async Task RequestModelCanRestoreAnInitiallyUnloadedState()
    {
        _downloaded.Add("canary");
        await using var runtime = Create(); await runtime.InitializeAsync();
        await runtime.UnloadAsync(CancellationToken.None);
        await runtime.ActivateAsync("canary", CancellationToken.None, persistSelection: false);
        await runtime.UnloadAsync(CancellationToken.None);
        Assert.Null(runtime.ActiveModelId);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
    }
    [Fact]
    public async Task RequestDownloadCancellationPropagatesAndKeepsSelection()
    {
        await using var runtime = Create(); await runtime.InitializeAsync();
        using var request = new CancellationTokenSource();
        _engine.Setup(engine => engine.DownloadModelAsync("canary", It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IProgress<double> progress, CancellationToken token) =>
            { request.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.DownloadAsync("canary", request.Token, propagateErrors: true));
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        Assert.False(runtime.Busy);
        Assert.Null(runtime.DownloadingModelId);
    }
    [Fact]
    public async Task PersistenceFailureRollsBackLoadedModel()
    {
        _downloaded.Add("canary");
        var host = new Mock<IPluginHostServices>();
        host.Setup(h => h.SetSetting("SelectedModelId", "canary")).Throws(new IOException("disk full"));
        await using var runtime = Create(host.Object); await runtime.SetEnabledAsync(true);
        await Assert.ThrowsAsync<IOException>(() => runtime.ActivateAsync("canary"));
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        Assert.Equal([LocalTranscriptionPlugin.ModelId, "canary", LocalTranscriptionPlugin.ModelId], _loads);
    }
    [Fact]
    public async Task DownloadReportsProgressAndDoesNotSelectTheModel()
    {
        _engine.Setup(e => e.DownloadModelAsync("canary", It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, IProgress<double> progress, CancellationToken ct) => { progress.Report(0.4); progress.Report(2); _downloaded.Add("canary"); return Task.CompletedTask; });
        await using var runtime = Create(); await runtime.InitializeAsync(); await runtime.DownloadAsync("canary");
        Assert.True(runtime.Models.Single(m => m.Model.Id == "canary").Downloaded);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId); Assert.Equal(1, runtime.Progress); Assert.False(runtime.Busy);
    }
    [Fact]
    public async Task CancelDrainsDownloadAndRejectsCompetingOperations()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.Setup(e => e.DownloadModelAsync("canary", It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, IProgress<double> progress, CancellationToken ct) => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); });
        await using var runtime = Create(); await runtime.InitializeAsync();
        var downloading = runtime.DownloadAsync("canary"); await started.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ActivateAsync(LocalTranscriptionPlugin.ModelId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SetEnabledAsync(false));
        Assert.False(_lifetime.Disposed); runtime.CancelDownload(); await downloading;
        Assert.False(runtime.Busy); Assert.Null(runtime.DownloadingModelId); Assert.Null(runtime.Error);
        Assert.True(runtime.Ready); Assert.Contains("canceled", runtime.Feedback);
    }
    // An installed Parakeet whose newer version downloads until the returned source ends it.
    private (TaskCompletionSource Started, TaskCompletionSource End) NewerVersion()
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously), end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        long? size = 622_000_000;
        _engine.Setup(e => e.ModelUpdateBytes(LocalTranscriptionPlugin.ModelId)).Returns(() => size);
        _engine.Setup(e => e.DownloadModelUpdateAsync(LocalTranscriptionPlugin.ModelId, It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, IProgress<double> _, CancellationToken ct) => { started.SetResult(); await end.Task.WaitAsync(ct); size = null; });
        _engine.Setup(e => e.FinishModelUpdateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return (started, end);
    }
    [Fact]
    public async Task DictationsAndAnotherModelDoNotWaitForTheDownloadOfANewerVersion()
    {
        _downloaded.Add("canary");
        _engine.Setup(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTranscriptionResult("text", "en", 1, null));
        var (started, end) = NewerVersion();
        await using var runtime = Create(); await runtime.InitializeAsync();
        Assert.Equal(622_000_000, runtime.Models.Single(m => m.Model.Id == LocalTranscriptionPlugin.ModelId).UpdateBytes);
        var updating = runtime.DownloadUpdateAsync(LocalTranscriptionPlugin.ModelId, null, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((false, true, LocalTranscriptionPlugin.ModelId), (runtime.Busy, runtime.Ready, runtime.UpdatingModelId));
        Assert.Equal("text", (await runtime.DecodeAsync(new float[1600], false).WaitAsync(TimeSpan.FromSeconds(10))).Text);
        await runtime.ActivateAsync("canary").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("canary", runtime.ActiveModelId);
        Assert.False(updating.IsCompleted);
        end.SetResult(); await updating;
        Assert.Null(runtime.UpdatingModelId);
        await runtime.FinishUpdateAsync(LocalTranscriptionPlugin.ModelId);
        _engine.Verify(e => e.FinishModelUpdateAsync(LocalTranscriptionPlugin.ModelId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(runtime.Busy);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningThePluginOffOrQuittingCancelsTheDownloadOfANewerVersionBeforeTheRelease(bool quit)
    {
        var (started, _) = NewerVersion();
        await using var runtime = Create(); await runtime.InitializeAsync();
        var updating = runtime.DownloadUpdateAsync(LocalTranscriptionPlugin.ModelId, null, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var ending = quit ? runtime.DisposeAsync().AsTask() : runtime.SetEnabledAsync(false);
        await ending.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updating.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(_lifetime.Disposed);
        Assert.Null(runtime.UpdatingModelId);
    }
    [Fact]
    public async Task ALostConnectionDuringTheDownloadOfANewerVersionIsNoCancellation()
    {
        var (_, _) = NewerVersion();
        _engine.Setup(e => e.DownloadModelUpdateAsync(It.IsAny<string>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("timeout"));
        await using var runtime = Create(); await runtime.InitializeAsync();
        await Assert.ThrowsAsync<TimeoutException>(() => runtime.DownloadUpdateAsync(LocalTranscriptionPlugin.ModelId, null, default));
        Assert.Null(runtime.UpdatingModelId);
    }
    [Fact]
    public async Task FailedDownloadCanBeRetried()
    {
        _engine.SetupSequence(e => e.DownloadModelAsync("canary", It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("offline")).Returns(Task.CompletedTask);
        await using var runtime = Create(); await runtime.InitializeAsync(); await runtime.DownloadAsync("canary");
        Assert.Contains(TypeWhisper.Presentation.DownloadFailure.Text(new HttpRequestException("offline")), runtime.Error); Assert.True(runtime.Ready);
        _downloaded.Add("canary"); await runtime.DownloadAsync("canary"); Assert.Null(runtime.Error);
    }
    [Theory]
    [InlineData(null)]
    [InlineData(0.95f)]
    public async Task SelectedLanguageIsPersistedAndPassedToTranscription(float? probability)
    {
        _engine.SetupGet(e => e.SupportedLanguages).Returns(["en", "de", "fr", "es"]);
        _engine.Setup(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), "de", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTranscriptionResult("Hallo", "de", 1, probability));
        await using var runtime = Create(); await runtime.InitializeAsync(); runtime.SelectLanguage("de");
        var result = await runtime.DecodeAsync([0f], false);
        Assert.Equal("Hallo", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(probability, result.NoSpeechProbability);
        Assert.Equal("de", new VocabularyHostServices(_root).GetSetting<string>("Language"));
        Assert.Throws<ArgumentException>(() => runtime.SelectLanguage("xx"));
    }
    [Fact]
    public async Task SeveralLanguagesReachALocalModelThatAcceptsThem()
    {
        _engine.SetupGet(e => e.SupportedLanguages).Returns(["en", "de", "fr"]);
        _engine.SetupGet(e => e.SupportsPcmLanguageHints).Returns(true);
        _engine.Setup(e => e.TranscribePcmWithLanguageHintsAsync(It.IsAny<ReadOnlyMemory<float>>(), new[] { "fr", "de" }, false, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTranscriptionResult("Bonjour", "fr", 1, null));
        await using (var runtime = Create())
        {
            await runtime.InitializeAsync();
            runtime.SelectLanguages(["fr", "de"]);
            Assert.Equal("Bonjour", (await runtime.DecodeAsync([0f], false)).Text);
            Assert.Throws<ArgumentException>(() => runtime.SelectLanguages(["fr", "xx"]));
            Assert.Throws<ArgumentException>(() => runtime.SelectLanguages([]));
        }
        // Another model of the plugin takes one language: the first, while the selection stays saved.
        _engine.SetupGet(e => e.SupportsPcmLanguageHints).Returns(false);
        await using var restarted = Create(); await restarted.InitializeAsync();
        Assert.Equal(["fr", "de"], restarted.SelectedLanguages);
        Assert.Equal("fr", restarted.Language);
        Assert.Throws<ArgumentException>(() => restarted.SelectLanguages(["de", "en"]));
    }
    [Fact]
    public async Task ModelThatDetectsTheLanguageKeepsTheChoiceForTextProcessingOnly()
    {
        new VocabularyHostServices(_root).SetSetting("Language", "en");
        _engine.SetupGet(e => e.SupportedLanguages).Returns([]);
        _engine.Setup(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), null, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PluginTranscriptionResult("Hallo", null, 1, null));
        await using var runtime = Create(); await runtime.InitializeAsync();
        // A language saved for a model with a language list does not carry over.
        Assert.Equal("auto", runtime.Language);
        runtime.SelectLanguage("de");
        Assert.Equal("de", runtime.Language);
        Assert.Equal("de", new VocabularyHostServices(_root).GetSetting<string>("TextLanguage"));
        Assert.Equal("en", new VocabularyHostServices(_root).GetSetting<string>("Language"));
        Assert.Equal("Hallo", (await runtime.DecodeAsync([0f], false)).Text);
        _engine.Verify(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), null, false, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Throws<ArgumentException>(() => runtime.SelectLanguage("xx"));
        runtime.SelectLanguage("auto");
        Assert.Equal("auto", runtime.Language);
    }
    [Fact]
    public async Task InitialLoadFailureLeavesCatalogAvailableAndRetryWorks()
    {
        _engine.SetupSequence(e => e.LoadModelAsync(LocalTranscriptionPlugin.ModelId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("load failed")).Returns(Task.CompletedTask);
        await using var runtime = Create(); await runtime.InitializeAsync();
        Assert.True(runtime.Enabled); Assert.False(runtime.Ready); Assert.NotNull(runtime.Error);
        await runtime.ActivateAsync(LocalTranscriptionPlugin.ModelId);
        Assert.True(runtime.Ready); Assert.Null(runtime.Error);
    }

    private void AllowRemoval()
    {
        _downloaded.Add("canary");
        _engine.SetupGet(e => e.SupportsModelRemoval).Returns(true);
        _engine.Setup(e => e.RemoveModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken _) => { _downloaded.Remove(id); return Task.CompletedTask; });
    }

    [Fact]
    public async Task RemovalPreservesLoadedModelAndSavedSelection()
    {
        AllowRemoval();
        await using var runtime = Create(); await runtime.InitializeAsync();
        await runtime.RemoveAsync("canary", runtime.Generation, default);
        Assert.DoesNotContain("canary", _downloaded);
        Assert.Contains(LocalTranscriptionPlugin.ModelId, _downloaded);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
        Assert.Single(_loads);
        Assert.False(runtime.Busy);
        Assert.Null(runtime.RemovingModelId);
    }

    [Fact]
    public async Task LoadedModelIsUnloadedRemovedAndNoLongerSaved()
    {
        AllowRemoval();
        await using var runtime = Create(); await runtime.InitializeAsync();
        Assert.True(runtime.IsModelInUse(LocalTranscriptionPlugin.ModelId));
        await runtime.RemoveAsync(LocalTranscriptionPlugin.ModelId, runtime.Generation, default);
        _engine.Verify(e => e.UnloadModelAsync(), Times.Once);
        Assert.DoesNotContain(LocalTranscriptionPlugin.ModelId, _downloaded);
        Assert.Null(runtime.ActiveModelId);
        Assert.False(runtime.Ready);
        Assert.Null(new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));

        // The next start loads the other downloaded model, although the removed one is first and recommended.
        _engine.SetupGet(e => e.TranscriptionModels).Returns([new(LocalTranscriptionPlugin.ModelId, "Parakeet") { IsRecommended = true }, new("canary", "Canary")]);
        await using var restarted = Create(); await restarted.InitializeAsync();
        Assert.Equal("canary", restarted.ActiveModelId);
    }

    [Fact]
    public async Task PluginSelectedModelIsUnloadedOnlyWhileNothingElseIsActive()
    {
        AllowRemoval();
        await using var runtime = Create(); await runtime.InitializeAsync();
        _engine.SetupGet(e => e.SelectedModelId).Returns("canary");
        Assert.False(runtime.IsModelInUse("canary"));
        // Another model is active: the engine holds its files, not this model's, and it stays loaded.
        await runtime.RemoveAsync("canary", runtime.Generation, default);
        _engine.Verify(e => e.UnloadModelAsync(), Times.Never);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, runtime.ActiveModelId);
        Assert.Equal(LocalTranscriptionPlugin.ModelId, new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));

        _downloaded.Add("canary");
        await runtime.UnloadAsync(default);
        _engine.Invocations.Clear();
        await runtime.RemoveAsync("canary", runtime.Generation, default);
        _engine.Verify(e => e.UnloadModelAsync(), Times.Once);
        Assert.DoesNotContain("canary", _downloaded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanceledRemovalClearsTheSavedSelectionOnlyWhenTheFilesAreGone(bool deleted)
    {
        AllowRemoval();
        await using var runtime = Create(); await runtime.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        _engine.Setup(e => e.RemoveModelAsync(LocalTranscriptionPlugin.ModelId, It.IsAny<CancellationToken>()))
            .Returns(() => { if (deleted) _downloaded.Remove(LocalTranscriptionPlugin.ModelId); cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.RemoveAsync(LocalTranscriptionPlugin.ModelId, runtime.Generation, cancellation.Token));
        var saved = new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId");
        if (deleted) Assert.Null(saved);
        else Assert.Equal(LocalTranscriptionPlugin.ModelId, saved);
    }

    [Fact]
    public async Task RemovalRejectsReactivatedPackageAndUnknownModel()
    {
        AllowRemoval();
        await using var runtime = Create(); await runtime.InitializeAsync();
        var oldGeneration = runtime.Generation;
        await runtime.SetEnabledAsync(false); await runtime.SetEnabledAsync(true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RemoveAsync("canary", oldGeneration, default));
        await Assert.ThrowsAsync<ArgumentException>(() => runtime.RemoveAsync("../canary", runtime.Generation, default));
        _engine.Verify(e => e.RemoveModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UnsupportedRemovalAndFalseSuccessPreserveRetry()
    {
        _downloaded.Add("canary");
        await using var runtime = Create(); await runtime.InitializeAsync();
        await Assert.ThrowsAsync<NotSupportedException>(() => runtime.RemoveAsync("canary", runtime.Generation, default));
        _engine.SetupGet(e => e.SupportsModelRemoval).Returns(true);
        _engine.Setup(e => e.RemoveModelAsync("canary", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await Assert.ThrowsAsync<IOException>(() => runtime.RemoveAsync("canary", runtime.Generation, default));
        Assert.False(runtime.Busy);
        AllowRemoval();
        await runtime.RemoveAsync("canary", runtime.Generation, default);
        Assert.Null(runtime.Error);
    }

    [Fact]
    public async Task CancellationDrainsRemovalBeforeCompetingChanges()
    {
        AllowRemoval();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _engine.Setup(e => e.RemoveModelAsync("canary", It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.SetResult(); await finish.Task; _downloaded.Remove("canary"); });
        await using var runtime = Create(); await runtime.InitializeAsync();
        using var cancellation = new CancellationTokenSource();
        var operation = runtime.RemoveAsync("canary", runtime.Generation, cancellation.Token);
        await entered.Task; cancellation.Cancel();
        Assert.False(operation.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ActivateAsync("canary"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.SetEnabledAsync(false));
        finish.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.False(runtime.Busy);
        Assert.Contains("some files may already", runtime.Feedback);
        Assert.True(runtime.Ready);
    }

    [Fact]
    public async Task MissingModelRemovalDoesNotCallPluginAgain()
    {
        AllowRemoval();
        await using var runtime = Create(); await runtime.InitializeAsync();
        await runtime.RemoveAsync("canary", runtime.Generation, default);
        await runtime.RemoveAsync("canary", runtime.Generation, default);
        _engine.Verify(e => e.RemoveModelAsync("canary", It.IsAny<CancellationToken>()), Times.Once);
    }
}
