using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Qwen3Local;

/// <summary>Downloads and runs Qwen3-ASR locally through the portable plugin contract.</summary>
public sealed class Qwen3LocalPlugin : IPcmTranscriptionEnginePlugin
{
    internal const string ModelId = "qwen3-asr-0.6b-int8";
    internal const string LargeModelId = "qwen3-asr-1.7b-int8";
    internal const string RumbleModelId = "rumble-2-flash-int8";
    private static readonly IReadOnlyDictionary<string, string> Languages = new Dictionary<string, string>
    {
        ["zh"] = "Chinese", ["en"] = "English", ["yue"] = "Cantonese", ["ar"] = "Arabic", ["de"] = "German",
        ["fr"] = "French", ["es"] = "Spanish", ["pt"] = "Portuguese", ["id"] = "Indonesian", ["it"] = "Italian",
        ["ko"] = "Korean", ["ru"] = "Russian", ["th"] = "Thai", ["vi"] = "Vietnamese", ["ja"] = "Japanese",
        ["tr"] = "Turkish", ["hi"] = "Hindi", ["ms"] = "Malay", ["nl"] = "Dutch", ["sv"] = "Swedish",
        ["da"] = "Danish", ["fi"] = "Finnish", ["pl"] = "Polish", ["cs"] = "Czech", ["fil"] = "Filipino",
        ["fa"] = "Persian", ["el"] = "Greek", ["hu"] = "Hungarian", ["mk"] = "Macedonian", ["ro"] = "Romanian"
    };
    // The names the models write in their "language X" marker.
    internal static IEnumerable<string> LanguageNames => Languages.Values;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly HttpClient _http;
    private readonly IReadOnlyDictionary<string, QwenModelAssets> _assets;
    private readonly Func<string, IQwenRecognizer> _factory;
    private IPluginHostServices? _host;
    private IQwenRecognizer? _recognizer;
    private string? _loaded;
    // The folder it was loaded from, which a newer version does not share.
    private string? _loadedDirectory;
    private string? _selected;
    private bool _disposed;

    /// <summary>Creates the local Qwen provider.</summary>
    public Qwen3LocalPlugin() : this(new HttpClient(new StalledDownloadHandler()) { Timeout = TimeSpan.FromHours(2) }, path => new QwenRecognizer(path)) { }
    // A test source replaces the download of every model.
    internal Qwen3LocalPlugin(HttpClient http, Func<string, IQwenRecognizer> factory, QwenAssetSource? source = null,
        Func<string, long?>? availableBytes = null)
    {
        _http = http; _factory = factory;
        _assets = new Dictionary<string, QwenModelAssets>
        {
            [ModelId] = new(http, source ?? QwenModelAssets.Model06B, availableBytes),
            [LargeModelId] = new(http, source ?? QwenModelAssets.Model17B, availableBytes),
            [RumbleModelId] = new(http, source ?? QwenModelAssets.ModelRumble, availableBytes)
        };
    }

    /// <inheritdoc />
    public string PluginId => "com.typewhisper.qwen3-local";
    /// <inheritdoc />
    public string PluginName => "Qwen3 ASR (Local)";
    /// <inheritdoc />
    public string PluginVersion => "1.2.6";
    /// <inheritdoc />
    public string ProviderId => "qwen3-local";
    /// <inheritdoc />
    public string ProviderDisplayName => PluginName;
    /// <inheritdoc />
    public bool IsConfigured => _selected is { } id && IsModelDownloaded(id);
    /// <inheritdoc />
    public string? SelectedModelId => _selected;
    /// <inheritdoc />
    public bool SupportsTranslation => false;
    /// <inheritdoc />
    public bool SupportsModelDownload => true;
    /// <inheritdoc />
    public bool SupportsModelRemoval => true;
    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages => Languages.Keys.ToArray();
    // The tier leads the size line because the host shows no other per-model description.
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
    [
        new(ModelId, "Qwen3-ASR 0.6B INT8")
        {
            Publisher = "Qwen", SizeDescription = "~990 MB download · ~990 MB installed · ~2.5 GB RAM", EstimatedSizeMB = 990,
            IsRecommended = true, LanguageCount = Languages.Count, LanguageCodes = Languages.Keys.ToArray()
        },
        new(LargeModelId, "Qwen3-ASR 1.7B INT8")
        {
            Publisher = "Qwen", SizeDescription = "Higher accuracy, slower · ~2.4 GB download · ~2.4 GB installed · ~3.8 GB RAM", EstimatedSizeMB = 2408,
            LanguageCount = Languages.Count, LanguageCodes = Languages.Keys.ToArray()
        },
        // Same languages as Qwen3-ASR. sherpa-onnx would split Rumble's control tokens (<digits> and so on) into plain
        // text, so the model runs without them.
        new(RumbleModelId, "Rumble-2-Flash INT8")
        {
            Publisher = "Reson8", SizeDescription = "Higher accuracy, fast · ~658 MB download · ~658 MB installed · ~1.6 GB RAM", EstimatedSizeMB = 658,
            LanguageCount = Languages.Count, LanguageCodes = Languages.Keys.ToArray()
        }
    ];

