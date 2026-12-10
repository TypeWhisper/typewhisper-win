using System.Buffers.Binary;
using Microsoft.UI.Xaml;
using TypeWhisper.Core.Models;
using TypeWhisper.ModuleKit;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.WinUI;

// Presents a module's transcription engine to the host as the engine of a built-in plugin. The session registers it
// with the plugin registry and a local manifest, so the engine pickers, dictation, file transcription, the local API
// and the managed settings treat it like the engine of a local plugin. Modules depend on ModuleKit only; this type
// keeps the plugin interface in the host.
//
// The registry reads this adapter from any thread, so it serves a copy of the engine's state that it reads again
// when the engine reports a change and after its own calls that change it. The registry runs one plugin operation
// at a time and never two calls of one plugin at once; a disable waits for the running operation, so a transcription
// or preparation never overlaps a deactivation.
internal sealed class ModuleTranscriptionEngineAdapter : IPcmTranscriptionEnginePlugin
{
    // The engine's state as the adapter last read it.
    internal sealed record Snapshot(string DisplayName, ModuleTranscriptionAvailability Availability,
        IReadOnlyList<ModuleTranscriptionModel> Models, string? SelectedModelId)
    {
        internal ModuleTranscriptionModel? SelectedModel => SelectedModelId is { } id ? Models.FirstOrDefault(model => model.Id == id) : null;

        // The same state apart from download progress, which changes too often to rebuild the host's lists for each step.
        internal bool DiffersBeyondProgress(Snapshot other) =>
            DisplayName != other.DisplayName || Availability != other.Availability || SelectedModelId != other.SelectedModelId
            || Models.Count != other.Models.Count || Models.Zip(other.Models).Any(pair => !SameBeyondProgress(pair.First, pair.Second));

        private static bool SameBeyondProgress(ModuleTranscriptionModel a, ModuleTranscriptionModel b) =>
            a.Id == b.Id && a.DisplayName == b.DisplayName && a.Detail == b.Detail && a.DetectsLanguage == b.DetectsLanguage
            && a.Features == b.Features && a.State.Kind == b.State.Kind && a.Languages.SequenceEqual(b.Languages);
    }

    private readonly object _sync = new();
    private readonly string _version;
    private readonly string _description;
    private readonly Func<string?> _modelDownloadRefusal;
    private readonly Func<IReadOnlyList<string>> _preferredLanguages;
    private readonly Action<string, Exception> _report;
    private Snapshot _snapshot;
    // The number of the last refresh that started, and of the one whose snapshot was kept.
    private long _readTicket;
    private long _keptTicket;
    private IPluginHostServices? _host;
    // The download the registry asked for, so the engine's progress reaches its progress reporter.
    private (string ModelId, IProgress<double> Progress)? _download;

    /// <param name="engine">The module's engine; its identifier was validated by the contribution catalog.</param>
    /// <param name="version">The host's version, which the built-in plugin reports as its own.</param>
    /// <param name="modelDownloadRefusal">Why the managed settings refuse model downloads now, or null.</param>
    /// <param name="preferredLanguages">The user's languages, in order, for models that cannot detect the language.</param>
    /// <param name="report">Reports a failure of the module's code with a diagnostics stage.</param>
    internal ModuleTranscriptionEngineAdapter(IModuleTranscriptionEngine engine, string version, Func<string?> modelDownloadRefusal,
        Func<IReadOnlyList<string>> preferredLanguages, Action<string, Exception> report)
    {
        Engine = engine;
        Id = engine.Id;
        _version = version;
        _modelDownloadRefusal = modelDownloadRefusal;
        _preferredLanguages = preferredLanguages;
        _report = report;
        _snapshot = Read(engine);
        try { _description = engine.Description?.Trim() ?? ""; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report(Stage("description-failed"), ex); _description = ""; }
        engine.Changed += (_, _) => Refresh();
        // A change between the first read and the subscription raised no refresh here.
        Refresh();
    }

    internal IModuleTranscriptionEngine Engine { get; }
    internal string Id { get; }

    /// <summary>Raised after the engine's state changed beyond download progress, on the thread that changed it.</summary>
    internal event Action? StateChanged;

    internal Snapshot Current { get { lock (_sync) return _snapshot; } }

    /// <summary>Why the engine cannot transcribe now, or null when it can.</summary>
    internal string? UnavailableReason => Current.Availability.UnavailableReason;

    /// <summary>Whether the engine would run on this PC and only Premium is missing, which Discover offers.</summary>
    internal bool NeedsPremium => Current.Availability.NeedsPremium;

