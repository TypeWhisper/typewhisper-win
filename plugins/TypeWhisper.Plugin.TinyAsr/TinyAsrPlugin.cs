using System.Buffers.Binary;
using System.Globalization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.TinyAsr;

/// <summary>
/// Local speech recognition with the small language packs of TinyASR, already while the user speaks. The recognition runs in
/// a separate helper program. Every downloaded pack is used: which one transcribes depends on the spoken language, and the
/// selected pack comes first when two know the same language.
/// </summary>
public sealed class TinyAsrPlugin : IPcmTranscriptionEnginePlugin
{
    private const int SampleRate = 16_000;
    private const string SelectedModelSetting = "selectedModel";
    // A canceled transcription stops after this much audio at the latest, and the language is told from the first minute.
    private const int PieceSamples = 30 * SampleRate, DetectionSamples = 60 * SampleRate;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http;
    private readonly Func<string, Func<string?>, TinyAsrAssets> _createAssets;
    private readonly TinyAsrRuntime _runtime;
    private IPluginHostServices? _host;
    private TinyAsrAssets? _assets;
    private string? _selected;
    private bool _disposed;

    /// <summary>Creates the TinyASR provider.</summary>
    public TinyAsrPlugin()
        : this(new HttpClient(new StalledDownloadHandler()) { Timeout = TimeSpan.FromHours(2) }, HelperPath) { }

    // Tests replace the downloads and the helper program.
    internal TinyAsrPlugin(HttpClient http, string helper, Func<string, Func<string?>, TinyAsrAssets>? createAssets = null, int? threads = null)
    {
        _http = http;
        _createAssets = createAssets ?? ((directory, refusal) => new TinyAsrAssets(http, directory, refusal));
        _runtime = new(helper, () => Assets, threads);
    }

    /// <summary>The program lies beside the plugin and is licensed on its own.</summary>
    internal static string HelperPath => Path.Join(Path.GetDirectoryName(typeof(TinyAsrPlugin).Assembly.Location)!, "Helper", "tinyasr-helper.exe");

    /// <inheritdoc />
    public string PluginId => "com.typewhisper.tinyasr";
    /// <inheritdoc />
    public string PluginName => "TinyASR";
    /// <inheritdoc />
    public string PluginVersion => "0.2.1";
    /// <inheritdoc />
    public string ProviderId => "tinyasr";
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
    public bool SupportsStreaming => true;
    /// <inheritdoc />
    public bool SupportsStreamingCompletion => true;
    /// <inheritdoc />
    public bool ModelsAreLanguagePacks => true;
    /// <inheritdoc />
    public bool SupportsLanguageHints => true;
    /// <inheritdoc />
    public bool SupportsPcmLanguageHints => true;
    /// <inheritdoc />
    public bool SupportsDictionaryTerms => true;
    /// <inheritdoc />
    public bool SupportsStructuredDictionaryTerms => true;
    /// <inheritdoc />
    public DictionaryTermsBudget DictionaryTermsBudget { get; } = new(MaxTerms: TinyAsrTerms.Maximum);

    /// <summary>The languages of the downloaded packs, or of all packs while there is none.</summary>
    public IReadOnlyList<string> SupportedLanguages =>
        TinyAsrCatalog.LanguageCodes(_assets?.Installed() is { Count: > 0 } installed ? installed : TinyAsrCatalog.Packs);

    /// <summary>All packs in order of preference. The app asks for the languages and downloads the packs they need.</summary>
    public IReadOnlyList<PluginModelInfo> TranscriptionModels
    {
        get
        {
            var culture = Culture;
            return [.. (_assets?.Packs ?? TinyAsrCatalog.Packs).Select(pack =>
            {
                var megabytes = (int)Math.Round(pack.File.Size / 1e6);
                return new PluginModelInfo(pack.Id, $"TinyASR · {TinyAsrCatalog.Describe(pack, culture)}")
                {
                    Publisher = "TinyASR", SizeDescription = $"~{megabytes} MB", EstimatedSizeMB = megabytes,
                    LanguageCount = pack.Languages.Count, LanguageCodes = [.. pack.Languages.Select(language => language.Code)]
                };
            })];
        }
    }

    internal int? HelperProcessId => _runtime.ProcessId;

    private TinyAsrAssets Assets => _assets ?? throw new InvalidOperationException("The TinyASR plugin is not active.");

    private CultureInfo Culture
    {
        get
        {
            try { return PortableLocalization.TryGet(_host)?.CurrentLanguage is { Length: > 0 } language ? new CultureInfo(language) : CultureInfo.CurrentUICulture; }
            catch (CultureNotFoundException) { return CultureInfo.CurrentUICulture; }
        }
    }

