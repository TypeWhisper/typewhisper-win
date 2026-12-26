using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK.PortableFixture;

/// <summary>A local engine for transcription worker tests. The requested language selects a failure to simulate.</summary>
public sealed class WorkerProbePlugin : IPcmTranscriptionEnginePlugin, ITranscriptionModelOverride
{
    private IPluginHostServices? _host;
    private string? _loaded;
    private string? _override;
    private TranscriptionAccelerationPreference _acceleration = TranscriptionAccelerationPreference.Auto;
    /// <inheritdoc />
    public string PluginId => "test.typewhisper.worker";
    /// <inheritdoc />
    public string PluginName => "Worker fixture";
    /// <inheritdoc />
    public string PluginVersion => "1.0.0";
    /// <inheritdoc />
    public string ProviderId => "worker-fixture";
    /// <inheritdoc />
    public string ProviderDisplayName => "Worker fixture";
    /// <inheritdoc />
    public bool IsConfigured => SelectedModelId is not null;
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("small", "Small"), new("large", "Large")];
    /// <inheritdoc />
    public string? SelectedModelId => _override ?? _host?.GetSetting<string>("selectedModel");
    /// <inheritdoc />
    public bool SupportsTranslation => false;
    /// <inheritdoc />
    public bool SupportsModelDownload => true;
    /// <inheritdoc />
    public bool SupportsModelRemoval => true;
    /// <inheritdoc />
    public Task RemoveModelAsync(string modelId, CancellationToken ct) => Task.CompletedTask;
    /// <inheritdoc />
    public bool SupportsLocalLivePreview => true;
    /// <inheritdoc />
    public bool SupportsDictionaryTerms => true;
    /// <inheritdoc />
    public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends =>
        [TranscriptionAccelerationBackend.Cpu, TranscriptionAccelerationBackend.NvidiaCuda];
    /// <inheritdoc />
    public TranscriptionAccelerationPreference AccelerationPreference => _acceleration;
    /// <inheritdoc />
    public TranscriptionAccelerationStatus AccelerationStatus => new(
        _acceleration == TranscriptionAccelerationPreference.Cpu || _acceleration == TranscriptionAccelerationPreference.Auto && _host?.GetSetting<bool>("NoGpu") == true
            ? TranscriptionAccelerationBackend.Cpu : TranscriptionAccelerationBackend.NvidiaCuda,
        "Fixture " + _acceleration);
    /// <inheritdoc />
    public void SetAccelerationPreference(TranscriptionAccelerationPreference preference) => _acceleration = preference;
    /// <inheritdoc />
    public Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        _host.SetSetting("activations", _host.GetSetting<int>("activations") + 1);
        // Real engines log while activating, before the worker reports that it is ready.
        _host.Log(PluginLogLevel.Info, "activated in " + Environment.ProcessId);
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public Task DeactivateAsync() => Task.CompletedTask;
    /// <inheritdoc />
    public void Dispose() { }
    /// <inheritdoc />
    public void SelectModel(string modelId) { _override = null; _host!.SetSetting("selectedModel", modelId); }
    /// <inheritdoc />
    public Task SetModelOverrideAsync(string? modelId, CancellationToken ct) { _override = modelId; return Task.CompletedTask; }
    /// <inheritdoc />
    public Task SelectModelAsync(string modelId, CancellationToken ct)
    {
        _host!.SetSetting("asyncSelectCalls", _host.GetSetting<int>("asyncSelectCalls") + 1);
        SelectModel(modelId);
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public bool IsModelDownloaded(string modelId) => _host?.GetSetting<string>("MissingFor") != _acceleration.ToString();
    /// <inheritdoc />
    public Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        if (_host!.GetSetting<bool>("CrashOnLoad")) Environment.FailFast("Worker fixture load crash");
        if (!IsModelDownloaded(modelId)) return DownloadAsync(ct);
        _host.Log(PluginLogLevel.Info, "loaded " + modelId + " in " + Environment.ProcessId);
        _loaded = modelId;
        return Task.CompletedTask;
    }
    // Stands for an engine that fetches a device's missing files while it loads; it never finishes.
    private Task DownloadAsync(CancellationToken ct)
    {
        _host!.Log(PluginLogLevel.Info, "downloading for " + _acceleration);
        return Task.Delay(Timeout.Infinite, ct);
    }
    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        Result(language, wavAudio.Length, prompt, ct);
    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples, string? language, bool translate, CancellationToken cancellationToken) =>
        Result(language, samples.Length, LastSample(samples), cancellationToken);
    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribePcmWithPromptAsync(ReadOnlyMemory<float> samples, string? language, bool translate, string? prompt,
        CancellationToken cancellationToken) =>
        Result(language, samples.Length, LastSample(samples), cancellationToken, prompt);

    /// <inheritdoc />
    public bool SupportsPcmLanguageHints => true;
    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribePcmWithLanguageHintsAsync(ReadOnlyMemory<float> samples, IReadOnlyList<string> languageHints,
        bool translate, string? prompt, CancellationToken cancellationToken) =>
        Result(string.Join('+', languageHints), samples.Length, LastSample(samples), cancellationToken, prompt);

    private static string? LastSample(ReadOnlyMemory<float> samples) =>
        samples.IsEmpty ? null : samples.Span[^1].ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<PluginTranscriptionResult> Result(string? language, int length, string? detail, CancellationToken ct, string? prompt = null)
    {
        switch (language)
        {
            case "crash": Environment.FailFast("Worker fixture crash"); break;
            case "crash-accelerated" when _acceleration != TranscriptionAccelerationPreference.Cpu: Environment.FailFast("Worker fixture GPU crash"); break;
            case "crash-once":
                var marker = Path.Combine(_host!.PluginDataDirectory, "crashed-once");
                if (!File.Exists(marker)) { File.WriteAllText(marker, ""); Environment.FailFast("Worker fixture transient crash"); }
                break;
            case "throw": throw new NotSupportedException("Fixture engine rejected the request.");
            // What a plugin reports when Smart App Control refuses its native runtime (issue #823): its own message
            // names the file, the error it wraps only says that Windows blocked it.
            case "app-control":
                throw new DllNotFoundException("Unable to load 'fixture-native.dll'. Reinstall the plugin.",
                    new System.ComponentModel.Win32Exception(4551));
            case "collect":
                // A dependency the plugin loads late must still load after a full collection. Package dependencies
                // load by path, which fails once the context has started to unload.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var assembly = typeof(WorkerProbePlugin).Assembly;
                System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly)!.LoadFromAssemblyPath(assembly.Location);
                break;
            case "hang": await Task.Delay(Timeout.Infinite, ct); break;
            case "hang-hard": Thread.Sleep(Timeout.Infinite); break;
            case "slow": await Task.Delay(SlowDecode, ct); break;
            case "freeze-once":
                var frozen = Path.Combine(_host!.PluginDataDirectory, "frozen-once");
                if (!File.Exists(frozen)) { File.WriteAllText(frozen, ""); await Task.Run(Freeze); }
                break;
        }
        return new($"pid={Environment.ProcessId};model={_loaded};selected={SelectedModelId};asyncSelects={_host!.GetSetting<int>("asyncSelectCalls")};accel={_acceleration};length={length};detail={detail};prompt={prompt};purpose={TranscriptionRequestContext.Purpose};refusal={_host.GetSetting<string>(PluginHostSettings.ModelDownloadRefusal)}", language, 1)
        {
            TokenTimings = [new VocabularyTokenTiming("probe", 0.25, 0.5)],
            Segments = [new PluginTranscriptionSegment("probe", 0, 1) { NoSpeechProbability = 0.25f }]
        };
    }

    /// <summary>How long a "slow" request decodes before it answers; longer than the inactivity window tests use.</summary>
    public static readonly TimeSpan SlowDecode = TimeSpan.FromSeconds(3);

    // Stops the worker's runtime from scheduling anything, including the heartbeat the host waits for:
    // the thread pool shrinks to the one thread that then blocks. Only the host can end such a worker.
    private static void Freeze()
    {
        ThreadPool.SetMinThreads(1, 1);
        ThreadPool.SetMaxThreads(1, 1);
        Thread.Sleep(Timeout.Infinite);
    }
}
