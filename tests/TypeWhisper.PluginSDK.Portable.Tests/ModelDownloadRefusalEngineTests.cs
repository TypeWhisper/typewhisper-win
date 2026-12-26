using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Device = TypeWhisper.PluginSDK.Models.TranscriptionAccelerationPreference;

/// <summary>A local engine while the organization refuses downloads. The worker process is simulated.</summary>
public sealed class ModelDownloadRefusalEngineTests
{
    private const string Parakeet = "com.typewhisper.sherpa-onnx";
    private const string Whisper = "com.typewhisper.whisper-cpp";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private readonly Mock<ITranscriptionEnginePlugin> _inner = new();
    private readonly List<FakeTranscriptionWorker> _workers = [];
    private Device _chosen = Device.Auto;
    private long? _rule;

    private IsolatedTranscriptionEngine Engine(string plugin = Whisper, Action<FakeTranscriptionWorker>? configure = null)
    {
        _inner.SetupGet(e => e.PluginId).Returns(plugin);
        _inner.SetupGet(e => e.SelectedModelId).Returns("small");
        _inner.SetupGet(e => e.AccelerationPreference).Returns(() => _chosen);
        _inner.SetupGet(e => e.SupportedAccelerationBackends).Returns([TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda]);
        return new(_inner.Object, (device, _) =>
        {
            var worker = new FakeTranscriptionWorker(device);
            configure?.Invoke(worker);
            _workers.Add(worker);
            return Task.FromResult<ITranscriptionWorkerConnection>(worker);
        }, (_, _) => { }, modelDownloadRefusal: () => DownloadRule.Refusal(_rule));
    }

