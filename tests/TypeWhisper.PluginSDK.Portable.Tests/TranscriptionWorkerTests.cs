using System.Diagnostics;
using System.Text.Json;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.PortableFixture;

// Starts real worker processes. The fixture engine crashes, hangs or fails when asked through the language.
public sealed class TranscriptionWorkerTests : IAsyncLifetime
{
    private const string PluginId = "test.typewhisper.worker";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "transcription-worker-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _notices = [];
    private readonly List<string> _logs = [];
    // The test worker accepts packages only where the app's worker would: bundled\<id> or store\packages\<guid>.
    private string PackageDirectory => Path.Join(_root, "bundled", PluginId);
    private string DataDirectory => Path.Combine(_root, "data");
    private LoggingHost _host = null!;
    private WorkerProbePlugin _inner = null!;
    private IsolatedTranscriptionEngine _engine = null!;

    private static string WorkerPath => Path.Combine(AppContext.BaseDirectory,
        "TypeWhisper.TranscriptionWorker.TestHost" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    public async Task InitializeAsync()
    {
        // Tests of this class run one at a time, and only they start the test worker.
        Environment.SetEnvironmentVariable("TYPEWHISPER_TEST_WORKER_ROOT", _root);
        WritePackage(PackageDirectory, typeof(WorkerProbePlugin));
        _host = new(DataDirectory, _logs);
        _inner = new WorkerProbePlugin();
        await _inner.ActivateAsync(_host);
        _inner.SelectModel("small");
        _engine = Isolation().TryIsolate(_inner, PackageDirectory, _host)
            ?? throw new InvalidOperationException("The fixture engine was not isolated.");
        _engine.Notice += message => { lock (_notices) _notices.Add(message); };
    }

    public async Task DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static TranscriptionIsolation Isolation() =>
        new(WorkerPath, [TranscriptionWorkerServer.Argument], new HashSet<string> { PluginId }, new Version(1, 1, 5));

    // Short enough for tests, long enough that a loaded machine does not miss ten beats in a row.
    private static readonly TimeSpan InactivityWindow = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task NativeHangWithWorkingHeartbeatExpiresWithoutRetryOrCpuFallback()
    {
        var isolation = new TranscriptionIsolation(WorkerPath, [TranscriptionWorkerServer.Argument], new HashSet<string> { PluginId }, new Version(1, 1, 5))
        { HeartbeatInterval = TimeSpan.FromMilliseconds(100), RequestTimeout = TimeSpan.FromSeconds(2) };
        await using var engine = isolation.TryIsolate(_inner, PackageDirectory, _host)!;
        await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var firstId = engine.WorkerProcessId;
        using var process = Process.GetProcessById(firstId!.Value);
        var elapsed = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TranscriptionWorkerRequestTimeoutException>(() =>
            engine.TranscribePcmAsync(new float[] { 0 }, "hang-hard", false, default));
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(15));
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(engine.WorkerProcessId);
        Assert.False(engine.UsesCpuFallback);
        Assert.Single(_logs, line => line.Contains("exceeded the transcribe deadline"));
        await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        Assert.NotEqual(firstId, engine.WorkerProcessId);
    }

    [Fact]
    public void DecodeBudgetScalesWithAudioAndHasIndependentLoadingAllowance()
    {
        var launch = new TranscriptionWorkerLaunch("unused", [], "package", "data", "assets", "model", new(1, 1, 6));
        var request = new TranscriptionWorkerMessage { Command = TranscriptionWorkerCommands.Transcribe, AudioFormat = TranscriptionWorkerAudioFormats.Pcm };
        Assert.Equal(TimeSpan.FromSeconds(120), launch.TimeoutFor(request, 0));
        Assert.Equal(TimeSpan.FromSeconds(720), launch.TimeoutFor(request, 60 * 16000 * 4));
        Assert.Equal(TimeSpan.FromSeconds(720), launch.TimeoutFor(request with { AudioFormat = TranscriptionWorkerAudioFormats.Wav }, 60 * 16000 * 2));
        Assert.Equal(TimeSpan.FromMinutes(10), launch.TimeoutFor(request with { Command = TranscriptionWorkerCommands.Load }, 0));
        Assert.Equal(Timeout.InfiniteTimeSpan, (launch with { RequestTimeout = Timeout.InfiniteTimeSpan }).TimeoutFor(request, 0));
    }

