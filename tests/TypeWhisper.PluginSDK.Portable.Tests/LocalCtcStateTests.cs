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
        Assert.NotEmpty(plugin.Invocations);
        Assert.Equal(1, loads);
        Assert.True(runtime.Loaded);
        Assert.False(runtime.Busy);
        Assert.Null(runtime.Error);
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private static Task<VocabularyOutcome> RescoreAsync(LocalCtcVocabulary runtime, bool waitForDownload = false, CancellationToken ct = default) =>
        runtime.RefineAsync(Guid.NewGuid(), "type whisper", new float[16000], [new("type whisper", 0.1, 0.8)],
            [new() { Id = "term", EntryType = TypeWhisper.Core.Models.DictionaryEntryType.Term, Original = "TypeWhisper" }], ct, waitForDownload);
    private static IVocabularyPluginLease Boosting()
    {
        var plugin = new Mock<IVocabularyRescorerPlugin>();
        plugin.SetupGet(item => item.IsReady).Returns(true);
        plugin.Setup(item => item.RescoreAsync(It.IsAny<VocabularyRescoreRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((VocabularyRescoreRequest request, CancellationToken _) =>
                new VocabularyRescoreResult(request.RecordingId, [new(0, 12, "TypeWhisper", 1)]));
        return Mock.Of<IVocabularyPluginLease>(lease => lease.Plugin == plugin.Object);
    }

    // Which load downloads: the one that runs since the start, one that the recording began, or one that only this
    // dictation needs.
    [Theory]
    [InlineData("start")]
    [InlineData("recording")]
    [InlineData("dictation")]
    public async Task ADictationDoesNotWaitForADownloadAndTheNextOneIsBoosted(string source)
    {
        var files = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, host =>
        {
            Interlocked.Increment(ref loads);
            host.Log(PluginLogLevel.Info, "Downloading NVIDIA dictionary boosting model…");
            return files.Task;
        });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        Task started = Task.CompletedTask;
        try
        {
            if (source == "start") started = runtime.LoadReleasedAsync();
            if (source == "recording") runtime.PrepareForDictation();
            for (var dictation = 0; dictation < 2; dictation++)
            {
                var outcome = await RescoreAsync(runtime).WaitAsync(Limit);
                Assert.Equal("type whisper", outcome.Text);
                Assert.Null(outcome.Error);
            }
            // The download goes on without the dictations that did not wait for it.
            Assert.False(runtime.Loaded);
            Assert.True(runtime.Enabled);
        }
        finally { files.TrySetResult(Boosting()); }
        await started.WaitAsync(Limit);
        await ManualTimeProvider.WaitUntilAsync(() => runtime.Loaded);
        Assert.Equal("TypeWhisper", (await RescoreAsync(runtime).WaitAsync(Limit)).Text);
        Assert.Equal(1, loads);
    }

    [Fact]
    public async Task ADictationThatAlreadyWaitsGoesOnOnceTheDownloadBegins()
    {
        IPluginHostServices? services = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new LocalCtcVocabulary(_root, host => { services = host; entered.SetResult(); return files.Task; });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        try
        {
            var dictation = RescoreAsync(runtime);
            await entered.Task.WaitAsync(Limit);
            // Nothing says that files are missing yet, so the dictation keeps waiting for its model.
            services!.Log(PluginLogLevel.Info, "Checking the files");
            await Assert.ThrowsAsync<TimeoutException>(() => dictation.WaitAsync(TimeSpan.FromMilliseconds(200)));
            services!.Log(PluginLogLevel.Info, "Downloading NVIDIA dictionary boosting model…");
            Assert.Equal("type whisper", (await dictation.WaitAsync(Limit)).Text);
        }
        finally { files.TrySetResult(Boosting()); }
    }

    [Fact]
    public async Task AFileWaitsForTheDownloadAndIsBoosted()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new LocalCtcVocabulary(_root, host =>
        {
            host.Log(PluginLogLevel.Info, "Downloading NVIDIA dictionary boosting model…");
            entered.SetResult();
            return files.Task;
        });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        Task<VocabularyOutcome> file;
        try
        {
            file = RescoreAsync(runtime, waitForDownload: true);
            await entered.Task.WaitAsync(Limit);
            Assert.False(file.IsCompleted);
        }
        finally { files.TrySetResult(Boosting()); }
        Assert.Equal("TypeWhisper", (await file.WaitAsync(Limit)).Text);
    }

    // A download that is over says nothing about the next load: a model released since then is loaded and waited for.
    [Fact]
    public async Task AnEarlierDownloadDoesNotSkipALaterLoad()
    {
        var time = new ManualTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loads = 0;
        await using var runtime = new LocalCtcVocabulary(_root, host =>
        {
            if (Interlocked.Increment(ref loads) > 1) { entered.SetResult(); return second.Task; }
            host.Log(PluginLogLevel.Info, "Downloading NVIDIA dictionary boosting model…");
            return Task.FromResult(Boosting());
        }, idlePolicy: new ModelIdleUnloadPolicy(60, time));
        Assert.Null(await runtime.SetEnabledAsync(true));
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.False(runtime.Loaded);
        Task<VocabularyOutcome> dictation;
        try
        {
            dictation = RescoreAsync(runtime);
            await entered.Task.WaitAsync(Limit);
            Assert.False(dictation.IsCompleted);
        }
        finally { second.TrySetResult(Boosting()); }
        Assert.Equal("TypeWhisper", (await dictation.WaitAsync(Limit)).Text);
    }

    // No internet: the text comes back with the reason, and one dictation does not try more often than before.
    [Fact]
    public async Task ADownloadThatFailsKeepsTheTextAndTheNextDictationTriesAgain()
    {
        var loads = 0;
        var offline = true;
        await using var runtime = new LocalCtcVocabulary(_root, _ =>
        {
            Interlocked.Increment(ref loads);
            return offline ? throw new IOException("offline") : Task.FromResult(Boosting());
        });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        var failed = await RescoreAsync(runtime).WaitAsync(Limit);
        Assert.Equal("type whisper", failed.Text);
        Assert.Equal("Vocabulary model load failed: IOException", failed.Error);
        Assert.Equal(1, loads);
        offline = false;
        Assert.Equal("TypeWhisper", (await RescoreAsync(runtime).WaitAsync(Limit)).Text);
    }

    [Fact]
    public async Task ACanceledDictationStopsWaitingAndLeavesTheLoadRunning()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var files = new TaskCompletionSource<IVocabularyPluginLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new LocalCtcVocabulary(_root, _ => { entered.SetResult(); return files.Task; });
        Assert.Null(await runtime.SetEnabledAsync(true, default, load: false));
        using var cancel = new CancellationTokenSource();
        try
        {
            var dictation = RescoreAsync(runtime, ct: cancel.Token);
            await entered.Task.WaitAsync(Limit);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dictation.WaitAsync(Limit));
        }
        finally { files.TrySetResult(Boosting()); }
        await ManualTimeProvider.WaitUntilAsync(() => runtime.Loaded);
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