    /// <summary>Whether the engine describes itself; otherwise its manifest carries a general description.</summary>
    internal bool HasOwnDescription => _description.Length > 0;

    /// <summary>The manifest the engine has as a built-in plugin: local, with the transcription category.</summary>
    internal PluginManifest Manifest => new()
    {
        Id = Id, Name = Current.DisplayName, Version = _version,
        Description = _description.Length > 0 ? _description : Loc.T("A transcription engine that runs on this PC as part of TypeWhisper."),
        Categories = ["transcription"], Locality = PluginLocalityValues.Local, IsLocal = true,
        AssemblyName = Engine.GetType().Assembly.GetName().Name + ".dll", PluginClass = Engine.GetType().FullName ?? Id
    };

    /// <summary>Reads the engine's state again and tells the host when it changed.</summary>
    internal void Refresh()
    {
        // Refreshes may run on several threads. Each takes a number before it reads, and a read keeps its snapshot only
        // when no later read was kept already: the one that started last read after the last change.
        var ticket = Interlocked.Increment(ref _readTicket);
        Snapshot next;
        try { next = Read(Engine); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report(Stage("read-failed"), ex); return; }
        Snapshot previous;
        IPluginHostServices? host;
        (string ModelId, IProgress<double> Progress)? download;
        lock (_sync)
        {
            if (ticket < _keptTicket) return;
            _keptTicket = ticket;
            previous = _snapshot; _snapshot = next; host = _host; download = _download;
        }
        if (download is { } running && next.Models.FirstOrDefault(model => model.Id == running.ModelId)?.State is
            { Kind: ModuleTranscriptionModelStateKind.Downloading, DownloadFraction: { } fraction })
            running.Progress.Report(fraction);
        if (!next.DiffersBeyondProgress(previous)) return;
        try { host?.NotifyCapabilitiesChanged(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report(Stage("notify-failed"), ex); }
        StateChanged?.Invoke();
    }

    private static Snapshot Read(IModuleTranscriptionEngine engine) =>
        new(engine.DisplayName, engine.Availability ?? ModuleTranscriptionAvailability.Available, [.. engine.Models ?? []], engine.SelectedModelId);

    private string Stage(string step) => $"modules.transcription-engine.{step} engine={Id}";

    /// <summary>A dictation started recording with this engine.</summary>
    internal void Prewarm()
    {
        try { Engine.Prewarm(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report(Stage("prewarm-failed"), ex); }
    }

    /// <summary>The engine's settings for its Integrations page, or null for none or when the module fails.</summary>
    internal UIElement? CreateSettingsContent()
    {
        try { return Engine.CreateSettingsContent(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report(Stage("settings-failed"), ex); return null; }
    }

    /// <summary>The engine's icon, or null for none or when the module fails; the host then shows its generic icon.</summary>
    internal UIElement? CreateIcon()
    {
        try { return Engine.CreateIcon(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report(Stage("icon-failed"), ex); return null; }
    }

    // ITypeWhisperPlugin

    public string PluginId => Id;
    public string PluginName => Current.DisplayName;
    public string PluginVersion => _version;

    public Task ActivateAsync(IPluginHostServices host)
    {
        lock (_sync) _host = host;
        return Task.CompletedTask;
    }

    // The module's code stays loaded; the engine only frees its model.
    public Task DeactivateAsync()
    {
        lock (_sync) { _host = null; _download = null; }
        try { Engine.Unload(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report(Stage("unload-failed"), ex); }
        Refresh();
        return Task.CompletedTask;
    }

    // The engine belongs to its module, which outlives this registration.
    public void Dispose() { }

    // ITranscriptionEnginePlugin

    public string ProviderId => Id;
    public string ProviderDisplayName => Current.DisplayName;

    // A downloaded model loads with the next transcription, as the model of a local plugin does after an idle release.
    public bool IsConfigured => Current is { Availability.IsAvailable: true, SelectedModel.State.IsDownloaded: true };

    public IReadOnlyList<PluginModelInfo> TranscriptionModels => [.. Current.Models.Select(model => new PluginModelInfo(model.Id, model.DisplayName)
    {
        SizeDescription = string.IsNullOrWhiteSpace(model.Detail) ? null : model.Detail,
        LanguageCount = model.Languages.Count, LanguageCodes = [.. model.Languages]
    })];

    public string? SelectedModelId => Current.SelectedModelId;

    public void SelectModel(string modelId)
    {
        Engine.SelectModel(modelId);
        Refresh();
    }

    public bool SupportsTranslation => false;

    public IReadOnlyList<string> SupportedLanguages => Current is { SelectedModel: { } model } ? model.Languages
        : [.. Current.Models.SelectMany(model => model.Languages).Distinct(StringComparer.Ordinal)];

    // Terms reach only models that favor them; the structured prompt keeps each term whole.
    public bool SupportsDictionaryTerms => HasFeature(Current.SelectedModel, ModuleTranscriptionFeatures.Vocabulary);
    public bool SupportsStructuredDictionaryTerms => true;

    public bool SupportsModelDownload => true;
    public bool IsModelDownloaded(string modelId) => Model(modelId)?.State.IsDownloaded == true;
    public bool SupportsModelRemoval => true;

    // The engine downloads and loads in one preparation; the registry has checked the managed settings already.
    public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        if (Model(modelId) is not { } model) throw new InvalidOperationException("This model is no longer available.");
        if (model.State.IsDownloaded) return;
        if (_modelDownloadRefusal() is { } refused) throw new ManagedPolicyDeniedException("model-download", refused);
        lock (_sync) _download = progress is null ? null : (modelId, progress);
        try { await Engine.PrepareAsync(modelId, ct).ConfigureAwait(false); }
        finally
        {
            lock (_sync) _download = null;
            Refresh();
        }
    }

    public async Task RemoveModelAsync(string modelId, CancellationToken ct)
    {
        try { await Engine.DeleteModelAsync(modelId, ct).ConfigureAwait(false); }
        finally { Refresh(); }
    }

    // Loads a downloaded model. A model whose files are missing downloads only while the managed settings allow it.
    public async Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        if (Model(modelId) is not { } model) throw new InvalidOperationException("This model is no longer available.");
        if (model.State.Kind == ModuleTranscriptionModelStateKind.Loaded) return;
        if (!model.State.IsDownloaded && _modelDownloadRefusal() is { } refused) throw new ManagedPolicyDeniedException("model-download", refused);
        try { await Engine.PrepareAsync(modelId, ct).ConfigureAwait(false); }
        finally { Refresh(); }
    }

    public Task UnloadModelAsync()
    {
        try { Engine.Unload(); }
        finally { Refresh(); }
        return Task.CompletedTask;
    }

    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeCoreAsync(ReadWave(wavAudio), language, translate, prompt, null, ct);

    public Task<PluginTranscriptionResult> TranscribeStreamingAsync(byte[] wavAudio, string? language, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct) =>
        TranscribeCoreAsync(ReadWave(wavAudio), language, translate, prompt, onProgress, ct);

    public Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples, string? language, bool translate,
        CancellationToken cancellationToken) =>
        TranscribeCoreAsync(samples.ToArray(), language, translate, null, null, cancellationToken);

    public Task<PluginTranscriptionResult> TranscribePcmWithPromptAsync(ReadOnlyMemory<float> samples, string? language, bool translate,
        string? prompt, CancellationToken cancellationToken) =>
        TranscribeCoreAsync(samples.ToArray(), language, translate, prompt, null, cancellationToken);

    // Runs once the registry gave this transcription its turn. A model the idle release unloaded meanwhile loads again;
    // a model whose files are gone is not downloaded here, so a model deleted meanwhile stays deleted. A disable since
    // the transcription started has already stopped it in the registry.
    private async Task<PluginTranscriptionResult> TranscribeCoreAsync(float[] samples, string? language, bool translate, string? prompt,
        Func<string, bool>? onPreview, CancellationToken ct)
    {
        var current = Current;
        if (current.Availability.UnavailableReason is { } reason) throw new ModuleEngineUnavailableException(current.DisplayName, reason);
        if (translate) throw new NotSupportedException("This provider cannot translate audio to English.");
        if (current.SelectedModel is not { } model) throw new InvalidOperationException("Choose a model for this transcription engine first.");
        if (!model.State.IsDownloaded) throw new InvalidOperationException("Download the selected model before transcribing.");
        if (model.State.Kind != ModuleTranscriptionModelStateKind.Loaded)
        {
            try { await Engine.PrepareAsync(model.Id, ct).ConfigureAwait(false); }
            finally { Refresh(); }
        }
        ct.ThrowIfCancellationRequested();
        var request = new ModuleTranscriptionRequest(model.Id, samples)
        {
            Language = RequestLanguage(language, model, _preferredLanguages()),
            Vocabulary = HasFeature(model, ModuleTranscriptionFeatures.Vocabulary) ? PluginDictionaryTerms.ParsePrompt(prompt) : [],
            WantsWordTimestamps = HasFeature(model, ModuleTranscriptionFeatures.WordTimestamps)
        };
        if (samples.Length == 0) return new PluginTranscriptionResult("", request.Language, 0);
        var result = await Engine.TranscribeAsync(request, progress =>
            !ct.IsCancellationRequested && (progress.PreviewText is not { } preview || onPreview?.Invoke(preview) != false), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new PluginTranscriptionResult(result.Text.Trim(), result.DetectedLanguage ?? request.Language, request.Duration)
        {
            Segments = [.. result.Segments.Select(segment => new PluginTranscriptionSegment(segment.Text, segment.StartSeconds, segment.EndSeconds))],
            // The host's word-level timing slot; only local engines fill it.
            TokenTimings = request.WantsWordTimestamps
                ? [.. result.Words.Select(word => new VocabularyTokenTiming(word.Text, word.StartSeconds, word.EndSeconds))] : []
        };
    }

    private ModuleTranscriptionModel? Model(string modelId) => Current.Models.FirstOrDefault(model => model.Id == modelId);

    private static bool HasFeature(ModuleTranscriptionModel? model, ModuleTranscriptionFeatures feature) =>
        model is not null && (model.Features & feature) == feature;

    /// <summary>
    /// The language as the model lists it: "de-DE" becomes "de" for a model that lists "de". A model that detects the
    /// language itself gets null instead of a language it does not list. Any other model always gets one of its
    /// languages: the first of the user's preferred languages it lists, else its first.
    /// </summary>
    internal static string? RequestLanguage(string? language, ModuleTranscriptionModel model, IReadOnlyList<string> preferredLanguages)
    {
        if (ListedLanguage(language, model.Languages) is { } listed) return listed;
        if (model.DetectsLanguage) return null;
        return preferredLanguages.Select(preferred => ListedLanguage(preferred, model.Languages)).FirstOrDefault(found => found is not null)
            ?? model.Languages.FirstOrDefault();
    }

    private static string? ListedLanguage(string? language, IReadOnlyList<string> languages)
    {
        if (string.IsNullOrWhiteSpace(language) || language == "auto") return null;
        var trimmed = language.Trim();
        if (languages.Contains(trimmed)) return trimmed;
        var primary = trimmed.Split('-', '_')[0].ToLowerInvariant();
        return languages.Contains(primary) ? primary : null;
    }

    // Reads the 16 kHz mono WAV the host sends: 16-bit PCM or 32-bit float.
    internal static float[] ReadWave(byte[] wav)
    {
        ArgumentNullException.ThrowIfNull(wav);
        var data = wav.AsSpan();
        if (data.Length < 12 || !data[..4].SequenceEqual("RIFF"u8) || !data[8..12].SequenceEqual("WAVE"u8))
            throw new InvalidDataException("The audio is not a WAV file.");
        int? format = null, channels = null, rate = null, bits = null;
        for (var offset = 12; offset + 8 <= data.Length;)
        {
            var id = data.Slice(offset, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 4, 4));
            var body = offset + 8;
            if (size < 0 || body + size > data.Length) throw new InvalidDataException("The WAV file is truncated.");
            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                format = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(body, 2));
                channels = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(body + 2, 2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(body + 4, 4));
                bits = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(body + 14, 2));
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (channels != 1 || rate != ModuleTranscriptionRequest.SampleRate)
                    throw new NotSupportedException("This engine needs mono audio at 16 kHz.");
                var pcm = data.Slice(body, size);
                if (format == 1 && bits == 16)
                {
                    var samples = new float[pcm.Length / 2];
                    for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(i * 2, 2)) / 32768f;
                    return samples;
                }
                if (format == 3 && bits == 32)
                {
                    var samples = new float[pcm.Length / 4];
                    for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadSingleLittleEndian(pcm.Slice(i * 4, 4));
                    return samples;
                }
                throw new NotSupportedException("This engine needs 16-bit or 32-bit float audio.");
            }
            offset = body + size + (size & 1);
        }
        throw new InvalidDataException("The WAV file has no audio data.");
    }
}

/// <summary>A module's engine cannot transcribe now; <see cref="Exception.Message"/> is its reason.</summary>
internal sealed class ModuleEngineUnavailableException(string engineName, string reason) : InvalidOperationException(reason)
{
    internal string EngineName { get; } = engineName;
    internal string Reason { get; } = reason;
}