    /// <inheritdoc />
    public Task ActivateAsync(IPluginHostServices host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _host = host;
        // A folder per revision, so files of two never mix.
        var models = Path.Join(host.PluginAssetDirectory, "Models");
        KeepPreviousFiles(models);
        _assets = _createAssets(Path.Join(models, TinyAsrCatalog.Revision[..12]),
            () => host.GetSetting<string>(PluginHostSettings.ModelDownloadRefusal));
        _selected = host.GetSetting<string>(SelectedModelSetting) is { } id && _assets.Packs.Any(pack => pack.Id == id) ? id : null;
        SelectInstalled();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task DeactivateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _ = _runtime.Unload(); _host = null; _assets = null; }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        _ = Pack(modelId);
        _host!.SetSetting(SelectedModelSetting, modelId);
        _selected = modelId;
    }

    // The packs of plugin 0.2.0 are the same files under another revision, so nobody has to download them again.
    private static void KeepPreviousFiles(string models)
    {
        var (previous, current) = (Path.Join(models, TinyAsrCatalog.PreviousRevision[..12]), Path.Join(models, TinyAsrCatalog.Revision[..12]));
        try { if (Directory.Exists(previous) && !Directory.Exists(current)) Directory.Move(previous, current); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // All downloaded packs are used, so the plugin is ready with any of them.
    private void SelectInstalled()
    {
        if (_selected is { } id && IsModelDownloaded(id)) return;
        var installed = Assets.Installed().FirstOrDefault()?.Id;
        if (installed == _selected) return;
        _host!.SetSetting(SelectedModelSetting, installed);
        _selected = installed;
    }

    /// <inheritdoc />
    public bool IsModelDownloaded(string modelId) => _assets is { } assets && assets.Packs.FirstOrDefault(pack => pack.Id == modelId) is { } pack && assets.IsInstalled(pack);

    /// <inheritdoc />
    public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pack = Pack(modelId);
            await Assets.InstallAsync(pack, $"TinyASR · {TinyAsrCatalog.Describe(pack, Culture)}", progress, ct).ConfigureAwait(false);
            SelectInstalled();
            _host!.NotifyCapabilitiesChanged();
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public async Task RemoveModelAsync(string modelId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pack = Pack(modelId);
            await _runtime.Unload().WaitAsync(ct).ConfigureAwait(false);
            Assets.Remove(pack);
            SelectInstalled();
            _host!.NotifyCapabilitiesChanged();
        }
        finally { _gate.Release(); }
    }

    /// <inheritdoc />
    public Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        var pack = Pack(modelId);
        if (!Assets.IsInstalled(pack)) throw new InvalidOperationException(Text("Download a TinyASR language pack before using it.", "Lade zuerst ein Sprachpaket von TinyASR herunter."));
        return _runtime.WithRestartAsync(lease => lease.ModelAsync(pack, ct), ct);
    }

    /// <inheritdoc />
    public Task UnloadModelAsync() => _runtime.Unload();

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeAsync(DecodeWav(wavAudio), Hints(language), translate, prompt, ct);

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeAsync(DecodeWav(wavAudio), languageHints, translate, prompt, ct);

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples, string? language, bool translate, CancellationToken cancellationToken) =>
        TranscribeAsync(samples, Hints(language), translate, null, cancellationToken);

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribePcmWithPromptAsync(ReadOnlyMemory<float> samples, string? language, bool translate, string? prompt, CancellationToken cancellationToken) =>
        TranscribeAsync(samples, Hints(language), translate, prompt, cancellationToken);

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribePcmWithLanguageHintsAsync(ReadOnlyMemory<float> samples, IReadOnlyList<string> languageHints, bool translate, string? prompt,
        CancellationToken cancellationToken) => TranscribeAsync(samples, languageHints, translate, prompt, cancellationToken);

    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) => StartStreamingWithLanguageHintsAndPromptAsync(Hints(language), null, ct);

    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAndPromptAsync(languageHints, null, ct);

    /// <inheritdoc />
    public async Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct)
    {
        var targets = Targets(languageHints);
        var terms = Terms(prompt);
        try { return await OpenAsync().ConfigureAwait(false); }
        catch (TinyAsrStoppedException) when (!ct.IsCancellationRequested) { return await OpenAsync().ConfigureAwait(false); }

        // The stream gives the lease back.
        async Task<IStreamingSession> OpenAsync() => await TinyAsrStream.OpenAsync(_runtime.Use(), targets, terms, ct).ConfigureAwait(false);
    }

    private async Task<PluginTranscriptionResult> TranscribeAsync(ReadOnlyMemory<float> samples, IReadOnlyList<string> languages, bool translate, string? prompt, CancellationToken ct)
    {
        if (translate) throw new NotSupportedException(Text("TinyASR does not translate.", "TinyASR kann nicht übersetzen."));
        ct.ThrowIfCancellationRequested();
        var targets = Targets(languages);
        var terms = Terms(prompt);
        var seconds = (double)samples.Length / SampleRate;
        if (samples.IsEmpty) return new("", null, 0, null);
        return await _runtime.WithRestartAsync(async lease =>
        {
            var target = targets[0];
            if (targets.Count > 1)
            {
                var detector = await lease.DetectorAsync(ct).ConfigureAwait(false);
                var detected = await lease.Helper.DetectAsync(detector, [.. targets.Select(item => item.Language.EngineCode)], samples[..Math.Min(DetectionSamples, samples.Length)], ct).ConfigureAwait(false);
                // Nothing was said.
                if (detected is null) return new PluginTranscriptionResult("", null, seconds, null);
                target = targets.First(item => item.Language.EngineCode.Equals(detected.Language, StringComparison.OrdinalIgnoreCase));
            }
            var model = await lease.ModelAsync(target.Pack, ct).ConfigureAwait(false);
            var session = await lease.Helper.OpenAsync(model, target.Language.EngineCode, live: false, terms.Terms, ct).ConfigureAwait(false);
            try
            {
                var words = new List<TinyAsrWord>();
                for (var from = 0; from < samples.Length; from += PieceSamples)
                    words.AddRange(TinyAsrLiveWords.Words((await lease.Helper.PushAsync(session, samples.Slice(from, Math.Min(PieceSamples, samples.Length - from)), ct).ConfigureAwait(false)).Words));
                words.AddRange(TinyAsrLiveWords.Words((await lease.Helper.FinishAsync(session, ct).ConfigureAwait(false)).Words));
                return TinyAsrText.Result(terms.Spell(words), target.Language.Code, seconds);
            }
            finally { lease.Helper.Close(session); }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>The one language that was asked for, or those to choose from: the user's languages, or all of the downloaded packs.</summary>
    private IReadOnlyList<TinyAsrTarget> Targets(IReadOnlyList<string> languages)
    {
        IReadOnlyList<TinyAsrPack> installed = [.. Assets.Installed().OrderBy(pack => pack.Id == _selected ? 0 : 1)];
        if (installed.Count == 0)
            throw new InvalidOperationException(Text("Download a TinyASR language pack before using it.", "Lade zuerst ein Sprachpaket von TinyASR herunter."));
        var wanted = languages.Where(code => !string.IsNullOrWhiteSpace(code) && code.Trim().ToLowerInvariant() is not ("auto" or "und")).ToArray();
        var targets = TinyAsrCatalog.Candidates(wanted, installed);
        if (targets.Count > 0) return targets;
        var name = TinyAsrCatalog.LanguageName(wanted[0], Culture);
        throw new InvalidOperationException(TinyAsrCatalog.Target(wanted[0], Assets.Packs) is null
            ? string.Format(CultureInfo.CurrentCulture, Text("TinyASR does not support {0}.", "TinyASR unterstützt {0} nicht."), name)
            : string.Format(CultureInfo.CurrentCulture, Text("Download the TinyASR language pack for {0} first.", "Lade zuerst das Sprachpaket von TinyASR für {0} herunter."), name));
    }

    private static TinyAsrTerms Terms(string? prompt) => new(PluginDictionaryTerms.ParsePrompt(prompt));

    private static string[] Hints(string? language) => language is null ? [] : [language];

    private TinyAsrPack Pack(string modelId) => Assets.Packs.FirstOrDefault(pack => pack.Id == modelId) ?? throw new ArgumentException($"Unknown model: {modelId}", nameof(modelId));

    private string Text(string english, string german) => PluginLocalization.Get(_host, english, german);

    /// <summary>Reads 16-bit mono 16 kHz PCM from a RIFF/WAVE file.</summary>
    internal static float[] DecodeWav(byte[] wav)
    {
        var data = wav.AsSpan();
        if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            var known = false;
            for (var position = 12; position <= data.Length - 8;)
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(data[(position + 4)..]);
                // A recorder that was stopped abruptly can leave a size larger than the file; read what is there.
                var chunk = data.Slice(position + 8, (int)Math.Min(size, (uint)(data.Length - position - 8)));
                if (data.Slice(position, 4).SequenceEqual("fmt "u8))
                    known = chunk.Length >= 16 && BinaryPrimitives.ReadUInt16LittleEndian(chunk) == 1 && BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]) == 1
                        && BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]) == SampleRate && BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) == 16;
                else if (known && data.Slice(position, 4).SequenceEqual("data"u8))
                {
                    var samples = new float[chunk.Length / 2];
                    for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(chunk[(2 * i)..]) / 32768f;
                    return samples;
                }
                position += 8 + chunk.Length + (int)(size % 2);
            }
        }
        throw new ArgumentException("Expected a PCM16 mono 16 kHz WAV file.", nameof(wav));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = _runtime.Unload();
        _http.Dispose();
    }
}
