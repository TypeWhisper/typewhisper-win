using System.Runtime.CompilerServices;
using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.WinUI;

/// <summary>
/// With a cloud provider selected the start does not wait for the local model, which loads in the background. These
/// tests hold that load open and check everything that can happen meanwhile.
/// </summary>
public sealed class LocalStartLoadTests : IAsyncLifetime
{
    private const string Parakeet = LocalTranscriptionPlugin.ModelId;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    internal static readonly AsyncLocal<StrongBox<string?>?> Refused = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "start-load-" + Guid.NewGuid());
    private readonly Mock<IPcmTranscriptionEnginePlugin> _engine = new();
    private readonly TaskCompletionSource _load = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _loads = [];
    private readonly Lifetime _lifetime = new();
    private string? _selected;
    private int _loading;
    private LocalTranscriptionPlugin _models = null!;
    private LocalDictationSession _session = null!;

    private sealed class Lifetime : IAsyncDisposable
    {
        public bool Disposed;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    static LocalStartLoadTests() => LocalTranscriptionPlugin.PackageRefusal = () => Refused.Value?.Value;

    public Task InitializeAsync()
    {
        _engine.SetupGet(engine => engine.TranscriptionModels).Returns([new(Parakeet, "Parakeet"), new("canary", "Canary")]);
        _engine.SetupGet(engine => engine.SelectedModelId).Returns(() => _selected);
        _engine.Setup(engine => engine.IsModelDownloaded(It.IsAny<string>())).Returns(true);
        _engine.Setup(engine => engine.UnloadModelAsync()).Returns(() => { _selected = null; return Task.CompletedTask; });
        _engine.Setup(engine => engine.LoadModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(LoadAsync);
        _models = new(new VocabularyHostServices(_root), () => Task.FromResult(new LocalTranscriptionLease(_engine.Object, _lifetime)));
        _session = new(_models) { _providerId = "cloud", _selection = new(Path.Combine(_root, "Dictation")) };
        return Task.CompletedTask;
    }

    // The first load stays open until the test ends it; later loads end at once. The engine never loads two at a time.
    private async Task LoadAsync(string model, CancellationToken ct)
    {
        Assert.Equal(1, Interlocked.Increment(ref _loading));
        try
        {
            _loads.Add(model);
            if (_loads.Count == 1) await _load.Task.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            _selected = model;
        }
        finally { Interlocked.Decrement(ref _loading); }
    }

    public async Task DisposeAsync()
    {
        _load.TrySetResult();
        await _models.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private Task StartAsync() => _models.InitializeAsync(loadInBackground: true).WaitAsync(Limit);

    [Fact]
    public async Task TheStartReturnsWithTheModelsListedWhileTheModelStillLoads()
    {
        await StartAsync();

        Assert.False(_models.StartLoad.IsCompleted);
        Assert.True(_models.Enabled);
        Assert.False(_models.Ready);
        // Nothing else is held up meanwhile: a busy local engine refuses the recorder, files, workflows and other models.
        Assert.False(_models.Busy);
        Assert.All(_models.Models, model => Assert.True(model.Downloaded));
        Assert.True(_session.IsReady);

        _load.SetResult();
        await _models.StartLoad.WaitAsync(Limit);
        Assert.True(_models.Ready);
        Assert.Equal(Parakeet, _models.SavedModelId);
        Assert.Null(_models.Error);
    }

    [Fact]
    public async Task WithTheLocalEngineSelectedTheStartWaitsForTheModel()
    {
        var starting = _models.InitializeAsync();
        Assert.False(starting.IsCompleted);
        Assert.True(_models.Busy);

        _load.SetResult();
        await starting.WaitAsync(Limit);
        Assert.True(_models.Ready);
        Assert.True(_models.StartLoad.IsCompleted);
    }

    [Theory]
    [InlineData(Parakeet)]
    [InlineData("canary")]
    public async Task SwitchingToALocalModelWaitsForTheLoadInsteadOfBeingRefused(string model)
    {
        await StartAsync();
        var switching = _models.ActivateAsync(model);
        Assert.False(switching.IsCompleted);
        Assert.True(_models.Busy);
        // Only one operation waits; the next is refused as during any other.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _models.ActivateAsync("canary"));

        _load.SetResult();
        await switching.WaitAsync(Limit);
        Assert.Equal(model, _models.ActiveModelId);
        Assert.Equal(model == Parakeet ? [Parakeet] : [Parakeet, "canary"], _loads);
        Assert.False(_models.Busy);
    }

    [Fact]
    public async Task CancellingASwitchThatWaitsLeavesTheLoadRunning()
    {
        await StartAsync();
        using var cancellation = new CancellationTokenSource();
        var switching = _models.ActivateAsync("canary", cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => switching.WaitAsync(Limit));
        Assert.False(_models.Busy);

        _load.SetResult();
        await _models.StartLoad.WaitAsync(Limit);
        Assert.Equal(Parakeet, _models.ActiveModelId);
        Assert.Null(_models.Error);
    }

    [Theory]
    [InlineData(Parakeet)]
    [InlineData("canary")]
    public async Task AWorkflowWithALocalModelWaitsForTheLoadAndGivesTheModelBackAfterwards(string model)
    {
        await StartAsync();
        var switching = _session.BeginApiModelOverrideAsync(null, "local:" + model, awaitDownload: false, default);
        Assert.False(switching.IsCompleted);
        Assert.Equal("cloud", _session._providerId);

        _load.SetResult();
        await using (await switching.WaitAsync(Limit))
        {
            Assert.Equal("local", _session._providerId);
            Assert.Equal(model, _models.ActiveModelId);
        }
        Assert.Equal("cloud", _session._providerId);
        // The model that was still loading when the workflow began stays loaded for the next one.
        Assert.Equal(Parakeet, _models.ActiveModelId);
        Assert.Equal(Parakeet, _models.SavedModelId);
    }

    // The saved model is not the first downloaded one, which stands in while no model is active.
    [Fact]
    public async Task ARequestForTheLocalEngineWithoutAModelUsesTheOneTheStartLoads()
    {
        new VocabularyHostServices(_root).SetSetting("SelectedModelId", "canary");
        await StartAsync();
        var switching = _session.BeginApiModelOverrideAsync("local", null, awaitDownload: false, default);
        Assert.False(switching.IsCompleted);

        _load.SetResult();
        await using (await switching.WaitAsync(Limit)) Assert.Equal("canary", _models.ActiveModelId);
        Assert.Equal(["canary"], _loads);
        Assert.Equal("canary", _models.SavedModelId);
    }

    [Fact]
    public async Task ACloudWorkflowModelDoesNotWait()
    {
        await StartAsync();
        await using (await _session.BeginApiModelOverrideAsync(null, "cloud:cloud-b", awaitDownload: false, default).WaitAsync(Limit))
            Assert.Equal("cloud-b", _session.ActiveModelId);
        Assert.False(_models.StartLoad.IsCompleted);
    }

    [Fact]
    public async Task ALoadThatFailsIsReportedWithoutTouchingTheStatusAndCanBeRetried()
    {
        await StartAsync();
        var changes = 0;
        _session.Changed += () => changes++;
        var following = _session.FollowStartLoadAsync();
        Assert.Null(_session.LocalPluginError);

        _load.SetException(new IOException("model file is damaged"));
        await following.WaitAsync(Limit);
        Assert.Contains("model file is damaged", _session.LocalPluginError);
        Assert.Equal(_session.LocalPluginError, _models.Error);
        Assert.Equal(1, changes);
        // The status describes the cloud provider, which dictation may be recording for right now.
        Assert.Null(_session.Status);
        Assert.True(_session.IsReady);
        Assert.True(_models.Enabled);

        await _models.ActivateAsync(Parakeet).WaitAsync(Limit);
        Assert.True(_models.Ready);
        Assert.Null(_models.Error);
    }

    [Fact]
    public async Task ClosingTheAppEndsTheLoad()
    {
        await StartAsync();
        await _models.DisposeAsync().AsTask().WaitAsync(Limit);
        Assert.True(_lifetime.Disposed);
        Assert.Null(_models.Error);
        Assert.Null(_models.SavedModelId);
    }

    [Fact]
    public async Task ClosingTheAppEndsTheLoadTheStartWaitsFor()
    {
        var starting = _models.InitializeAsync();
        _models.CancelStartLoad();
        await starting.WaitAsync(Limit);
        Assert.False(_models.Ready);
        Assert.False(_models.Busy);
        Assert.Null(_models.Error);
    }

    [Fact]
    public async Task TurningTheEngineOffEndsTheLoad()
    {
        await StartAsync();
        await _models.SetEnabledAsync(false).WaitAsync(Limit);
        Assert.False(_models.Enabled);
        Assert.True(_lifetime.Disposed);
        Assert.Null(_models.Error);
        // Turned on again it loads its model as usual.
        await _models.SetEnabledAsync(true).WaitAsync(Limit);
        Assert.True(_models.Ready);
    }

    [Fact]
    public async Task APolicyThatRefusesTheEngineEndsTheLoad()
    {
        var policy = Refused.Value = new();
        await StartAsync();
        policy.Value = "Your organization does not allow this plugin.";
        Assert.True(await _models.ReapplyPolicyAsync().WaitAsync(Limit));
        Assert.False(_models.Enabled);
        Assert.True(_lifetime.Disposed);
        Assert.Equal(policy.Value, _models.Error);
        Assert.False(_models.Busy);
    }

    [Fact]
    public async Task APolicyThatRequiresTheLocalModelWaitsForTheLoad()
    {
        await StartAsync();
        LocalDictationSession.Policy.Value = new(ManagedProviderPolicy.None with { EnforcedTranscription = new(LocalTranscriptionPlugin.PluginId, "CANARY") });
        var applying = _session.ApplySelectionPolicyAsync();
        await AssertLoadHoldsDictationAsync(applying);

        _load.SetResult();
        await applying.WaitAsync(Limit);
        Assert.Equal("canary", _models.ActiveModelId);
        Assert.Equal(Parakeet, _models.SavedModelId);
        AssertDictationIsOpen();
    }

    // Also the way back from a policy that required a cloud provider to the user's own local choice.
    [Fact]
    public async Task AModuleEngineThatGoesAwayIsReplacedOnceTheModelIsLoaded()
    {
        _session._selection.SetSetting("Provider", "cloud");
        await StartAsync();
        _session.EffectiveProviderId = _ => "local";
        var applying = _session.ApplySelectionPolicyAsync();
        await AssertLoadHoldsDictationAsync(applying);

        _load.SetResult();
        await applying.WaitAsync(Limit);
        Assert.Equal(Parakeet, _models.ActiveModelId);
        Assert.Equal([Parakeet], _loads);
        AssertDictationIsOpen();
    }

    [Fact]
    public async Task AClosingAppLoadsNothingMoreForAPolicy()
    {
        await StartAsync();
        LocalDictationSession.Policy.Value = new(ManagedProviderPolicy.None with { EnforcedTranscription = new(LocalTranscriptionPlugin.PluginId, "canary") });
        var applying = _session.ApplySelectionPolicyAsync();
        _session._disposed = true;
        _models.CancelStartLoad();
        await applying.WaitAsync(Limit);
        Assert.Equal([Parakeet], _loads);
        Assert.Equal(1, _session._gate.CurrentCount);
    }

    [Fact]
    public async Task ARecordingKeepsItsStatusWhileAPolicyWaitsForTheLoad()
    {
        await StartAsync();
        _session._audio.IsRecording = true;
        LocalDictationSession.Policy.Value = new(ManagedProviderPolicy.None with { EnforcedTranscription = new(LocalTranscriptionPlugin.PluginId, Parakeet) });
        var applying = _session.ApplySelectionPolicyAsync();
        Assert.False(applying.IsCompleted);
        Assert.Null(_session.Status);

        _load.SetResult();
        await applying.WaitAsync(Limit);
        Assert.True(_session.IsReady);
        // Still recording: the state every stop button reads must not say that nothing runs.
        Assert.Null(_session.Status);
    }

    // The phase lets a dictation record at once, and the held gate keeps it until the model can transcribe it.
    private async Task AssertLoadHoldsDictationAsync(Task applying)
    {
        Assert.False(applying.IsCompleted);
        Assert.Equal("local", _session._providerId);
        Assert.Equal(DictationPhase.LoadingModel, _session.Phase);
        Assert.False(await _session._gate.WaitAsync(0));
    }

    private void AssertDictationIsOpen()
    {
        Assert.True(_session.IsReady);
        Assert.Equal(DictationPhase.Idle, _session.Phase);
        Assert.Equal(1, _session._gate.CurrentCount);
    }

    [Theory]
    [InlineData("local", Parakeet, true, true)]
    // A cloud dictation, a dictionary without terms and Canary are never rescored.
    [InlineData("cloud", Parakeet, true, false)]
    [InlineData("local", Parakeet, false, false)]
    [InlineData("local", "canary", true, false)]
    public async Task TheRescoringModelLoadsAtTheStartOnlyWhenDictationUsesIt(string provider, string model, bool terms, bool loads)
    {
        _load.SetResult();
        _models.SaveSelectedModel(model);
        await _models.InitializeAsync().WaitAsync(Limit);
        await using var vocabulary = new LocalCtcVocabulary(_root, _ => Task.FromResult(Mock.Of<IVocabularyPluginLease>()));
        await vocabulary.SetEnabledAsync(true, default, load: false);
        _session._providerId = provider; _session.CtcVocabulary = vocabulary; _session.HasCtcTerms = terms;

        await _session.LoadCtcAsync().WaitAsync(Limit);

        Assert.True(vocabulary.Enabled);
        Assert.Equal(loads, vocabulary.Loaded);
    }
}