    /// <inheritdoc />
    public Task ActivateAsync(IPluginHostServices host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _host = host;
        _selected = host.GetSetting<string>("selectedModel") is { } saved && _assets.ContainsKey(saved) ? saved : null;
        foreach (var (id, assets) in _assets) assets.RemoveOlder(ModelDirectory(id));
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public async Task DeactivateAsync()
    {
        // A download still writes into the folders of this activation.
        foreach (var assets in _assets.Values) await assets.Files.WaitAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { Release(); _host = null; }
        finally
        {
            _gate.Release();
            foreach (var assets in _assets.Values) assets.Files.Release();
        }
    }
    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        ValidateModel(modelId); EnsureActive();
        _host!.SetSetting("selectedModel", modelId);
        _selected = modelId;
    }
    /// <inheritdoc />
    public bool IsModelDownloaded(string modelId) =>
        _assets.TryGetValue(modelId, out var assets) && _host is not null && assets.IsReady(ModelDirectory(modelId));
    /// <inheritdoc />
    // For a model with older files this installs the current ones; the older ones stay in use until those are verified.
    public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        await DownloadFilesAsync(modelId, progress, ct).ConfigureAwait(false);
        await FinishModelUpdateAsync(modelId, ct).ConfigureAwait(false);
    }
    /// <inheritdoc />
    public long? ModelUpdateBytes(string modelId) =>
        _assets.TryGetValue(modelId, out var assets) && _host is not null && assets.IsReplaceable(ModelDirectory(modelId)) ? assets.Size : null;
    /// <inheritdoc />
    public string? ModelUpdateSummary(string modelId) =>
        ModelUpdateBytes(modelId) is null ? null : "Makes fewer mistakes, needs a little more memory.";
    /// <inheritdoc />
    public Task DownloadModelUpdateAsync(string modelId, IProgress<double>? progress, CancellationToken ct) => DownloadFilesAsync(modelId, progress, ct);
    // Without _gate: a transcription goes on with the installed files meanwhile.
    private async Task DownloadFilesAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        ValidateModel(modelId);
        var assets = _assets[modelId];
        await assets.Files.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureActive();
            await assets.DownloadAsync(ModelDirectory(modelId), progress, ct).ConfigureAwait(false);
            _host!.NotifyCapabilitiesChanged();
        }
        finally { assets.Files.Release(); }
    }
    /// <inheritdoc />
    public async Task FinishModelUpdateAsync(string modelId, CancellationToken ct)
    {
        ValidateModel(modelId);
        var assets = _assets[modelId];
        await assets.Files.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureActive();
                if (_loaded == modelId) await LoadInstalledAsync(modelId, ct).ConfigureAwait(false);
                assets.RemoveOlder(ModelDirectory(modelId));
            }
            finally { _gate.Release(); }
        }
        finally { assets.Files.Release(); }
    }
    // The host's Remove button calls this for any downloaded model, including the selected or loaded one.
    /// <inheritdoc />
    public async Task RemoveModelAsync(string modelId, CancellationToken ct)
    {
        ValidateModel(modelId);
        var assets = _assets[modelId];
        await assets.Files.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                EnsureActive(); ct.ThrowIfCancellationRequested();
                if (_loaded == modelId) Release();
                assets.Remove(ModelDirectory(modelId));
                if (_selected == modelId)
                {
                    _host!.SetSetting<string?>("selectedModel", null);
                    _selected = null;
                }
                _host!.NotifyCapabilitiesChanged();
            }
            finally { _gate.Release(); }
        }
        finally { assets.Files.Release(); }
    }
    /// <inheritdoc />
    public async Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        ValidateModel(modelId);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { await LoadInstalledAsync(modelId, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }
    /// <inheritdoc />
    public async Task UnloadModelAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { Release(); }
        finally { _gate.Release(); }
    }
    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); return TranscribePcmAsync(QwenAudio.DecodeWav(wavAudio), language, translate, ct); }
    /// <inheritdoc />
    public async Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples, string? language, bool translate, CancellationToken cancellationToken)
    {
        if (translate) throw new NotSupportedException("Qwen3 ASR transcribes speech; audio translation is not supported.");
        var hint = NormalizeLanguage(language);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive(); cancellationToken.ThrowIfCancellationRequested();
            if (samples.Span.ContainsAnyExceptInRange(-1f, 1f))
                throw new ArgumentException("PCM samples must be finite and normalized to [-1, 1].", nameof(samples));
            if (samples.IsEmpty) return new("", null, 0, null);
            await EnsureLoadedAsync(_selected ?? ModelId, cancellationToken).ConfigureAwait(false);
            return await Task.Run(() =>
            {
                var segments = new List<PluginTranscriptionSegment>();
                var gain = QwenAudio.NormalizationGain(samples.Span);
                var speech = QwenAudio.SpeechFrames(samples.Span);
                for (var offset = 0; offset < samples.Length;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var length = QwenAudio.ChunkLength(samples.Span[offset..]);
                    // The first window is always decoded, so a recording is never dropped as a whole.
                    if (offset > 0 && !QwenAudio.HasSpeech(speech, offset, length)) { offset += length; continue; }
                    var chunk = samples.Slice(offset, length).ToArray();
                    if (gain > 1) for (var i = 0; i < chunk.Length; i++) chunk[i] *= gain;
                    // Native decoding cannot be interrupted safely. Drain the current bounded
                    // window before honoring cancellation; never publish partial success.
                    var text = chunk.All(value => value == 0) ? "" : _recognizer!.Decode(chunk, hint);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (text.Length > 0) segments.Add(new(text, (double)offset / QwenAudio.SampleRate, (double)(offset + length) / QwenAudio.SampleRate));
                    offset += length;
                }
                // sherpa-onnx's .NET result strips the language prefix and exposes no detected language.
                return new PluginTranscriptionResult(string.Join(" ", segments.Select(s => s.Text)), null,
                    (double)samples.Length / QwenAudio.SampleRate, null) { Segments = segments };
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private string ModelDirectory(string modelId) => Path.Join(_host!.PluginAssetDirectory, "Models", modelId);
    private void EnsureActive()
    { ObjectDisposedException.ThrowIf(_disposed, this); if (_host is null) throw new InvalidOperationException("Qwen plugin is not active."); }
    private Task EnsureLoadedAsync(string modelId, CancellationToken ct)
    {
        EnsureActive(); ct.ThrowIfCancellationRequested();
        // A loaded model goes on as it is, also when newer files have arrived: a dictation does not wait for their load.
        return _recognizer is not null && _loaded == modelId ? Task.CompletedTask : LoadInstalledAsync(modelId, ct);
    }
    private async Task LoadInstalledAsync(string modelId, CancellationToken ct)
    {
        EnsureActive(); ct.ThrowIfCancellationRequested();
        var directory = _assets[modelId].InstalledDirectory(ModelDirectory(modelId))
            ?? throw new InvalidOperationException("Download the Qwen3-ASR model before using it.");
        if (_recognizer is not null && _loaded == modelId && _loadedDirectory == directory) return;
        // Only one model stays resident; the 1.7B model alone needs several gigabytes.
        Release();
        var loaded = await Task.Run(() => _factory(directory), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) { loaded.Dispose(); ct.ThrowIfCancellationRequested(); }
        _recognizer = loaded;
        _loaded = modelId;
        _loadedDirectory = directory;
    }
    private void Release() { _recognizer?.Dispose(); _recognizer = null; _loaded = _loadedDirectory = null; }
    private void ValidateModel(string modelId)
    { if (!_assets.ContainsKey(modelId)) throw new ArgumentException("Unknown Qwen model.", nameof(modelId)); }
    internal static string? NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
        var code = language.Trim().ToLowerInvariant().Split('-', '_')[0];
        return Languages.TryGetValue(code, out var name) ? name : throw new ArgumentException("Unsupported Qwen language.", nameof(language));
    }
    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Wait();
        try { if (_disposed) return; _disposed = true; Release(); _host = null; _http.Dispose(); }
        finally { _gate.Release(); }
    }
}
