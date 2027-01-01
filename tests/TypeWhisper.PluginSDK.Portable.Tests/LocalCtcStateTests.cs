using Moq;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.WinUI;
using Xunit;

public sealed class LocalCtcStateTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ctc-state-" + Guid.NewGuid());
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    private sealed class Lease : IVocabularyPluginLease
    {
        public IVocabularyRescorerPlugin Plugin { get; } = Mock.Of<IVocabularyRescorerPlugin>();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // The rescoring model follows the idle policy of the transcription model; a recording loads it again.
    [Fact]
    public async Task AReleasedModelLoadsAgainWhenADictationStarts()
    {
        var time = new ManualTimeProvider();
        var loads = 0;
        Task<IVocabularyPluginLease> Load(IPluginHostServices _) { loads++; return Task.FromResult<IVocabularyPluginLease>(new Lease()); }
        await using var runtime = new LocalCtcVocabulary(_root, Load, idlePolicy: new ModelIdleUnloadPolicy(60, time));
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.True(runtime.Loaded);
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.True(runtime.Enabled);
        Assert.False(runtime.Loaded);
        runtime.PrepareForDictation();
        await ManualTimeProvider.WaitUntilAsync(() => runtime.Loaded);
        Assert.Equal(2, loads);
        // A loaded model is not prepared again.
        runtime.PrepareForDictation();
        Assert.Equal(2, loads);
    }

    // The start enables the add-on without its model, so the first dictation does not wait for it.
    [Fact]
    public async Task ADictationThatEndsWhileTheReleasedModelLoadsIsStillRescored()
    {
        var load = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, _ => { Interlocked.Increment(ref loads); return load.Task; });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        Assert.Equal(0, loads);
        var plugin = new Mock<IVocabularyRescorerPlugin>();
        plugin.SetupGet(p => p.IsReady).Returns(true);
        plugin.Setup(p => p.RescoreAsync(It.IsAny<VocabularyRescoreRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((VocabularyRescoreRequest request, CancellationToken _) => new(request.RecordingId, []));
        var loading = runtime.LoadReleasedAsync();
        Task rescored;
        try
        {
            // A dictation asks at its start whether it will be rescored.
            Assert.True(runtime.Enabled);
            Assert.True(runtime.Busy);
            rescored = runtime.RefineAsync(Guid.NewGuid(), "type whisper", new float[16000], [new("type whisper", 0.1, 0.8)],
                [new() { Id = "term", EntryType = TypeWhisper.Core.Models.DictionaryEntryType.Term, Original = "TypeWhisper" }]);
            Assert.False(rescored.IsCompleted);
        }
        finally { load.SetResult(Mock.Of<IVocabularyPluginLease>(lease => lease.Plugin == plugin.Object)); }
        await loading.WaitAsync(TimeSpan.FromSeconds(20));
        await rescored.WaitAsync(TimeSpan.FromSeconds(20));
        plugin.Verify(p => p.RescoreAsync(It.Is<VocabularyRescoreRequest>(request => request.Text == "type whisper" && request.Terms.Single().Text == "TypeWhisper"),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, loads);
        Assert.True(runtime.Loaded);
        Assert.False(runtime.Busy);
        Assert.Null(runtime.Error);
    }

    private static Task<VocabularyOutcome> Refine(LocalCtcVocabulary runtime, CancellationToken ct = default) =>
        runtime.RefineAsync(Guid.NewGuid(), "type whisper", new float[16000], [new("type whisper", 0.1, 0.8)],
            [new() { Id = "term", EntryType = TypeWhisper.Core.Models.DictionaryEntryType.Term, Original = "TypeWhisper" }], ct);

    // Turning the plugin on holds the dictation session, which must not wait for these files.
    [Fact]
    public async Task TurningTheAddOnOnWithItsPluginDoesNotWaitForItsFiles()
    {
        var load = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, _ => { Interlocked.Increment(ref loads); return load.Task; });
        try
        {
            Assert.Null(await runtime.FollowPluginAsync(true).WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Equal((true, true, false), (runtime.Enabled, runtime.Busy, runtime.Loaded));
            // Following again leaves the load that runs alone.
            Assert.Null(await runtime.FollowPluginAsync(true).WaitAsync(TimeSpan.FromSeconds(20)));
        }
        finally { load.SetResult(new Lease()); }
        await runtime.Preparation.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((1, true, false, null), (loads, runtime.Loaded, runtime.Busy, runtime.Error));
        Assert.Null(await runtime.FollowPluginAsync(false));
        Assert.False(runtime.Enabled);
    }

    [Fact]
    public async Task FilesThatCannotBeDownloadedBesideTheSessionOfferARetry()
    {
        await using var runtime = new LocalCtcVocabulary(_root, _ => throw new IOException("no connection"));
        Assert.Null(await runtime.FollowPluginAsync(true));
        await runtime.Preparation.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(runtime.Enabled);
        Assert.Contains("no connection", runtime.Error);
    }

    // The text of a dictation never waits for a download, whether that runs already or this text would start it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATextKeepsItsWordsWhileTheFilesDownload(bool runsAlready)
    {
        var download = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new Mock<IVocabularyRescorerPlugin>();
        plugin.SetupGet(p => p.IsReady).Returns(true);
        plugin.Setup(p => p.RescoreAsync(It.IsAny<VocabularyRescoreRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((VocabularyRescoreRequest request, CancellationToken _) => new(request.RecordingId, [new(0, 12, "TypeWhisper", 1)]));
        await using var runtime = new LocalCtcVocabulary(_root, async host =>
        {
            host.Log(PluginLogLevel.Info, "Downloading NVIDIA dictionary boosting model…");
            started.TrySetResult();
            await download.Task;
            return Mock.Of<IVocabularyPluginLease>(lease => lease.Plugin == plugin.Object);
        });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        if (runsAlready)
        {
            runtime.PrepareForDictation();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        try
        {
            var text = Refine(runtime);
            if (!runsAlready)
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
                // This load belongs to the text, so it ends with it. The next one goes on by itself.
                download.SetResult();
            }
            var kept = await text.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(("type whisper", false), (kept.Text, kept.Modified));
            Assert.True(runtime.Enabled);
        }
        finally { download.TrySetResult(); }
        await ManualTimeProvider.WaitUntilAsync(() => runtime.Loaded);
        Assert.Equal("TypeWhisper", (await Refine(runtime)).Text);
    }

    [Fact]
    public async Task ACancelledTextStaysCancelledWhileTheFilesDownload()
    {
        var download = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new LocalCtcVocabulary(_root, host => { host.Log(PluginLogLevel.Info, "Downloading"); return download.Task; });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Refine(runtime, cancellation.Token));
        download.SetResult(new Lease());
    }

    // A dictation loads the model too, and its failure says nothing about the load that follows.
    [Fact]
    public async Task AnEarlierLoadThatFailedDoesNotTurnTheAddOnOff()
    {
        var first = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, _ =>
        {
            if (Interlocked.Increment(ref loads) > 1) return Task.FromResult<IVocabularyPluginLease>(new Lease());
            entered.SetResult();
            return first.Task;
        });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        runtime.PrepareForDictation();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var loading = runtime.LoadReleasedAsync();
        // Long enough for the second load to wait behind the first one.
        await Task.Delay(100);
        first.SetException(new IOException("missing model"));
        await loading.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((2, true, true, null), (loads, runtime.Enabled, runtime.Loaded, runtime.Error));
    }

    [Fact]
    public async Task AReleasedModelThatCannotLoadTurnsTheAddOnOffAndOffersARetry()
    {
        var fail = true;
        await using var runtime = new LocalCtcVocabulary(_root, _ => fail
            ? throw new IOException("missing model") : Task.FromResult<IVocabularyPluginLease>(new Lease()));
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        await runtime.LoadReleasedAsync();
        Assert.False(runtime.Enabled);
        Assert.False(runtime.Busy);
        Assert.Contains("missing model", runtime.Error);
        fail = false;
        Assert.Null(await runtime.SetEnabledAsync(true));
        Assert.True(runtime.Loaded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReleasedModelLoadEndsWhenItIsCanceledOrTheAddOnIsTurnedOff(bool turnedOff)
    {
        var load = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new LocalCtcVocabulary(_root, _ => { entered.SetResult(); return load.Task; });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        var loading = runtime.LoadReleasedAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Task off = Task.CompletedTask;
        if (turnedOff) off = runtime.SetEnabledAsync(false);
        else runtime.RequestCancelActivation();
        load.SetResult(new Lease());
        await Task.WhenAll(loading, off).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(runtime.Enabled);
        Assert.False(runtime.Loaded);
        Assert.False(runtime.Busy);
        // Turned off is a choice; a canceled setup keeps the reason and the way back.
        if (turnedOff) Assert.Null(runtime.Error); else Assert.Contains("canceled", runtime.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParentEnablementOverridesLegacyStandalonePreference(bool enabled)
    {
        var host = new VocabularyHostServices(_root);
        host.SetSetting("Enabled", !enabled);
        var loads = 0;
        Task<IVocabularyPluginLease> Load(IPluginHostServices _) { loads++; return Task.FromResult<IVocabularyPluginLease>(new Lease()); }
        await using var runtime = new LocalCtcVocabulary(_root, Load);
        Assert.Null(await runtime.SetEnabledAsync(enabled));
        Assert.Equal(enabled, runtime.Enabled);
        Assert.Equal(enabled ? 1 : 0, loads);
        Assert.Null(runtime.Error);
        // No independent preference is written by the internal dependency.
        Assert.Equal(!enabled, host.GetSetting<bool>("Enabled"));
        Assert.Null(await runtime.SetEnabledAsync(false));
        Assert.False(runtime.Enabled);
    }

    // The final decode pads 0.3 s of silence, so token timings can end after the captured audio (#576).
    [Fact]
    public void TimingsEndingInDecodePaddingAreFittedToTheCapturedAudio()
    {
        VocabularyTokenTiming[] timings = [new("Type", 0.4, 0.8), new("Whisper", 1.44, 1.92), new(".", 1.9, 2.1)];

        var fitted = LocalCtcVocabulary.FitTimingsToAudio(timings, 1.83);

        Assert.Equal(timings[0], fitted[0]);
        Assert.Equal(new VocabularyTokenTiming("Whisper", 1.44, 1.83), fitted[1]);
        Assert.Equal(1.83, fitted[2].EndSeconds);
        Assert.True(fitted[2].StartSeconds < fitted[2].EndSeconds);
        Assert.Same(timings, LocalCtcVocabulary.FitTimingsToAudio(timings, 2.1));
    }

    [Fact]
    public async Task FailedActivationCanBeRetriedAndDependencyCanBeDisabled()
    {
        var fail = true;
        await using var runtime = new LocalCtcVocabulary(_root, _ => fail
            ? throw new IOException("missing model") : Task.FromResult<IVocabularyPluginLease>(new Lease()));
        var packagePath = Path.Combine(_root, LocalCtcVocabulary.PluginId);
        var package = new InstalledPluginPackage(packagePath, new PluginManifest
        { Id = LocalCtcVocabulary.PluginId, Name = "CTC", Version = "1.0", AssemblyName = "ctc.dll", PluginClass = "CTC" }, null);
        var list = new PluginManagementController(_root,
            [new(LocalCtcVocabulary.PluginId, () => runtime.Enabled, () => runtime.Busy, () => runtime.Error, runtime.SetEnabledAsync)],
            () => true, () => Task.FromResult<IReadOnlyList<InstalledPluginPackage>>([package]));
        await list.RefreshAsync();
        Assert.NotNull(await list.SetEnabledAsync(packagePath, true));
        Assert.NotNull(Assert.Single(list.Snapshot()).Error);
        fail = false;
        Assert.Null(await list.SetEnabledAsync(packagePath, true));
        Assert.True(Assert.Single(list.Snapshot()).Enabled);
        Assert.Null(Assert.Single(list.Snapshot()).Error);
        Assert.Null(await list.SetEnabledAsync(packagePath, false));
        Assert.False(runtime.Enabled);
        Assert.False(new VocabularyHostServices(_root).GetSetting<bool>("Enabled"));
    }
}
