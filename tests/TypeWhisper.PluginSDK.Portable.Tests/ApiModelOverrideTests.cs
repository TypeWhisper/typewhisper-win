using System.Runtime.CompilerServices;
using Moq;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI;

namespace TypeWhisper.WinUI
{
    // Minimal host surface for the linked production partials: request scope, selection policy and the local start load.
    internal sealed partial class LocalDictationSession(LocalTranscriptionPlugin models)
    {
        internal LocalTranscriptionPlugin Models => models;
        internal string _providerId = "local";
        internal TestModelRegistry PluginRuntime { get; } = new();
        internal string? ActiveModelId => _providerId == "local" ? Models.ActiveModelId : PluginRuntime.Effective;
        internal bool IsReady => _providerId == "local" ? Models.Ready : PluginRuntime.Effective is not null;
        internal IReadOnlyList<DictationProviderOption> DictationProviders =>
        [new("local", LocalTranscriptionPlugin.PluginId, "Local", Models.Enabled, true, false, Models.ActiveModelId,
            Models.Models.Select(model => new DictationModelOption(model.Model.Id, model.Model.DisplayName, model.Downloaded)).ToArray()),
         new("cloud", "cloud-plugin", "Cloud", true, true, true, PluginRuntime.Effective,
            [new("cloud-a", "Cloud A", true), new("cloud-b", "Cloud B", true)])];
        internal DictationProviderOption? ApiModelProvider(string engine) => DictationProviders.FirstOrDefault(
            provider => provider.Id == engine || provider.PluginId == engine || (provider.Id == "local" && engine == "sherpa-onnx"));
        private static string RegistrySelectionId(string id) => id;
        private static string SessionProviderId(string id) => id;
        // Machine policy as one test sees it; tests in other classes run at the same time and stay unmanaged.
        internal static readonly AsyncLocal<StrongBox<ManagedProviderPolicy>?> Policy = new();
        private static ManagedProviderPolicy ProviderPolicy => Policy.Value?.Value ?? ManagedProviderPolicy.None;
        internal bool UsesRegistryProvider => _providerId != "local";
        internal PortableTranscriptionProvider? ActiveRegistryProvider => null;
        internal IReadOnlyList<PortableLlmProvider> LlmProviders => [];
        internal string? TranscriptionPolicyRefusal() => null;
        // A module's engine that cannot transcribe is replaced by the stand-in a test names.
        internal Func<string, string> EffectiveProviderId = saved => saved;
        internal VocabularyHostServices _selection = null!;
        internal readonly SemaphoreSlim _gate = new(1, 1);
        internal readonly TestCapture _audio = new();
        private readonly TestLivePreview _livePreview = new();
        internal object? _workflowModelOverride = null;
        internal bool _disposed;
        internal string? LocalPluginError { get; private set; }
        internal event Action? Changed;
        internal string? Status;
        internal DictationPhase Phase;
        private void SetStatus(string status, DictationPhase phase) { Status = status; Phase = phase; Changed?.Invoke(); }
        private string ModelReadyStatus() => "ready";
        internal LocalCtcVocabulary CtcVocabulary = null!;
        internal bool HasCtcTerms;
        private Task<bool> HasCtcTermsAsync() => Task.FromResult(HasCtcTerms);
        private bool LocalModelIsRescored => !UsesRegistryProvider && ParakeetModels.IsParakeetTdt(Models.ActiveModelId);
        internal Task FollowStartLoadAsync() => FollowLocalStartLoadAsync();
        internal Task LoadCtcAsync() => LoadCtcAtStartAsync();
    }
    internal enum DictationPhase { Idle, LoadingModel }
    internal sealed class TestCapture { internal bool IsRecording; }
    internal sealed class TestLivePreview { internal Task StopAsync() => Task.CompletedTask; }
    internal static class AppDiagnostics { internal static void Write(string stage, Exception? exception = null) { } }
    internal sealed class TestModelRegistry
    {
        // The plugin's saved model; an override is used instead while it is set and is never saved.
        internal string? Selected = "cloud-a";
        internal string? Override;
        internal string? Effective => Override ?? Selected;
        internal bool Overridable;
        internal bool FailOverride;
        internal int Selections;
        internal int Clears;
        internal Task<IReadOnlyList<PortableDownloadableModel>> GetModelStatesAsync(string id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PortableDownloadableModel>>([Model("cloud-a"), Model("cloud-b")]);
        private static PortableDownloadableModel Model(string id) => new("cloud-plugin", "cloud", "1", 1, Guid.Empty, id, id, "", false, true, []);
        internal Task SelectModelAsync(PortableDownloadableModel model, CancellationToken ct)
        { ct.ThrowIfCancellationRequested(); Selections++; Selected = model.ModelId; Override = null; return Task.CompletedTask; }
        internal bool SupportsModelOverride(string selectionId) => Overridable;
        internal Task OverrideModelAsync(PortableDownloadableModel model, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailOverride) throw new IOException("Model load failed");
            Override = model.ModelId;
            return Task.CompletedTask;
        }
        internal Task ClearModelOverrideAsync(PortableDownloadableModel model, CancellationToken ct) { Clears++; Override = null; return Task.CompletedTask; }
        internal Task DownloadModelAsync(PortableDownloadableModel model, IProgress<double>? progress, CancellationToken ct) => throw new NotSupportedException();
        internal Task RefreshCapabilitiesAsync() => Task.CompletedTask;
        internal string? SelectionPackageRefusal(string selectionId) => null;
        internal IReadOnlyList<PortableTranscriptionProvider> TranscriptionProviders => [];
        internal string? LlmRefusal(string selectionId) => null;
    }
}

