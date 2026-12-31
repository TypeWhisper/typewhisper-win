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
    // A dictation keeps it that way once downloads are allowed again; ChosenGraphicsCardTests covers the change of device.
    [Theory]
    [InlineData(Parakeet, Device.AmdVulkan, Device.Auto)]
    [InlineData(Parakeet, Device.NvidiaCuda, Device.Auto)]
    [InlineData(Parakeet, Device.Cpu, Device.Cpu)]
    [InlineData(Whisper, Device.NvidiaCuda, Device.Auto)]
    [InlineData(Whisper, Device.AmdVulkan, Device.AmdVulkan)]
    [InlineData(Whisper, Device.AmdRocm, Device.AmdRocm)]
    [InlineData(Whisper, Device.Cpu, Device.Cpu)]
    public async Task ADictationNeverRunsADeviceThatWouldDownloadFiles(string plugin, Device chosen, Device refused)
    {
        _chosen = chosen;
        await using var engine = Engine(plugin);
        foreach (long? value in new long?[] { 0, DownloadRule.Invalid, null, 1 })
        {
            _rule = value;
            await Transcribe(engine);
            var worker = Assert.Single(_workers);
            Assert.Equal(refused, worker.Acceleration);
            Assert.True(worker.IsAlive);
            // Without the organization's reason, the engine is still told to use what is there.
            Assert.Equal(DownloadRule.Refusal(value) ?? (chosen == refused ? null : "This model's files are missing. Download the model again."),
                worker.Requests[^1].ModelDownloadRefusal);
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
        Assert.Null(engine.DeviceNote);
        await Transcribe(engine);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, engine.AccelerationStatus.ActiveBackend);
        Assert.EndsWith(DownloadRule.Refusal(value)!, engine.DeviceNote);
        Assert.StartsWith(engine.DeviceNote!, engine.ReportedAccelerationStatus!.Detail);
        // Without the refusal the reason is another one, and a device the user left to TypeWhisper needs none.
        _rule = null;
        Assert.Equal("The graphics card could not be used. TypeWhisper tries again the next time it starts.", engine.DeviceNote);
        (_rule, _chosen) = (value, Device.Auto);
        Assert.Null(engine.DeviceNote);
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

    // An engine may fetch files for any device while it loads, also for one the host does not know to download.
    [Fact]
    public async Task ARunningLoadStartsAgainWithoutItsDownloadAndTheRequestGoesOn()
    {
        _chosen = Device.AmdVulkan;
        await using var engine = Engine(configure: worker => worker.DownloadsOnLoad = _workers.Count == 0);
        var transcription = Transcribe(engine);
        await _workers[0].Loading.Task.WaitAsync(Limit);
        engine.ApplyDownloadRule();
        // Nothing is refused yet, so the download goes on.
        Assert.False(_workers[0].LoadToken.IsCancellationRequested);
        _rule = 0;
        engine.ApplyDownloadRule();
        Assert.Equal("text", (await transcription.WaitAsync(Limit)).Text);
        Assert.True(_workers[0].LoadCanceled);
        Assert.False(_workers[0].IsAlive);
        Assert.Equal(["load", "transcribe"], _workers[1].Requests.Select(request => request.Command));
        Assert.All(_workers[1].Requests, request => Assert.Equal(DownloadRule.Off, request.ModelDownloadRefusal));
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
        engine.ApplyDownloadRule();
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
        engine.ApplyDownloadRule();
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
