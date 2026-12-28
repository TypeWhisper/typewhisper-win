using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Backend = TypeWhisper.PluginSDK.Models.TranscriptionAccelerationBackend;
using Device = TypeWhisper.PluginSDK.Models.TranscriptionAccelerationPreference;

/// <summary>
/// A graphics card the user chose whose files are missing or that does not load. A dictation never downloads, never waits
/// for a download and arrives as long as the model's CPU files are there. The worker processes are simulated.
/// </summary>
public sealed class ChosenGraphicsCardTests
{
    private const string Parakeet = "com.typewhisper.sherpa-onnx", Whisper = "com.typewhisper.whisper-cpp";
    private const string NoConnection = "No connection could be made because the target machine actively refused it. (127.0.0.1:9)";
    private const string FilesNote = "The files for the graphics card could not be downloaded. TypeWhisper tries again the next time it starts.";
    private const string CardNote = "The graphics card could not be used. TypeWhisper tries again the next time it starts.";
    private const string SetupNote = "TypeWhisper is setting up the graphics card in the background.";
    private const string Missing = "This model's files are missing. Download the model again.";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private readonly Mock<ITranscriptionEnginePlugin> _inner = new();
    private readonly List<FakeTranscriptionWorker> _workers = [];
    private readonly List<string> _log = [];
    private Device _chosen = Device.AmdVulkan;
    private string _model = "parakeet-tdt-0.6b";
    private long? _rule;

    private IsolatedTranscriptionEngine Engine(Action<FakeTranscriptionWorker>? configure = null, string plugin = Parakeet)
    {
        _inner.SetupGet(e => e.PluginId).Returns(plugin);
        _inner.SetupGet(e => e.ProviderDisplayName).Returns("Engine");
        _inner.SetupGet(e => e.SelectedModelId).Returns(() => _model);
        _inner.SetupGet(e => e.AccelerationPreference).Returns(() => _chosen);
        _inner.SetupGet(e => e.SupportedAccelerationBackends).Returns([Backend.Cpu, Backend.AmdVulkan, Backend.NvidiaCuda]);
        return new(_inner.Object, (device, _) =>
        {
            var worker = new FakeTranscriptionWorker(device)
            {
                Backend = device switch { Device.AmdVulkan => Backend.AmdVulkan, Device.NvidiaCuda => Backend.NvidiaCuda, _ => Backend.Cpu }
            };
            configure?.Invoke(worker);
            lock (_workers) _workers.Add(worker);
            return Task.FromResult<ITranscriptionWorkerConnection>(worker);
        }, (_, text) => { lock (_log) _log.Add(text); }, modelDownloadRefusal: () => DownloadRule.Refusal(_rule));
    }

    private static Task<PluginTranscriptionResult> Transcribe(IsolatedTranscriptionEngine engine) =>
        engine.TranscribePcmAsync(new float[] { 0 }, null, false, default).WaitAsync(Limit);
    private static bool IsCard(FakeTranscriptionWorker worker) => worker.Acceleration is Device.AmdVulkan or Device.NvidiaCuda;
    private static void Offline(FakeTranscriptionWorker worker)
    { if (IsCard(worker)) worker.LoadError = TranscriptionWorkerProtocol.ToError(new HttpRequestException(NoConnection)); }
    private Device[] Started() { lock (_workers) return [.. _workers.Select(worker => worker.Acceleration)]; }
    private Task Until(Func<bool> condition) => ManualTimeProvider.WaitUntilAsync(condition);