public sealed class ApiModelOverrideTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "api-model-scope-" + Guid.NewGuid());
    private readonly HashSet<string> _downloaded = ["original", "other"];
    private readonly Mock<IPcmTranscriptionEnginePlugin> _engine = new();
    private string? _selected;
    private LocalTranscriptionPlugin _models = null!;
    private LocalDictationSession _session = null!;
    private int _downloads;
    public async Task InitializeAsync()
    {
        _engine.SetupGet(engine => engine.TranscriptionModels).Returns([new("original", "Original"), new("other", "Other"), new("missing", "Missing")]);
        _engine.SetupGet(engine => engine.SelectedModelId).Returns(() => _selected);
        _engine.SetupGet(engine => engine.SupportsModelDownload).Returns(true);
        _engine.Setup(engine => engine.IsModelDownloaded(It.IsAny<string>())).Returns((string model) => _downloaded.Contains(model));
        _engine.Setup(engine => engine.LoadModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string model, CancellationToken ct) => { ct.ThrowIfCancellationRequested(); _selected = model; return Task.CompletedTask; });
        // Only the asynchronous member records a selection, so a host that still calls SelectModel fails the restore tests.
        _engine.Setup(engine => engine.SelectModelAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string model, CancellationToken _) => { _selected = model; return Task.CompletedTask; });
        _engine.Setup(engine => engine.UnloadModelAsync()).Returns(Task.CompletedTask);
        _engine.Setup(engine => engine.DownloadModelAsync(It.IsAny<string>(), It.IsAny<IProgress<double>>(), It.IsAny<CancellationToken>()))
            .Returns((string model, IProgress<double> progress, CancellationToken ct) =>
            { ct.ThrowIfCancellationRequested(); _downloads++; _downloaded.Add(model); return Task.CompletedTask; });
        _models = new(new VocabularyHostServices(_root), () =>
        { _selected = null; return Task.FromResult(new LocalTranscriptionLease(_engine.Object, new Lifetime())); });
        await _models.InitializeAsync();
        _session = new(_models);
    }
    public async Task DisposeAsync() { await _models.DisposeAsync(); if (Directory.Exists(_root)) Directory.Delete(_root, true); }
    private sealed class Lifetime : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    private static ParsedApiTranscription Request(string? model = null, string? engine = null, bool download = false) =>
        new(default, null, null, null, null, "json", model, engine, AwaitDownload: download);

    [Fact]
    public async Task DefaultRequestKeepsTheActiveModel()
    {
        Assert.Null(await _session.BeginApiModelOverrideAsync(Request(), default));
        Assert.Equal("original", _models.ActiveModelId);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopeRestoresAfterRequestFailureOrCancellation(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        try
        {
            await using var scope = await _session.BeginApiModelOverrideAsync(Request("other"), cancellation.Token);
            Assert.Equal("other", _models.ActiveModelId);
            if (cancel) { cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); }
            throw new IOException("Transcription failed");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        Assert.Equal("local", _session._providerId);
        Assert.Equal("original", _models.ActiveModelId);
        Assert.Equal("original", new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
    }
    [Fact]
    public async Task AwaitDownloadIsRequiredAndThenRestoresSelection()
    {
        await Assert.ThrowsAsync<LocalApiRequestException>(() => _session.BeginApiModelOverrideAsync(Request("missing"), default));
        Assert.Equal(0, _downloads);
        await using (await _session.BeginApiModelOverrideAsync(Request("missing", download: true), default))
        { Assert.Equal("missing", _models.ActiveModelId); Assert.Equal(1, _downloads); }
        Assert.Equal("original", _models.ActiveModelId);
    }
    [Fact]
    public async Task PolicyRefusalAnswers403WithoutChangingTheSelection()
    {
        LocalDictationSession.Policy.Value = new(ManagedProviderPolicy.None with { EnforcedTranscription = new(LocalTranscriptionPlugin.PluginId, "original") });

        var denied = await Assert.ThrowsAsync<LocalApiRequestException>(() => _session.BeginApiModelOverrideAsync(Request("other"), default));

        Assert.Equal(403, denied.StatusCode);
        Assert.Contains("requires the transcription model", denied.Message);
        Assert.Equal("original", _models.ActiveModelId);
        Assert.Null(await _session.BeginApiModelOverrideAsync(Request("original"), default));
    }

    [Fact]
    public async Task InvalidModelDoesNotChangeTheSelection()
    {
        await Assert.ThrowsAsync<LocalApiRequestException>(() => _session.BeginApiModelOverrideAsync(Request("unknown"), default));
        Assert.Equal("original", _models.ActiveModelId);
        Assert.Equal("local", _session._providerId);
    }
    [Fact]
    public async Task RegistryOverrideRestoresBothProviderAndItsModel()
    {
        await using (await _session.BeginApiModelOverrideAsync(Request("cloud-b", "cloud"), default))
        { Assert.Equal("cloud", _session._providerId); Assert.Equal("cloud-b", _session.ActiveModelId); }
        Assert.Equal("local", _session._providerId);
        Assert.Equal("cloud-a", _session.PluginRuntime.Selected);
        Assert.Equal("original", _models.ActiveModelId);
    }
    [Fact]
    public async Task OverridableRegistryProviderNeverSelectsTheRequestModel()
    {
        _session.PluginRuntime.Overridable = true;
        await using (await _session.BeginApiModelOverrideAsync(Request("cloud-b", "cloud"), default))
        {
            Assert.Equal("cloud", _session._providerId);
            Assert.Equal("cloud-b", _session.ActiveModelId);
            Assert.Equal("cloud-a", _session.PluginRuntime.Selected);
        }
        Assert.Equal("local", _session._providerId);
        Assert.Null(_session.PluginRuntime.Override);
        Assert.Equal("cloud-a", _session.PluginRuntime.Selected);
        Assert.Equal(0, _session.PluginRuntime.Selections);
        Assert.Equal(1, _session.PluginRuntime.Clears);
    }
    [Fact]
    public async Task OverridableRegistryProviderNeedsNoInitialSelection()
    {
        _session.PluginRuntime.Overridable = true;
        _session.PluginRuntime.Selected = null;
        await using (await _session.BeginApiModelOverrideAsync(Request("cloud-b", "cloud"), default))
            Assert.Equal("cloud-b", _session.ActiveModelId);
        Assert.Null(_session.PluginRuntime.Effective);
        Assert.Equal(0, _session.PluginRuntime.Selections);
    }
    [Fact]
    public async Task FailedOverrideIsClearedAndKeepsTheProvider()
    {
        _session.PluginRuntime.Overridable = true;
        _session.PluginRuntime.FailOverride = true;
        await Assert.ThrowsAsync<IOException>(() => _session.BeginApiModelOverrideAsync(Request("cloud-b", "cloud"), default));
        Assert.Equal("local", _session._providerId);
        Assert.Equal(1, _session.PluginRuntime.Clears);
        Assert.Equal("cloud-a", _session.PluginRuntime.Selected);
        Assert.Equal(0, _session.PluginRuntime.Selections);
    }
    [Fact]
    public async Task UnselectedRegistryProviderIsRejectedWithoutSideEffects()
    {
        _session.PluginRuntime.Selected = null;
        await Assert.ThrowsAsync<LocalApiRequestException>(() => _session.BeginApiModelOverrideAsync(Request("cloud-b", "cloud"), default));
        Assert.Null(_session.PluginRuntime.Selected);
        Assert.Equal("local", _session._providerId);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnloadedLocalModelRestoresItsInternalSelection(bool initiallyUnselected)
    {
        await _models.UnloadAsync(default);
        if (initiallyUnselected) _selected = null;
        var expected = _selected;
        await using (await _session.BeginApiModelOverrideAsync(Request("other"), default))
            Assert.Equal("other", _models.ActiveModelId);
        Assert.Null(_models.ActiveModelId);
        Assert.Equal(expected, _models.SelectedModelId);
        Assert.Equal("original", new VocabularyHostServices(_root).GetSetting<string>("SelectedModelId"));
        _engine.Verify(engine => engine.SelectModelAsync("original", It.IsAny<CancellationToken>()), initiallyUnselected ? Times.Never() : Times.Once());
        _engine.Verify(engine => engine.SelectModel(It.IsAny<string>()), Times.Never());
    }
}