    [Theory]
    [InlineData(TranscriptionWorkerAudioFormats.Pcm, 230400000, 10)] // One hour of float32 audio.
    [InlineData(TranscriptionWorkerAudioFormats.Wav, 230400000, 20)] // Two hours of PCM16 audio.
    public void LargeAudioBudgetsDoNotOverflowBeforeConversion(string format, int payloadBytes, int budgetHours)
    {
        var launch = new TranscriptionWorkerLaunch("unused", [], "package", "data", "assets", "model", new(1, 1, 6));
        var request = new TranscriptionWorkerMessage { Command = TranscriptionWorkerCommands.Transcribe, AudioFormat = format };
        Assert.Equal(TimeSpan.FromHours(budgetHours) + TimeSpan.FromMinutes(2), launch.TimeoutFor(request, payloadBytes));
        Assert.True(launch.TimeoutFor(request, int.MaxValue) > launch.TimeoutFor(request, payloadBytes));
    }

    private IsolatedTranscriptionEngine WatchedEngine()
    {
        var isolation = new TranscriptionIsolation(WorkerPath, [TranscriptionWorkerServer.Argument], new HashSet<string> { PluginId }, new Version(1, 1, 5))
            { HeartbeatInterval = TimeSpan.FromMilliseconds(200), RequestInactivityTimeout = InactivityWindow };
        var engine = isolation.TryIsolate(_inner, PackageDirectory, _host)!;
        engine.Notice += message => { lock (_notices) _notices.Add(message); };
        return engine;
    }