    private static Task<PluginTranscriptionResult> Transcribe(IsolatedTranscriptionEngine engine) =>
        engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);

    // Parakeet downloads its own files for Vulkan and CUDA, whisper.cpp only for CUDA. The saved choice is never changed.
    [Theory]
    [InlineData(Parakeet, Device.AmdVulkan, Device.Auto)]
    [InlineData(Parakeet, Device.NvidiaCuda, Device.Auto)]
    [InlineData(Parakeet, Device.Cpu, Device.Cpu)]
    [InlineData(Whisper, Device.NvidiaCuda, Device.Auto)]
    [InlineData(Whisper, Device.AmdVulkan, Device.AmdVulkan)]
    [InlineData(Whisper, Device.AmdRocm, Device.AmdRocm)]
    [InlineData(Whisper, Device.Cpu, Device.Cpu)]
    public async Task ADeviceThatDownloadsFilesRunsAsAutomaticUntilDownloadsAreAllowedAgain(string plugin, Device chosen, Device refused)
    {
        _chosen = chosen;
        await using var engine = Engine(plugin);
        foreach (long? value in new long?[] { 0, DownloadRule.Invalid, null, 1 })
        {
            _rule = value;
            await Transcribe(engine);
            Assert.Equal(value is null or 1 ? chosen : refused, _workers[^1].Acceleration);
            Assert.True(_workers[^1].IsAlive);
            Assert.All(_workers[^1].Requests.TakeLast(1), request => Assert.Equal(DownloadRule.Refusal(value), request.ModelDownloadRefusal));
            Assert.Equal(chosen, engine.AccelerationPreference);
        }
        _inner.Verify(e => e.SetAccelerationPreference(It.IsAny<Device>()), Times.Never);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(DownloadRule.Invalid)]
    public async Task TheStatusSaysWhyTheChosenGraphicsCardIsNotUsed(long value)
    {
        _chosen = Device.NvidiaCuda;
        _rule = value;
        await using var engine = Engine();
        Assert.Null(engine.DownloadRefusalNote);
        await Transcribe(engine);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, engine.AccelerationStatus.ActiveBackend);
        Assert.EndsWith(DownloadRule.Refusal(value)!, engine.DownloadRefusalNote);
        Assert.StartsWith(engine.DownloadRefusalNote!, engine.ReportedAccelerationStatus!.Detail);
        // Without the refusal, and for a device the user left to TypeWhisper, there is nothing to explain.
        _rule = null;
        Assert.Null(engine.DownloadRefusalNote);
        (_rule, _chosen) = (value, Device.Auto);
        Assert.Null(engine.DownloadRefusalNote);
        Assert.Null(engine.AccelerationStatus.Detail);
    }

    [Fact]
    public async Task InstalledGraphicsCardFilesKeepWorkingWithoutANote()
    {
        _chosen = Device.NvidiaCuda;
        _rule = 0;
        await using var engine = Engine(configure: worker => worker.Backend = TranscriptionAccelerationBackend.NvidiaCuda);
        await Transcribe(engine);
        Assert.Equal(TranscriptionAccelerationBackend.NvidiaCuda, engine.AccelerationStatus.ActiveBackend);
        Assert.Null(engine.AccelerationStatus.Detail);
    }

    [Fact]
    public async Task ARunningLoadStartsAgainWithoutItsDownloadAndTheRequestGoesOn()
    {
        _chosen = Device.NvidiaCuda;
        await using var engine = Engine(configure: worker => worker.DownloadsOnLoad = worker.Acceleration == Device.NvidiaCuda);
        var transcription = Transcribe(engine);
        await _workers[0].Loading.Task.WaitAsync(Limit);
        engine.StopRefusedDownload();
        // Nothing is refused yet, so the download goes on.
        Assert.False(_workers[0].LoadToken.IsCancellationRequested);
        _rule = 0;
        engine.StopRefusedDownload();
        Assert.Equal("text", (await transcription.WaitAsync(Limit)).Text);
        Assert.True(_workers[0].LoadCanceled);
        Assert.False(_workers[0].IsAlive);
        Assert.Equal(Device.Auto, _workers[1].Acceleration);
        Assert.Equal(["load", "transcribe"], _workers[1].Requests.Select(request => request.Command));
        Assert.False(engine.UsesCpuFallback);
    }

    [Fact]
    public async Task ACallerThatCancelsAStoppedDownloadStaysCanceled()
    {
        _chosen = Device.NvidiaCuda;
        await using var engine = Engine(configure: worker => worker.DownloadsOnLoad = true);
        using var cancellation = new CancellationTokenSource();
        var load = engine.LoadModelAsync("small", cancellation.Token);
        await _workers[0].Loading.Task.WaitAsync(Limit);
        cancellation.Cancel();
        _rule = 0;
        engine.StopRefusedDownload();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load.WaitAsync(Limit));
        Assert.Single(_workers);
    }

    [Fact]
    public async Task ARunningTranscriptionIsNotStopped()
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = Engine(configure: worker => worker.Answer = answer.Task);
        var transcription = Transcribe(engine);
        await ManualTimeProvider.WaitUntilAsync(() => _workers is [{ Requests: [_, { Command: "transcribe" }] }]);
        _rule = 0;
        engine.StopRefusedDownload();
        answer.SetResult();
        Assert.Equal("text", (await transcription.WaitAsync(Limit)).Text);
        Assert.Single(_workers);
    }

    // The CPU fallback after crashes would need files that cannot be downloaded: the error names the organization, and
    // the next request tries the graphics card again instead of failing until the app restarts.
    [Fact]
    public async Task ACpuFallbackWithoutFilesIsNotKept()
    {
        (_chosen, _rule) = (Device.AmdVulkan, 0);
        var crash = true;
        await using var engine = Engine(Parakeet, worker =>
        {
            worker.Backend = worker.Acceleration == Device.Cpu ? TranscriptionAccelerationBackend.Cpu : TranscriptionAccelerationBackend.AmdVulkan;
            worker.LoadError = worker.Acceleration == Device.Cpu ? TranscriptionWorkerProtocol.ToError(new ManagedPolicyDeniedException("model-download", DownloadRule.Off)) : null;
            worker.Crashes = crash && worker.Acceleration != Device.Cpu;
        });
        var refused = await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => Transcribe(engine));
        Assert.Equal(("model-download", DownloadRule.Off), (refused.PolicyKey, refused.Message));
        Assert.Equal([Device.Auto, Device.Auto, Device.Cpu], _workers.Select(worker => worker.Acceleration));
        Assert.False(engine.UsesCpuFallback);
        crash = false;
        Assert.Equal("text", (await Transcribe(engine)).Text);
        Assert.Equal(Device.Auto, _workers[^1].Acceleration);
    }
}