    [Fact]
    public async Task TheEndOfARefusalAtRestSetsTheCardUpWhileDictationsGoOn()
    {
        _rule = 0;
        await using var engine = Engine(worker => worker.DownloadsOnLoad = IsCard(worker));
        var changes = 0;
        engine.DeviceChanged += () => Interlocked.Increment(ref changes);
        await engine.LoadModelAsync(_model, default);
        Assert.EndsWith(DownloadRule.Off, engine.DeviceNote);

        _rule = null;
        engine.ApplyDownloadRule();
        await Until(() => Started().Length == 2);
        await _workers[1].Loading.Task.WaitAsync(Limit);
        Assert.Equal([Device.Auto, Device.AmdVulkan], Started());
        // The download is allowed to take hours, and nothing tells the engine to leave it.
        Assert.Null(_workers[1].Requests[0].ModelDownloadRefusal);
        Assert.True(_workers[1].Requests[0].InBackground);
        for (var dictation = 0; dictation < 2; dictation++)
        {
            await engine.PrepareAsync().WaitAsync(Limit);
            Assert.Equal("text", (await Transcribe(engine)).Text);
        }
        Assert.Equal(["load", "transcribe", "transcribe"], _workers[0].Requests.Select(request => request.Command));
        Assert.Equal((Backend.Cpu, SetupNote), (engine.AccelerationStatus.ActiveBackend, engine.DeviceNote));
        var before = Volatile.Read(ref changes);

        _workers[1].Downloaded.SetResult();
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.AmdVulkan);
        Assert.Null(engine.DeviceNote);
        await Until(() => Volatile.Read(ref changes) > before);
        Assert.Equal("text", (await Transcribe(engine)).Text);
        Assert.Equal(["load", "transcribe"], _workers[1].Requests.Select(request => request.Command));
        Assert.Equal((false, true, 2), (_workers[0].IsAlive, _workers[1].IsAlive, Started().Length));
    }

    [Fact]
    public async Task TheEndOfARefusalDuringADictationWaitsWithTheChange()
    {
        _rule = 0;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = Engine(worker => { if (!IsCard(worker)) worker.Answer = answer.Task; });
        await engine.LoadModelAsync(_model, default);
        var dictation = engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        await Until(() => _workers[0].Requests.Count == 2);

        _rule = null;
        engine.ApplyDownloadRule();
        await Task.Delay(100);
        Assert.True(_workers[0].IsAlive);
        Assert.False(dictation.IsCompleted);
        answer.SetResult();
        Assert.Equal("text", (await dictation.WaitAsync(Limit)).Text);
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.AmdVulkan);
        Assert.Equal([Device.Auto, Device.AmdVulkan], Started());
    }

    // The card is ready while a dictation runs: that one finishes on the worker it started on.
    [Fact]
    public async Task TheCardTakesOverBetweenTwoRequestsOnly()
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = Engine(worker => { worker.DownloadsOnLoad = IsCard(worker); if (!IsCard(worker)) worker.Answer = answer.Task; });
        await engine.LoadModelAsync(_model, default);
        await Until(() => Started().Length == 2);
        var dictation = engine.TranscribePcmAsync(new float[] { 0 }, null, false, default);
        await Until(() => _workers[0].Requests.Count == 2);
        _workers[1].Downloaded.SetResult();
        await Until(() => _workers[1].State is not null);
        await Task.Delay(100);
        Assert.Equal((true, Backend.Cpu), (_workers[0].IsAlive, engine.AccelerationStatus.ActiveBackend));
        answer.SetResult();
        Assert.Equal("text", (await dictation.WaitAsync(Limit)).Text);
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.AmdVulkan);
        Assert.False(_workers[0].IsAlive);
    }

    // Deleted files, a download that was never finished, no internet; no organization involved.
    [Theory]
    [InlineData(Parakeet, Device.AmdVulkan)]
    [InlineData(Whisper, Device.NvidiaCuda)]
    public async Task WithoutInternetEveryDictationArrivesFromTheCpuAndNothingTriesAgainBeforeTheNextLoad(string plugin, Device chosen)
    {
        _chosen = chosen;
        await using var engine = Engine(Offline, plugin);
        await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
        await Until(() => engine.DeviceNote == FilesNote);
        for (var dictation = 0; dictation < 3; dictation++)
        {
            await engine.PrepareAsync().WaitAsync(Limit);
            Assert.Equal("text", (await Transcribe(engine)).Text);
        }
        Assert.Equal([Device.Auto, chosen], Started());
        Assert.False(_workers[1].IsAlive);
        Assert.Equal((Backend.Cpu, FilesNote), (engine.ReportedAccelerationStatus!.ActiveBackend, engine.ReportedAccelerationStatus.Detail));
        Assert.Equal("In use: CPU · " + FilesNote, engine.DeviceInsteadOfChosen);
        lock (_log) Assert.Contains(_log, text => text.Contains(NoConnection, StringComparison.Ordinal));

        await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
        await Until(() => Started().Length == 3 && engine.DeviceNote == FilesNote);
        Assert.Equal(chosen, Started()[^1]);
        Assert.Equal(chosen, engine.AccelerationPreference);
    }

    [Fact]
    public async Task AfterAnIdleReleaseADictationUsesTheFilesThatAreThere()
    {
        await using var engine = Engine();
        await engine.LoadModelAsync(_model, default);
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.AmdVulkan);
        // What the idle release leaves behind. The graphics card files are gone by now, which only Automatic survives.
        await _workers[1].DisposeAsync();
        Assert.Equal("text", (await Transcribe(engine)).Text);
        Assert.Equal([Device.Auto, Device.AmdVulkan, Device.Auto], Started());
        Assert.All(_workers[2].Requests, request => Assert.Equal(Missing, request.ModelDownloadRefusal));
        Assert.Equal(CardNote, engine.DeviceNote);
    }

    // The card comes with the engine or its files are there, but it does not load: no Vulkan, an old driver.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACardThatCannotLoadLeavesTheModelOnTheCpu(bool explicitLoad)
    {
        const string noVulkan = "No graphics card with Vulkan support was found. Update the graphics driver or choose CPU.";
        await using var engine = Engine(worker =>
        { if (IsCard(worker)) worker.LoadError = TranscriptionWorkerProtocol.ToError(new InvalidOperationException(noVulkan)); }, Whisper);
        if (explicitLoad) await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
        for (var dictation = 0; dictation < 2; dictation++) Assert.Equal("text", (await Transcribe(engine)).Text);
        Assert.Equal([Device.AmdVulkan, Device.Cpu], Started());
        Assert.Equal((Backend.Cpu, CardNote), (engine.AccelerationStatus.ActiveBackend, engine.DeviceNote));
        Assert.False(engine.UsesCpuFallback);
        lock (_log) Assert.Contains(_log, text => text.Contains(noVulkan, StringComparison.Ordinal));
        // The next load tries the card again, and so does another choice followed by this one.
        await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
        Assert.Equal([Device.AmdVulkan, Device.Cpu, Device.AmdVulkan, Device.Cpu], Started());
        _chosen = Device.Cpu;
        Assert.Null(engine.DeviceNote);
    }

    [Theory]
    [InlineData(Parakeet)]
    [InlineData(Whisper)]
    public async Task WithoutCpuFilesTheErrorSaysWhatToDo(string plugin)
    {
        await using var engine = Engine(worker => worker.LoadError = TranscriptionWorkerProtocol.ToError(worker.Acceleration == Device.Cpu
            ? new ManagedPolicyDeniedException("model-download", Missing) : new InvalidOperationException("Device lost")), plugin);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Transcribe(engine));
        Assert.Equal("The graphics card could not be used, and this model's files for the CPU are missing. Choose CPU as the processing device and download the model again.", error.Message);
        Assert.Equal("Device lost", error.InnerException!.Message);
        // Nothing runs, so nothing is claimed to be in use.
        Assert.Null(engine.ReportedAccelerationStatus);
        Assert.Null(engine.DeviceNote);
    }

    // A damaged model fails on every device: the first error names the cause.
    [Fact]
    public async Task AModelThatLoadsNowhereReportsTheFirstError()
    {
        await using var engine = Engine(worker => worker.LoadError = new("invalid-data", "Damaged on " + worker.Acceleration), Whisper);
        Assert.Equal("Damaged on AmdVulkan", (await Assert.ThrowsAsync<InvalidDataException>(() => Transcribe(engine))).Message);
        Assert.Equal([Device.AmdVulkan, Device.Cpu], Started());
    }

    // The first load after the download of a model whose engine has no runtime yet. Only this one may fetch it and be waited for.
    [Fact]
    public async Task ALoadWithNothingToRunMeanwhileFetchesTheFilesAndADictationDoesNot()
    {
        _chosen = Device.NvidiaCuda;
        await using var engine = Engine(worker =>
        { if (!IsCard(worker)) worker.LoadError = new("invalid-operation", Missing); }, Whisper);
        Assert.Equal(Missing, (await Assert.ThrowsAsync<FileNotFoundException>(() => Transcribe(engine))).Message);
        Assert.DoesNotContain(Device.NvidiaCuda, Started());

        await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
        Assert.Equal(Device.NvidiaCuda, Started()[^1]);
        Assert.Null(_workers[^1].Requests[0].ModelDownloadRefusal);
        var count = Started().Length;
        Assert.Equal("text", (await Transcribe(engine)).Text);
        Assert.Equal((count, Backend.NvidiaCuda), (Started().Length, engine.AccelerationStatus.ActiveBackend));

        _rule = 0;
        await engine.UnloadModelAsync();
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => engine.LoadModelAsync(_model, default));
        Assert.NotEqual(Device.NvidiaCuda, Started()[^1]);
        Assert.NotNull(refused);
    }

    [Theory]
    [InlineData("unload")]
    [InlineData("dispose")]
    [InlineData("model")]
    [InlineData("device")]
    [InlineData("refusal")]
    [InlineData("package")]
    public async Task WhatEndsTheNeedForACardEndsItsSetup(string how)
    {
        var engine = Engine(worker => worker.DownloadsOnLoad = worker.Acceleration == Device.AmdVulkan && _workers.Count == 1);
        await engine.LoadModelAsync(_model, default);
        await Until(() => Started().Length == 2);
        await _workers[1].Loading.Task.WaitAsync(Limit);
        switch (how)
        {
            case "unload": await engine.UnloadModelAsync().WaitAsync(Limit); break;
            case "dispose": await engine.DisposeAsync().AsTask().WaitAsync(Limit); break;
            case "model": _model = "parakeet-ultra-0.6b"; await engine.LoadModelAsync(_model, default).WaitAsync(Limit); break;
            case "device": _chosen = Device.Cpu; await engine.LoadModelAsync(_model, default).WaitAsync(Limit); break;
            case "refusal": _rule = 0; engine.ApplyDownloadRule(); break;
            case "package": engine.ApplyDownloadRule(packageRefused: true); break;
        }
        // A stopped or removed model's files are free as soon as the call returns.
        if (how is not ("unload" or "dispose")) await Until(() => !_workers[1].IsAlive);
        Assert.Equal((true, false), (_workers[1].LoadCanceled, _workers[1].IsAlive));
        switch (how)
        {
            case "model":
                await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.AmdVulkan);
                Assert.Equal("parakeet-ultra-0.6b", _workers[^1].State!.LoadedModelId);
                break;
            case "device": Assert.Equal((Device.Cpu, 3), (_workers[2].Acceleration, Started().Length)); Assert.Null(engine.DeviceNote); break;
            case "refusal": Assert.True(_workers[0].IsAlive); Assert.EndsWith(DownloadRule.Off, engine.DeviceNote); break;
        }
        await engine.DisposeAsync();
        Assert.All(_workers, worker => Assert.False(worker.IsAlive));
    }

    // The unload of a refused plugin waits for its running request, and that request must not start a setup either.
    [Fact]
    public async Task ARefusedPluginStartsNoSetupWhenDownloadsAreAllowedAgain()
    {
        _rule = 0;
        await using var engine = Engine();
        await engine.LoadModelAsync(_model, default);
        _rule = null;
        engine.ApplyDownloadRule(packageRefused: true);
        await engine.LoadModelAsync(_model, default);
        await Task.Delay(100);
        Assert.Equal([Device.Auto], Started());
        // Allowed again before it was unloaded.
        engine.ApplyDownloadRule();
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.AmdVulkan);
    }

    [Fact]
    public async Task AModelWithoutAGraphicsCardVersionStartsNothingAndNeedsNoReason()
    {
        _model = "canary-180m-flash";
        await using var engine = Engine();
        await engine.LoadModelAsync(_model, default);
        engine.ApplyDownloadRule();
        await Transcribe(engine);
        await Task.Delay(50);
        Assert.Equal([Device.Auto], Started());
        Assert.Null(engine.DeviceNote);
    }

    // The engine loads in the graphics card's worker, but on the CPU: it found no card it can use.
    [Fact]
    public async Task ASetupThatEndsOnTheCpuIsNoTakeover()
    {
        await using var engine = Engine(worker => worker.Backend = Backend.Cpu);
        await engine.LoadModelAsync(_model, default);
        await Until(() => engine.DeviceNote == CardNote);
        await Transcribe(engine);
        Assert.Equal((true, false, 2), (_workers[0].IsAlive, _workers[1].IsAlive, Started().Length));
    }

    [Fact]
    public async Task ASetupThatInstalledARuntimeLoadsItInAFreshProcess()
    {
        await using var engine = Engine(worker => worker.InstallsRuntimeOnLoad = IsCard(worker) && _workers.Count == 1);
        await engine.LoadModelAsync(_model, default);
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.AmdVulkan);
        Assert.Equal([Device.Auto, Device.AmdVulkan, Device.AmdVulkan], Started());
        Assert.Equal([false, false, true], _workers.Select(worker => worker.IsAlive));
    }

    // A choice that is only saved so far reaches the engine with the next request.
    [Fact]
    public async Task ACardThatIsReadyAfterAnotherChoiceDoesNotTakeOver()
    {
        await using var engine = Engine(worker => worker.DownloadsOnLoad = IsCard(worker));
        await engine.LoadModelAsync(_model, default);
        await Until(() => Started().Length == 2);
        _chosen = Device.Cpu;
        _workers[1].Downloaded.SetResult();
        await Until(() => !_workers[1].IsAlive);
        Assert.Equal((true, Backend.Cpu), (_workers[0].IsAlive, engine.AccelerationStatus.ActiveBackend));
    }

    [Fact]
    public async Task ANewSetupWaitsUntilTheProcessOfTheLastOneEnded()
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var engine = Engine(worker => { if (worker.Acceleration == Device.AmdVulkan) (worker.DownloadsOnLoad, worker.Ending) = (true, ended.Task); });
        try
        {
            await engine.LoadModelAsync(_model, default);
            await Until(() => Started().Length == 2);
            _chosen = Device.NvidiaCuda;
            await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
            await Until(() => _workers[1].LoadCanceled);
            await Task.Delay(100);
            Assert.Equal([Device.Auto, Device.AmdVulkan], Started());
        }
        finally { ended.SetResult(); }
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.NvidiaCuda);
        Assert.Equal([Device.Auto, Device.AmdVulkan, Device.NvidiaCuda], Started());
    }

    // A dictation workflow may name a model of its own. Its load downloads nothing and leaves a running setup alone.
    [Fact]
    public async Task AModelForOneRequestNeitherStartsNorEndsASetup()
    {
        await using var engine = Engine(worker => worker.DownloadsOnLoad = IsCard(worker));
        await engine.LoadModelAsync(_model, default);
        await Until(() => Started().Length == 2);
        await _workers[1].Loading.Task.WaitAsync(Limit);
        var saved = _model;
        _model = "parakeet-ultra-0.6b";
        await engine.LoadModelForRequestAsync(_model, default).WaitAsync(Limit);
        await Transcribe(engine);
        Assert.Equal((2, true), (Started().Length, _workers[1].IsAlive));
        // The files are there now, but the other model is loaded: the card does not take over with the wrong one.
        _workers[1].Downloaded.SetResult();
        await Until(() => !_workers[1].IsAlive);
        Assert.True(_workers[0].IsAlive);
        Assert.Equal(_model, _workers[0].State!.LoadedModelId);
        _model = saved;
        await engine.LoadModelForRequestAsync(_model, default).WaitAsync(Limit);
        Assert.Equal((2, "text"), (Started().Length, (await Transcribe(engine)).Text));
    }

    // The first use of the engine since the start of the app, so no earlier load has looked at the choice.
    [Fact]
    public async Task ATranscriptionWithAModelForOneRequestStartsNoSetup()
    {
        await using var engine = Engine();
        await engine.LoadModelForRequestAsync(_model, default).WaitAsync(Limit);
        await Transcribe(engine);
        await Transcribe(engine);
        await Task.Delay(100);
        Assert.Equal([Device.Auto], Started());
        await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
        await Until(() => Started().Length == 2);
    }

    [Fact]
    public async Task AModelForOneRequestDoesNotTryAFailedCardAgain()
    {
        await using var engine = Engine(Offline, Whisper);
        await engine.LoadModelAsync(_model, default).WaitAsync(Limit);
        for (var dictation = 0; dictation < 2; dictation++) await engine.LoadModelForRequestAsync(_model, default).WaitAsync(Limit);
        Assert.Equal([Device.AmdVulkan, Device.Cpu], Started());
        _chosen = Device.NvidiaCuda;
        await using var nothing = Engine(worker => worker.LoadError = new("invalid-operation", Missing), Whisper);
        await Assert.ThrowsAsync<FileNotFoundException>(() => nothing.LoadModelForRequestAsync(_model, default));
        Assert.DoesNotContain(Device.NvidiaCuda, Started());
    }

    // Whisper's settings page only saves the choice. The next request finds it and does not wait for it.
    [Fact]
    public async Task ANewChoiceIsSetUpOnceBesideTheNextDictation()
    {
        _chosen = Device.AmdVulkan;
        await using var engine = Engine(worker => worker.DownloadsOnLoad = worker.Acceleration == Device.NvidiaCuda, Whisper);
        await engine.LoadModelAsync(_model, default);
        Assert.Equal([Device.AmdVulkan], Started());
        _chosen = Device.NvidiaCuda;
        // Nothing was tried yet, so nothing has failed.
        Assert.Equal("TypeWhisper sets up the graphics card with the next dictation.", engine.DeviceNote);
        await Transcribe(engine);
        await Transcribe(engine);
        await Until(() => Started().Length == 2);
        Assert.Equal("In use: Fixture · " + SetupNote, engine.DeviceInsteadOfChosen);
        _workers[1].Downloaded.SetResult();
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.NvidiaCuda);
        Assert.Equal([Device.AmdVulkan, Device.NvidiaCuda], Started());
    }

    // Vulkan failing says nothing about CUDA.
    [Fact]
    public async Task ACardThatFailedDoesNotKeepAnotherChoiceFromBeingSetUp()
    {
        await using var engine = Engine(worker =>
        { if (worker.Acceleration == Device.AmdVulkan) worker.LoadError = new("invalid-operation", "Device lost"); }, Whisper);
        await engine.LoadModelAsync(_model, default);
        _chosen = Device.NvidiaCuda;
        Assert.Equal("text", (await Transcribe(engine)).Text);
        await Until(() => engine.AccelerationStatus.ActiveBackend == Backend.NvidiaCuda);
        Assert.Equal([Device.AmdVulkan, Device.Cpu, Device.NvidiaCuda], Started());
        Assert.Null(engine.DeviceNote);
    }

    // The setup of the earlier choice ends after the new one has failed, and must not make it look untried.
    [Fact]
    public async Task ASetupThatIsNoLongerWantedKeepsWhatIsKnownAboutTheNewChoice()
    {
        _chosen = Device.NvidiaCuda;
        await using var engine = Engine(worker =>
        {
            worker.DownloadsOnLoad = worker.Acceleration == Device.NvidiaCuda;
            if (worker.Acceleration == Device.AmdVulkan) worker.LoadError = new("invalid-operation", "Device lost");
        }, Whisper);
        await engine.LoadModelAsync(_model, default);
        await Until(() => Started().Length == 2);
        await _workers[1].Loading.Task.WaitAsync(Limit);
        _chosen = Device.AmdVulkan;
        await Transcribe(engine);
        await Until(() => !_workers[1].IsAlive);
        await Task.Delay(50);
        Assert.Equal(CardNote, engine.DeviceNote);
        await Transcribe(engine);
        Assert.Equal([Device.Auto, Device.NvidiaCuda, Device.AmdVulkan, Device.Cpu], Started());
    }

    [Fact]
    public async Task ASwitchKeepsTheRunningWorkerUntilTheCardIsReadyAndAfterAFailure()
    {
        _chosen = Device.Cpu;
        var offline = true;
        await using var engine = Engine(worker => { worker.DownloadsOnLoad = IsCard(worker); if (offline) Offline(worker); });
        await engine.LoadModelAsync(_model, default);
        _chosen = Device.AmdVulkan;
        var failed = engine.SwitchDeviceAsync(_model, default);
        await Until(() => Started().Length == 2);
        await Transcribe(engine);
        Assert.False(failed.IsCompleted);
        _workers[1].Downloaded.SetResult();
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => failed.WaitAsync(Limit));
        Assert.Equal("The server could not be reached. Check your internet connection and try again.", error.Message);
        Assert.Equal((true, false), (_workers[0].IsAlive, _workers[1].IsAlive));

        offline = false;
        var switched = engine.SwitchDeviceAsync(_model, default);
        await Until(() => Started().Length == 3);
        _workers[2].Downloaded.SetResult();
        await switched.WaitAsync(Limit);
        Assert.Equal(Backend.AmdVulkan, engine.AccelerationStatus.ActiveBackend);

        // A canceled switch ends the download and tells the caller so.
        _chosen = Device.Cpu;
        await engine.LoadModelAsync(_model, default);
        _chosen = Device.AmdVulkan;
        using var cancellation = new CancellationTokenSource();
        var canceled = engine.SwitchDeviceAsync(_model, cancellation.Token);
        await Until(() => Started().Length == 5);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(Limit));
        Assert.Equal((true, false), (_workers[3].IsAlive, _workers[4].IsAlive));
    }

    [Theory]
    [InlineData(null, "The server could not be reached. Check your internet connection and try again.")]
    [InlineData(404, "The server answered with an error (HTTP 404). Try again later.")]
    public void AConnectionErrorKeepsItsWordsForTheLogOnly(int? status, string shown)
    {
        var error = TranscriptionWorkerProtocol.ToError(new HttpRequestException(NoConnection, null, (System.Net.HttpStatusCode?)status));
        var exception = Assert.IsType<HttpRequestException>(TranscriptionWorkerProtocol.ToException(error));
        Assert.Equal((shown, status), (exception.Message, (int?)exception.StatusCode));
        Assert.Contains(NoConnection, TranscriptionWorkerProtocol.LogText(error));
    }

    [Fact]
    public void HttpClientsOwnTimeLimitIsNoCancellation()
    {
        Assert.Equal("connection", TranscriptionWorkerProtocol.ToError(new TaskCanceledException("limit", new TimeoutException())).Kind);
        Assert.Equal("canceled", TranscriptionWorkerProtocol.ToError(new TaskCanceledException()).Kind);
        Assert.Equal("connection", TranscriptionWorkerProtocol.ToError(new IOException("lost", new System.Net.Sockets.SocketException())).Kind);
        Assert.Equal("io", TranscriptionWorkerProtocol.ToError(new IOException("disk")).Kind);
    }

    [Theory]
    [InlineData(Backend.Cpu, "GPU unavailable", "CPU")]
    [InlineData(Backend.NvidiaCuda, "Using CUDA", "NVIDIA CUDA")]
    [InlineData(Backend.AmdRocm, "Using ROCm", "AMD ROCm")]
    [InlineData(Backend.AmdVulkan, "Using GPU", "Graphics card")]
    [InlineData(Backend.AmdVulkan, "Using Vulkan", "Vulkan")]
    [InlineData(Backend.AmdVulkan, "Radeon RX 7800 XT", "Radeon RX 7800 XT")]
    public void TheDeviceInUseIsNamedForTheUser(Backend backend, string text, string shown)
    {
        Assert.Equal("In use: " + shown, TranscriptionDeviceText.InUse(new(backend, text), null));
        Assert.Equal("In use: " + shown + " · why", TranscriptionDeviceText.InUse(new(backend, text), "why"));
    }

    [Fact]
    public void ALoadBesideTheRunningWorkerMayTakeAsLongAsALargeDownload()
    {
        var launch = new TranscriptionWorkerLaunch("worker", [], "package", "data", "assets", "id", new Version(1, 0));
        var load = new TranscriptionWorkerMessage { Command = TranscriptionWorkerCommands.Load, ModelId = "model" };
        Assert.Equal(TimeSpan.FromMinutes(10), launch.TimeoutFor(load, 0));
        Assert.Equal(TimeSpan.FromHours(3), launch.TimeoutFor(load with { InBackground = true }, 0));
    }
}