    private static void WritePackage(string folder, Type type)
    {
        Directory.CreateDirectory(folder);
        File.Copy(type.Assembly.Location, Path.Combine(folder, "fixture.dll"), overwrite: true);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new PluginManifest
        {
            Id = PluginId, Name = "Worker fixture", Version = "1.0.0", IsLocal = true, AssemblyName = "fixture.dll", PluginClass = type.FullName!
        }));
    }

    private static Dictionary<string, string> Fields(PluginTranscriptionResult result) => result.Text.Split(';')
        .Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => part[1]);

    [Fact]
    public async Task TranscribesInAWorkerProcessWithTheHostSelectionAndTimings()
    {
        var result = await _engine.TranscribePcmAsync(new float[] { 0, 0.5f, 0.25f }, "en", false, default);
        var fields = Fields(result);
        Assert.NotEqual(Environment.ProcessId.ToString(), fields["pid"]);
        Assert.Equal(_engine.WorkerProcessId.ToString(), fields["pid"]);
        Assert.Equal("small", fields["model"]);
        Assert.Equal("small", fields["selected"]);
        Assert.Equal("3", fields["length"]);
        Assert.Equal("0.25", fields["detail"]);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Equal(new VocabularyTokenTiming("probe", 0.25, 0.5), Assert.Single(result.TokenTimings));
        Assert.Equal(new PluginTranscriptionSegment("probe", 0, 1) { NoSpeechProbability = 0.25f }, Assert.Single(result.Segments));

        var wav = await _engine.TranscribeWithLanguageHintsAsync([1, 2, 3, 4], ["de", "en"], false, "terms", default);
        Assert.Equal("4", Fields(wav)["length"]);
        Assert.Equal("terms", Fields(wav)["detail"]);
        Assert.Contains(_logs, line => line == "activated in " + fields["pid"]);
        Assert.Contains(_logs, line => line == "loaded small in " + fields["pid"]);
    }

    [Fact]
    public async Task DictionaryTermsReachThePcmEngineInTheWorkerProcess()
    {
        var result = await LanguageHintTranscription.DecodeAsync(_engine, new float[] { 0, 0.5f },
            () => throw new InvalidOperationException("Must not encode PCM"), "de", [], false, default, ["TypeWhisper", "Grüße, Marco"]);
        var fields = Fields(result);
        Assert.Equal(_engine.WorkerProcessId.ToString(), fields["pid"]);
        Assert.Equal("2", fields["length"]);
        Assert.Equal("TypeWhisper, Grüße, Marco", fields["prompt"]);

        var withoutTerms = await LanguageHintTranscription.DecodeAsync(_engine, new float[] { 0 },
            () => throw new InvalidOperationException("Must not encode PCM"), "de", [], false, default);
        Assert.Equal("", Fields(withoutTerms)["prompt"]);
    }

    [Fact]
    public async Task SeveralLanguagesReachThePcmEngineInTheWorkerProcess()
    {
        Assert.True(_engine.SupportsPcmLanguageHints);
        var result = await LanguageHintTranscription.DecodeAsync(_engine, new float[] { 0, 0.5f },
            () => throw new InvalidOperationException("Must not encode PCM"), null, ["de", "en", "fr"], false, default, ["TypeWhisper"]);
        var fields = Fields(result);
        Assert.Equal(_engine.WorkerProcessId.ToString(), fields["pid"]);
        Assert.Equal("de+en+fr", result.DetectedLanguage);
        Assert.Equal("2", fields["length"]);
        Assert.Equal("TypeWhisper", fields["prompt"]);
    }

    [Fact]
    public async Task TheDictationPurposeReachesTheEngineInTheWorkerProcess()
    {
        Assert.Equal("Verbatim", Fields(await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default))["purpose"]);
        using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation))
        {
            Assert.Equal("Dictation", Fields(await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default))["purpose"]);
            Assert.Equal("Dictation", Fields(await _engine.TranscribeAsync([1, 2], null, false, null, default))["purpose"]);
        }
        // The worker restores the default for the next request.
        Assert.Equal("Verbatim", Fields(await _engine.TranscribeWithLanguageHintsAsync([1, 2], ["de"], false, null, default))["purpose"]);
    }

    [Fact]
    public async Task ModelChangesInTheHostReachTheRunningWorker()
    {
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = _engine.WorkerProcessId;
        await _engine.SelectModelAsync("large", default);
        Assert.Equal(1, _host.GetSetting<int>("asyncSelectCalls"));
        var fields = Fields(await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Equal(worker.ToString(), fields["pid"]);
        Assert.Equal("large", fields["model"]);
        Assert.Equal("large", _inner.SelectedModelId);
        // The worker also selects through the asynchronous member.
        Assert.Equal("1", fields["asyncSelects"]);
    }

    [Fact]
    public async Task ACrashIsRetriedOnceInANewWorkerWithoutANotice()
    {
        var result = await _engine.TranscribePcmAsync(new float[] { 0 }, "crash-once", false, default);
        Assert.Equal(_engine.WorkerProcessId.ToString(), Fields(result)["pid"]);
        Assert.False(_engine.UsesCpuFallback);
        Assert.Empty(_notices);
        Assert.Contains(_logs, line => line.Contains("worker crashed (1 in a row", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(DataDirectory, "transcription-worker.log")));
    }

    [Fact]
    public async Task RepeatedCrashesOnTheGraphicsCardSwitchToTheCpu()
    {
        _engine.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
        var result = await _engine.TranscribePcmAsync(new float[] { 0 }, "crash-accelerated", false, default);
        Assert.Equal("Cpu", Fields(result)["accel"]);
        Assert.True(_engine.UsesCpuFallback);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, _engine.AccelerationStatus.ActiveBackend);
        Assert.Contains("switched it to the CPU", Assert.Single(_notices));
        // The fallback stays until the user chooses an acceleration again.
        Assert.Equal("Cpu", Fields(await _engine.TranscribePcmAsync(new float[] { 0 }, "crash-accelerated", false, default))["accel"]);
        _engine.SetAccelerationPreference(TranscriptionAccelerationPreference.Auto);
        Assert.False(_engine.UsesCpuFallback);
        Assert.Equal("Auto", Fields(await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default))["accel"]);
    }

    [Fact]
    public async Task CrashesOnTheCpuUnderAutoDoNotClaimAGraphicsCardFallback()
    {
        _host.SetSetting("NoGpu", true);
        await _engine.LoadModelAsync("small", default);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, _engine.AccelerationStatus.ActiveBackend);
        await Assert.ThrowsAsync<TranscriptionWorkerFaultedException>(() => _engine.TranscribePcmAsync(new float[] { 0 }, "crash", false, default));
        Assert.False(_engine.UsesCpuFallback);
        Assert.Contains("paused", Assert.Single(_notices));
    }

    [Fact]
    public async Task RepeatedCrashesPauseTheEngineUntilAModelIsLoadedAgain()
    {
        _engine.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await Assert.ThrowsAsync<TranscriptionWorkerFaultedException>(() => _engine.TranscribePcmAsync(new float[] { 0 }, "crash", false, default));
        Assert.Contains("paused", Assert.Single(_notices));
        Assert.Null(_engine.WorkerProcessId);
        var timer = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TranscriptionWorkerFaultedException>(() => _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1), "A paused engine must not start a worker.");
        Assert.Null(_engine.WorkerProcessId);
        await _engine.LoadModelAsync("small", default);
        Assert.Equal("small", Fields(await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default))["model"]);
    }

    [Fact]
    public async Task EngineErrorsKeepTheirKindAndTheWorker()
    {
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = _engine.WorkerProcessId;
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => _engine.TranscribePcmAsync(new float[] { 0 }, "throw", false, default));
        Assert.Equal("Fixture engine rejected the request.", error.Message);
        Assert.Equal(worker, _engine.WorkerProcessId);
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task AFileBlockedByAppControlIsExplainedAndLogged()
    {
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = _engine.WorkerProcessId;
        var error = await Assert.ThrowsAsync<AppControlBlockedException>(() => _engine.TranscribePcmAsync(new float[] { 0 }, "app-control", false, default));
        Assert.Equal(AppControlBlock.Message, error.Message);
        Assert.DoesNotContain("Reinstall", error.Message);
        Assert.Equal(worker, _engine.WorkerProcessId);
        Assert.Empty(_notices);
        lock (_logs) Assert.Single(_logs, line => line.Contains("App Control blocked a native file") && line.Contains("fixture-native.dll"));
    }

    [Fact]
    public async Task ThePluginStillLoadsAssembliesAfterACollectionInTheWorker()
    {
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = _engine.WorkerProcessId;
        await _engine.TranscribePcmAsync(new float[] { 0 }, "collect", false, default);
        Assert.Equal(worker, _engine.WorkerProcessId);
    }

    [Fact]
    public async Task CancellationReachesADecodeThatHonorsIt()
    {
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = _engine.WorkerProcessId;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.TranscribePcmAsync(new float[] { 0 }, "hang", false, cancellation.Token));
        Assert.Equal(worker, _engine.WorkerProcessId);
    }

    [Fact]
    public async Task CancellationEndsADecodeThatIgnoresItWithoutCountingACrash()
    {
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = Process.GetProcessById(_engine.WorkerProcessId!.Value);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var timer = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.TranscribePcmAsync(new float[] { 0 }, "hang-hard", false, cancellation.Token));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10));
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Empty(_notices);
        Assert.DoesNotContain(_logs, line => line.Contains("worker crashed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWorkerThatStopsBeatingIsEndedAfterTheInactivityWindowAndTheRequestRetried()
    {
        await using var engine = WatchedEngine();
        await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var frozen = Process.GetProcessById(engine.WorkerProcessId!.Value);
        var timer = Stopwatch.StartNew();
        var result = await engine.TranscribePcmAsync(new float[] { 0 }, "freeze-once", false, default);
        Assert.True(timer.Elapsed >= InactivityWindow - TimeSpan.FromMilliseconds(50), "The worker was ended before the window had passed.");
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), "Ending the frozen worker took too long.");
        Assert.Equal(engine.WorkerProcessId.ToString(), Fields(result)["pid"]);
        Assert.NotEqual(frozen.Id, engine.WorkerProcessId);
        await frozen.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(_logs, line => line.Contains("did not answer the transcribe request", StringComparison.Ordinal));
        Assert.Contains(_logs, line => line.Contains("worker stopped answering (1 in a row", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs, line => line.Contains("worker crashed", StringComparison.Ordinal));
        Assert.False(engine.UsesCpuFallback);
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task ASlowRequestThatKeepsBeatingIsNotEnded()
    {
        await using var engine = WatchedEngine();
        await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = engine.WorkerProcessId;
        Assert.True(WorkerProbePlugin.SlowDecode > InactivityWindow, "The slow decode must outlast the window to prove anything.");
        var result = await engine.TranscribePcmAsync(new float[] { 0 }, "slow", false, default);
        Assert.Equal(worker.ToString(), Fields(result)["pid"]);
        Assert.DoesNotContain(_logs, line => line.Contains("did not answer", StringComparison.Ordinal) || line.Contains("stopped answering", StringComparison.Ordinal));
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task DisposingDuringAHungRequestEndsTheWorkerWithinTheCancellationGrace()
    {
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var worker = Process.GetProcessById(_engine.WorkerProcessId!.Value);
        // The request ignores cancellation and keeps beating, so only the stop can end it.
        var hung = _engine.TranscribePcmAsync(new float[] { 0 }, "hang-hard", false, default);
        await Task.Delay(300);
        var timer = Stopwatch.StartNew();
        await _engine.DisposeAsync();
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), "Disposing waited behind the hung request.");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => hung);
        Assert.Contains("was stopped", error.Message);
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(_engine.WorkerProcessId);
        Assert.DoesNotContain(_logs, line => line.Contains("worker crashed", StringComparison.Ordinal) || line.Contains("stopped answering", StringComparison.Ordinal));
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task ACrashWhileLoadingIsReportedWithoutEndingTheHost()
    {
        _host.SetSetting("CrashOnLoad", true);
        _engine.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await Assert.ThrowsAsync<TranscriptionWorkerFaultedException>(() => _engine.LoadModelAsync("small", default));
        _host.SetSetting("CrashOnLoad", false);
        await _engine.LoadModelAsync("small", default);
    }

    [Fact]
    public async Task UnloadAndDisposeEndTheWorker()
    {
        await _engine.LoadModelAsync("large", default);
        var first = Process.GetProcessById(_engine.WorkerProcessId!.Value);
        await _engine.UnloadModelAsync();
        await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(_engine.WorkerProcessId);
        await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        var second = Process.GetProcessById(_engine.WorkerProcessId!.Value);
        await _engine.DisposeAsync();
        await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AnIdleWorkerEndsAndTheNextRequestLoadsTheModelAgain()
    {
        var time = new ManualTimeProvider();
        var isolation = new TranscriptionIsolation(WorkerPath, [TranscriptionWorkerServer.Argument], new HashSet<string> { PluginId }, new Version(1, 1, 5))
            { IdleUnloadPolicy = new(60, time) };
        await using var engine = isolation.TryIsolate(_inner, PackageDirectory, _host)!;
        var first = Fields(await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default))["pid"];
        var worker = Process.GetProcessById(engine.WorkerProcessId!.Value);
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.NotNull(engine.WorkerProcessId);
        time.Advance(TimeSpan.FromSeconds(1));
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await ManualTimeProvider.WaitUntilAsync(() => engine.WorkerProcessId is null);
        var fields = Fields(await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.NotEqual(first, fields["pid"]);
        Assert.Equal("small", fields["model"]);
        Assert.Contains(_logs, line => line == "loaded small in " + fields["pid"]);
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task PreparingLoadsTheSelectedModelOnlyWhenNoWorkerRuns()
    {
        await _engine.PrepareAsync();
        var pid = _engine.WorkerProcessId!.Value;
        Assert.Contains(_logs, line => line == "loaded small in " + pid);
        await _engine.PrepareAsync();
        var fields = Fields(await _engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Equal(pid.ToString(), fields["pid"]);
        Assert.Single(_logs, line => line.StartsWith("loaded small in ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PluginActivationErrorsAreNotTreatedAsCrashes()
    {
        var broken = Path.Join(_root, "store", "packages", Guid.NewGuid().ToString("N"));
        WritePackage(broken, typeof(WorkerProbePlugin));
        File.Delete(Path.Combine(broken, "fixture.dll"));
        await using var engine = Isolation().TryIsolate(_inner, broken, _host)!;
        await Assert.ThrowsAnyAsync<Exception>(() => engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.DoesNotContain(_logs, line => line.Contains("worker crashed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARequestModelReachesTheWorkerWithoutBeingSavedAndTheSavedModelStaysProtected()
    {
        var bundles = Path.Join(_root, "bundles");
        WritePackage(Path.Join(bundles, PluginId), typeof(WorkerProbePlugin));
        using var http = new HttpClient();
        var store = new PortablePluginStore(Path.Join(_root, "store"), new Version(1, 1, 5), http);
        await store.InitializeAsync(bundles);
        var host = new LoggingHost(Path.Join(_root, "registry-data"), _logs);
        // Saved before the activation, so the saved model is selected but not loaded by this engine.
        host.SetSetting("selectedModel", "small");
        await using var registry = new PortablePluginRuntimeRegistry(store, new Version(1, 1, 5), _ => host) { TranscriptionIsolation = Isolation() };
        Assert.Null(await registry.SetEnabledAsync(PluginId, true));
        var selectionId = Assert.Single(registry.TranscriptionProviders).SelectionId;
        Assert.True(registry.SupportsModelOverride(selectionId));
        Task<string> Model() => registry.UseTranscriptionAsync(selectionId, async (engine, ct) =>
            Fields(await ((IPcmTranscriptionEnginePlugin)engine).TranscribePcmAsync(new float[] { 0 }, null, false, ct))["model"]);
        async Task<string?> RemovalBlock(string model) =>
            (await registry.GetModelStatesAsync(selectionId)).Single(state => state.ModelId == model).RemovalBlockedReason;

        var large = (await registry.GetModelStatesAsync(selectionId)).Single(state => state.ModelId == "large");
        await registry.OverrideModelAsync(large);
        Assert.Equal("large", await Model());
        Assert.Equal("small", host.GetSetting<string>("selectedModel"));
        Assert.Contains("request is using", await RemovalBlock("small"));
        Assert.Contains("request is using", await RemovalBlock("large"));
        await registry.ClearModelOverrideAsync(large);
        Assert.Equal("small", await Model());
        Assert.Equal("small", host.GetSetting<string>("selectedModel"));
        Assert.Equal(0, host.GetSetting<int>("asyncSelectCalls"));

        // A user selection during an override ends it, and the model saved before is no longer held back.
        await registry.OverrideModelAsync(large);
        await registry.SelectModelAsync(large);
        Assert.Equal("large", host.GetSetting<string>("selectedModel"));
        Assert.Null(await RemovalBlock("small"));
        Assert.Null(await RemovalBlock("large"));
    }

    [Fact]
    public async Task TheRegistryPresentsIsolatedEnginesAndEndsTheirWorkersOnRequestAndDisable()
    {
        var bundles = Path.Combine(_root, "bundles");
        WritePackage(Path.Combine(bundles, PluginId), typeof(WorkerProbePlugin));
        using var http = new HttpClient();
        var store = new PortablePluginStore(Path.Combine(_root, "store"), new Version(1, 1, 5), http);
        await store.InitializeAsync(bundles);
        var host = new LoggingHost(Path.Combine(_root, "registry-data"), _logs);
        await using var registry = new PortablePluginRuntimeRegistry(store, new Version(1, 1, 5), _ => host) { TranscriptionIsolation = Isolation() };
        Assert.Null(await registry.SetEnabledAsync(PluginId, true));
        var provider = Assert.Single(registry.TranscriptionProviders);
        Assert.True(provider.SupportsPcm);
        var model = (await registry.GetModelStatesAsync(provider.SelectionId)).Single(state => state.ModelId == "large");
        await registry.SelectModelAsync(model);
        Assert.Equal(1, host.GetSetting<int>("asyncSelectCalls"));
        Task<(int, PluginTranscriptionResult)> Transcribe() => registry.UseTranscriptionAsync(provider.SelectionId, async (engine, ct) =>
        {
            Assert.IsType<IsolatedTranscriptionEngine>(engine);
            var decoded = await LanguageHintTranscription.DecodeAsync(engine, new float[] { 0 }, () => [], null, [], false, ct);
            return (((IsolatedTranscriptionEngine)engine).WorkerProcessId!.Value, decoded);
        });
        var (pid, result) = await Transcribe();
        Assert.Equal("large", Fields(result)["model"]);
        var worker = Process.GetProcessById(pid);
        await registry.StopTranscriptionWorkersAsync(PluginId);
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        (pid, _) = await Transcribe();
        worker = Process.GetProcessById(pid);
        Assert.Null(await registry.SetEnabledAsync(PluginId, false));
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WorkerRefusesAPackageOutsideTheInstalledPluginFolders()
    {
        var elsewhere = Path.Join(_root, "elsewhere", PluginId);
        WritePackage(elsewhere, typeof(WorkerProbePlugin));
        await using var engine = Isolation().TryIsolate(_inner, elsewhere, _host)!;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Contains("installed plugin folders", error.Message);
        Assert.DoesNotContain(_logs, line => line.StartsWith("loaded ", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs, line => line.Contains("worker crashed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkerRefusesAPackageWhoseManifestNamesAnotherPlugin()
    {
        var other = Path.Join(_root, "store", "packages", Guid.NewGuid().ToString("N"));
        WritePackage(other, typeof(WorkerProbePlugin));
        var manifest = Path.Join(other, "manifest.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(PluginId, "test.typewhisper.other", StringComparison.Ordinal));
        await using var engine = Isolation().TryIsolate(_inner, other, _host)!;
        var error = await Assert.ThrowsAnyAsync<Exception>(() => engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Contains("expected plugin", error.Message);
        Assert.DoesNotContain(_logs, line => line.StartsWith("loaded ", StringComparison.Ordinal));
    }

    [Fact]
    public void WorkerArgumentsCarryThePluginId()
    {
        var arguments = new TranscriptionWorkerArguments("pipe", 1, "package", "data", "assets", "model", TranscriptionAccelerationPreference.Cpu,
            new(1, 1, 6)) { PluginId = PluginId };
        Assert.True(TranscriptionWorkerArguments.TryParse([TranscriptionWorkerServer.Argument, .. arguments.ToArguments()], out var parsed));
        Assert.Equal(PluginId, parsed.PluginId);
        var withoutId = arguments with { PluginId = "" };
        Assert.False(TranscriptionWorkerArguments.TryParse([TranscriptionWorkerServer.Argument, .. withoutId.ToArguments()], out _));
    }

    // The worker process never downloads for a device while the organization refuses it, and tells the plugin why.
    [Theory]
    [InlineData(0L)]
    [InlineData(DownloadRule.Invalid)]
    public async Task ARefusedDownloadNeverStartsInTheWorker(long value)
    {
        // Written by an older host or by hand: the name is the host's, so the file's value is ignored.
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(Path.Join(DataDirectory, "settings.json"), JsonSerializer.Serialize(new Dictionary<string, object>
            { ["selectedModel"] = "small", ["MissingFor"] = "NvidiaCuda", [PluginHostSettings.ModelDownloadRefusal] = "stored" }));
        long? rule = value;
        var isolation = new TranscriptionIsolation(WorkerPath, [TranscriptionWorkerServer.Argument], new HashSet<string> { PluginId }, new Version(1, 1, 5))
            { ModelDownloadRefusal = () => DownloadRule.Refusal(rule) };
        await using var engine = isolation.TryIsolate(_inner, PackageDirectory, _host)!;
        engine.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
        var fields = Fields(await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Equal("Auto", fields["accel"]);
        Assert.Equal(DownloadRule.Refusal(value), fields["refusal"]);

        // The CPU was chosen and misses its files: nothing else runs instead, and the reason is the organization's.
        _host.SetSetting("MissingFor", "Cpu");
        engine.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        var refused = await Assert.ThrowsAsync<TypeWhisper.Core.Models.ManagedPolicyDeniedException>(() => engine.LoadModelAsync("small", default));
        Assert.Equal(DownloadRule.Refusal(value), refused.Message);
        refused = await Assert.ThrowsAsync<TypeWhisper.Core.Models.ManagedPolicyDeniedException>(() =>
            engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Equal("model-download", refused.PolicyKey);
        lock (_logs) Assert.DoesNotContain(_logs, line => line.StartsWith("downloading", StringComparison.Ordinal));

        rule = 1;
        _host.SetSetting("MissingFor", "");
        await engine.UnloadModelAsync();
        fields = Fields(await engine.TranscribePcmAsync(new float[] { 0 }, null, false, default));
        Assert.Equal(("Cpu", ""), (fields["accel"], fields["refusal"]));
    }

    [Fact]
    public async Task AGraphicsCardIsSetUpBesideTheRunningWorkerAndStopsAndStartsWithThePolicy()
    {
        var bundles = Path.Combine(_root, "bundles");
        WritePackage(Path.Combine(bundles, PluginId), typeof(WorkerProbePlugin));
        using var http = new HttpClient();
        var store = new PortablePluginStore(Path.Combine(_root, "store"), new Version(1, 1, 5), http);
        await store.InitializeAsync(bundles);
        var host = new LoggingHost(Path.Combine(_root, "registry-data"), _logs);
        host.SetSetting("selectedModel", "small");
        long? rule = null;
        var isolation = new TranscriptionIsolation(WorkerPath, [TranscriptionWorkerServer.Argument], new HashSet<string> { PluginId }, new Version(1, 1, 5))
            { ModelDownloadRefusal = () => DownloadRule.Refusal(rule) };
        await using var registry = new PortablePluginRuntimeRegistry(store, new Version(1, 1, 5), _ => host, null, () => DownloadRule.Policy(rule))
            { TranscriptionIsolation = isolation };
        Assert.Null(await registry.SetEnabledAsync(PluginId, true));
        host.SetSetting("MissingFor", "NvidiaCuda");
        host.SetSetting("NoGpu", true);
        Task<Dictionary<string, string>> Transcribe() => registry.UseTranscriptionAsync(Assert.Single(registry.TranscriptionProviders).SelectionId, async (engine, ct) =>
        {
            engine.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
            return Fields(await ((IPcmTranscriptionEnginePlugin)engine).TranscribePcmAsync(new float[] { 0 }, null, false, ct));
        });
        var limit = TimeSpan.FromSeconds(30);
        var first = await Transcribe().WaitAsync(limit);
        Assert.Equal("Auto", first["accel"]);
        await ManualTimeProvider.WaitUntilAsync(() => { lock (_logs) return _logs.Contains("downloading for NvidiaCuda"); });
        Assert.Equal("In use: CPU · TypeWhisper is setting up the graphics card in the background.", registry.DeviceInsteadOfChosen(PluginId));
        // The download never ends, and dictations do not notice.
        var second = await Transcribe().WaitAsync(limit);
        Assert.Equal((first["pid"], "Auto"), (second["pid"], second["accel"]));

        rule = 0;
        await registry.ReapplyPolicyAsync();
        await ManualTimeProvider.WaitUntilAsync(() => registry.DeviceInsteadOfChosen(PluginId)?.EndsWith(DownloadRule.Off, StringComparison.Ordinal) == true);
        Assert.Equal(first["pid"], (await Transcribe().WaitAsync(limit))["pid"]);

        rule = null;
        host.SetSetting("MissingFor", "");
        // Nothing else happens meanwhile: a page that shows the device only hears of the takeover from the registry.
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registry.Changed += () => { if (registry.IsolatedAccelerationStatus(PluginId)?.ActiveBackend == TranscriptionAccelerationBackend.NvidiaCuda) told.TrySetResult(); };
        await registry.ReapplyPolicyAsync();
        await told.Task.WaitAsync(limit);
        Assert.Null(registry.DeviceInsteadOfChosen(PluginId));
        var last = await Transcribe().WaitAsync(limit);
        Assert.Equal("NvidiaCuda", last["accel"]);
        Assert.NotEqual(first["pid"], last["pid"]);
    }

    // The unload of a refused plugin waits for the registry. Until then its engine sets up no graphics card.
    [Fact]
    public async Task APluginThePolicyRefusesSetsUpNoGraphicsCardWhileItWaitsToBeUnloaded()
    {
        var bundles = Path.Combine(_root, "bundles");
        WritePackage(Path.Combine(bundles, PluginId), typeof(WorkerProbePlugin));
        using var http = new HttpClient();
        var store = new PortablePluginStore(Path.Combine(_root, "store"), new Version(1, 1, 5), http);
        await store.InitializeAsync(bundles);
        var host = new LoggingHost(Path.Combine(_root, "registry-data"), _logs);
        host.SetSetting("selectedModel", "small");
        host.SetSetting("MissingFor", "NvidiaCuda");
        host.SetSetting("NoGpu", true);
        long? rule = 0;
        var packageRefused = false;
        var isolation = new TranscriptionIsolation(WorkerPath, [TranscriptionWorkerServer.Argument], new HashSet<string> { PluginId }, new Version(1, 1, 5))
            { ModelDownloadRefusal = () => DownloadRule.Refusal(rule) };
        await using var registry = new PortablePluginRuntimeRegistry(store, new Version(1, 1, 5), _ => host, null, () => packageRefused
            ? DownloadRule.Policy(rule) with { AllowedPlugins = new HashSet<string>() } : DownloadRule.Policy(rule)) { TranscriptionIsolation = isolation };
        Assert.Null(await registry.SetEnabledAsync(PluginId, true));
        var limit = TimeSpan.FromSeconds(30);
        var selection = Assert.Single(registry.TranscriptionProviders).SelectionId;
        await registry.UseTranscriptionAsync(selection, (engine, ct) =>
        {
            engine.SetAccelerationPreference(TranscriptionAccelerationPreference.NvidiaCuda);
            return ((IPcmTranscriptionEnginePlugin)engine).TranscribePcmAsync(new float[] { 0 }, null, false, ct);
        }).WaitAsync(limit);

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = registry.UseTranscriptionAsync(selection, async (_, _) => { held.SetResult(); await release.Task; return 0; });
        await held.Task.WaitAsync(limit);
        (rule, packageRefused) = (null, true);
        var pass = registry.ReapplyPolicyAsync();
        try
        {
            // Longer than a worker takes to start and to begin its download.
            await Task.Delay(1500);
            Assert.False(pass.IsCompleted);
            lock (_logs) Assert.DoesNotContain("downloading for NvidiaCuda", _logs);
        }
        finally { release.SetResult(); }
        await pass.WaitAsync(limit);
        try { await request.WaitAsync(limit); } catch (Exception ex) when (ex is not TimeoutException) { }
        Assert.Empty(registry.TranscriptionProviders);
    }

    private sealed class LoggingHost(string directory, List<string> logs) : IPluginHostServices
    {
        private readonly VocabularyHostServices _inner = new(directory);
        public Task StoreSecretAsync(string key, string value) => _inner.StoreSecretAsync(key, value);
        public Task<string?> LoadSecretAsync(string key) => _inner.LoadSecretAsync(key);
        public Task DeleteSecretAsync(string key) => _inner.DeleteSecretAsync(key);
        public T? GetSetting<T>(string key) => _inner.GetSetting<T>(key);
        public void SetSetting<T>(string key, T value) => _inner.SetSetting(key, value);
        public string PluginDataDirectory => _inner.PluginDataDirectory;
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus => _inner.EventBus;
        public IReadOnlyList<string> AvailableProfileNames => [];
        public void Log(PluginLogLevel level, string message) { lock (logs) logs.Add(message); }
        public void NotifyCapabilitiesChanged() { }
        public IPluginLocalization Localization => _inner.Localization;
    }
}
