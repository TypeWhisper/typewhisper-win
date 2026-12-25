using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.AssemblyAi;

/// <summary>AssemblyAI transcription for the portable host, independent of the legacy WPF provider.</summary>
public sealed partial class AssemblyAiPlugin : ITranscriptionEnginePlugin, IApiKeyPlugin,
    IPluginProfileSettings, IPluginSettingsActions, IPluginConnectionSettings
{
    private const string BaseUrl = "https://api.assemblyai.com";
    private const string SyncUrl = "https://sync.assemblyai.com/v1/transcribe";
    private const string DictationUrl = "https://dictation.assemblyai.com/v1/transcribe";
    private readonly HttpClient _http;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _jobTimeout;
    private IPluginHostServices? _host;
    // Requests whose Sync attempt failed. The host retries a transient failure of the async fallback with the same
    // recording, which then goes to the async API at once instead of a second, possibly billed, Sync request. An entry
    // covers the host's retries (two, at most 10 s apart, after async attempts of up to five minutes) and then expires,
    // so a later transcription of the same audio tries the Sync API again.
    private readonly Dictionary<string, DateTimeOffset> _failedSyncRequests = [];
    private static readonly TimeSpan FailedSyncRetryWindow = TimeSpan.FromMinutes(15);
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private string? _apiKey;
    private Configuration _configuration = new(AssemblyAiModels.DefaultId, false, "api-key");
    // Profiles saved before 1.2.0 have no mode and get the Live default; before 1.4.0, no live model and get Realtime-Agent,
    // the price Live had.
    private sealed record Configuration(string Model, bool SpeakerDiarizationEnabled, string? SecretName, string? Mode = AssemblyAiModes.Live,
        string? LiveModel = AssemblyAiLiveModels.RealtimeAgent);

    /// <summary>Creates the provider with its own HTTP transport.</summary>
    // Each request sets its own deadline in ReadAsync: a Sync or Dictation request may take longer than the default.
    public AssemblyAiPlugin() : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan }) { }
    internal AssemblyAiPlugin(HttpClient http, TimeSpan? pollInterval = null, TimeSpan? jobTimeout = null)
    {
        _http = http;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
        _jobTimeout = jobTimeout ?? TimeSpan.FromMinutes(5);
    }

    /// <inheritdoc />
    public string PluginId => "com.typewhisper.assemblyai";
    /// <inheritdoc />
    public string PluginName => "AssemblyAI";
    /// <inheritdoc />
    public string PluginVersion => "1.4.2";
    /// <inheritdoc />
    public string ProviderId => "assemblyai";
    /// <inheritdoc />
    public string ProviderDisplayName => PluginName;
    /// <inheritdoc />
    public bool IsConfigured => _host is not null && !string.IsNullOrWhiteSpace(_apiKey);
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } = AssemblyAiModels.All.Select(m =>
        new PluginModelInfo(m.Id, m.Name)
        {
            LanguageCodes = m.Languages, LanguageCount = m.Languages.Count, IsRecommended = m.Id == AssemblyAiModels.DefaultId,
            // Workflows saved with Universal-3.5 Pro or Universal-3 Pro use AssemblyAI-STT-3.7.
            FormerIds = m.Id == AssemblyAiModels.DefaultId ? AssemblyAiModels.LegacyDefaultIds : []
        }).ToArray();
    /// <inheritdoc />
    public string? SelectedModelId => _configuration.Model;
    /// <inheritdoc />
    public bool SupportsTranslation => false;
    /// <inheritdoc />
    /// <remarks>
    /// Only the Live mode streams, and only AssemblyAI-STT-3.7; Sync, Dictation and Async show no live preview from AssemblyAI,
    /// so their price is what they cost. Universal-2 has no live sessions.
    /// </remarks>
    public bool SupportsStreaming => Mode == AssemblyAiModes.Live && !_configuration.SpeakerDiarizationEnabled && Model.LiveLanguages is not null;
    /// <inheritdoc />
    public bool SupportsStreamingCompletion => true;
    /// <inheritdoc />
    public bool SupportsStructuredDictionaryTerms => true;
    /// <inheritdoc />
    public bool SupportsDictionaryTerms => true;
    /// <inheritdoc />
    public DictionaryTermsBudget DictionaryTermsBudget => Model.Budget;
    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages => Model.Languages;
    private AssemblyAiModel Model => AssemblyAiModels.Resolve(_configuration.Model);
    internal string Mode => AssemblyAiModes.Normalize(_configuration.Mode);
    internal string LiveModel => AssemblyAiLiveModels.Normalize(_configuration.LiveModel);

    /// <inheritdoc />
    public async Task ActivateAsync(IPluginHostServices host)
    {
        var saved = host.GetSetting<Configuration>("configuration")
            ?? new(host.GetSetting<string>("selectedModel") ?? AssemblyAiModels.DefaultId,
                host.GetSetting<bool?>("speakerDiarizationEnabled") ?? false, "api-key");
        // Saved Universal-3.5 Pro and Universal-3 Pro selections move to AssemblyAI-STT-3.7.
        var normalized = saved with
        {
            Model = AssemblyAiModels.Resolve(saved.Model).Id, Mode = AssemblyAiModes.Normalize(saved.Mode),
            LiveModel = AssemblyAiLiveModels.Normalize(saved.LiveModel)
        };
        var key = normalized.SecretName is null ? null : await host.LoadSecretAsync(normalized.SecretName);
        if (saved != normalized) host.SetSetting("configuration", normalized);
        _configuration = normalized;
        _apiKey = NormalizeKey(key);
        _host = host;
    }

    /// <inheritdoc />
    public Task DeactivateAsync() { _host = null; _apiKey = null; return Task.CompletedTask; }
    /// <inheritdoc />
    public void SelectModel(string modelId) => Commit(_configuration with { Model = AssemblyAiModels.Require(modelId).Id });

    /// <inheritdoc />
    public bool SupportsStreamingForPrompt(string? prompt)
    {
        var terms = AssemblyAiModels.Terms(prompt, Model);
        // Preserve the complete REST dictionary if it exceeds the streaming protocol budget.
        return SupportsStreaming && terms.Count <= 100 && terms.All(t => t.Length <= 50);
    }

    /// <inheritdoc />
    /// <remarks>A dictionary beyond the streaming budget still gets live text; the complete recording keeps every term.</remarks>
    public bool SupportsStreamingPreviewForPrompt(string? prompt) => SupportsStreaming && !SupportsStreamingForPrompt(prompt);

    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) => StartStreamAsync(language, null, ct);
    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct) =>
        StartStreamAsync(languageHints.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)), prompt, ct);

    private async Task<IStreamingSession> StartStreamAsync(string? language, string? prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        if (!SupportsStreamingForPrompt(prompt)) throw new NotSupportedException("This configuration requires recorded-audio transcription.");
        return await AssemblyAiStreamingSession.ConnectAsync(key, Model, LiveModel, language, prompt, ct);
    }

    /// <inheritdoc />
    public Task PrepareConnectionAsync(CancellationToken ct) =>
        IsConfigured ? ConnectionWarmup.OpenAsync(_http, DictationServer, ct) : Task.CompletedTask;

    // Where a dictation goes unless its language, dictionary or length turns out to need the async API.
    private string DictationServer => SyncRequestFor(Model, Mode, diarization: false, language: null, prompt: null, duration: null) is null ? BaseUrl
        : Mode == AssemblyAiModes.Dictation ? DictationUrl : SyncUrl;

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeAsync(wavAudio, language, translate, prompt, TranscriptionRequestContext.Purpose == TranscriptionPurpose.Dictation, ct);

    /// <summary>
    /// Transcribes a recording; <paramref name="dictation"/> says whether the host transcribes a dictation. Only dictations go
    /// to the Dictation API and leave speaker labels out; recordings, files, the HTTP API and dictionary training keep the
    /// verbatim transcript.
    /// </summary>
    internal async Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt,
        bool dictation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        if (translate) throw new NotSupportedException("AssemblyAI does not support native translation.");
        if (wavAudio.Length == 0) throw new ArgumentException("Audio is empty.", nameof(wavAudio));
        var model = Model;
        // Dictations leave speaker labels out: AssemblyAI bills them, and dictated text has no use for them.
        var diarization = _configuration.SpeakerDiarizationEnabled && !dictation;
        var normalizedLanguage = AssemblyAiModels.Language(language);
        if (normalizedLanguage is not null && !model.Languages.Contains(normalizedLanguage))
            throw new NotSupportedException("The selected AssemblyAI model does not support this language.");

        var duration = WavDuration(wavAudio);
        var endpoint = Mode == AssemblyAiModes.Dictation && dictation ? SyncEndpoint.Dictation : SyncEndpoint.Sync;
        if (SyncRequestFor(model, Mode, diarization, normalizedLanguage, prompt, duration, wavAudio.Length, endpoint) is { } sync)
        {
            var recording = SyncRequestIdentity(wavAudio, sync);
            if (!SyncFailedBefore(recording))
            {
                try { return await TranscribeSyncAsync(wavAudio, sync, key, duration, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException
                    && ex is not PluginRequestException { FailureKind: PluginRequestFailureKind.Authentication })
                {
                    // A failed Sync or Dictation request is not sent again: AssemblyAI may have received and billed it.
                    RememberFailedSync(recording);
                    var reason = ex is PluginRequestException request ? request.FailureKind.ToString() : "Timeout";
                    var cleanup = sync.Endpoint == SyncEndpoint.Dictation ? " without cleanup" : "";
                    _host?.Log(PluginLogLevel.Warning, $"AssemblyAI {sync.Endpoint} API failed ({reason}); transcribing with the async API{cleanup}.");
                }
            }
        }
        var started = Stopwatch.StartNew();

        using var uploadRequest = Request(HttpMethod.Post, "/v2/upload", key);
        uploadRequest.Content = new ByteArrayContent(wavAudio);
        uploadRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var upload = await ReadAsync(uploadRequest, ct);
        var uploadUrl = RequiredString(upload.RootElement, "upload_url");
        if (!Uri.TryCreate(uploadUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https") throw InvalidResponse();
        using var submitRequest = Request(HttpMethod.Post, "/v2/transcript", key);
        submitRequest.Content = new StringContent(JsonSerializer.Serialize(SubmitBody(uploadUrl, model, normalizedLanguage, prompt, diarization)), Encoding.UTF8, "application/json");
        using var submitted = await ReadAsync(submitRequest, ct);
        var id = RequiredString(submitted.RootElement, "id");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_jobTimeout);
        try
        {
            while (true)
            {
                await Task.Delay(_pollInterval, deadline.Token);
                using var pollRequest = Request(HttpMethod.Get, "/v2/transcript/" + Uri.EscapeDataString(id), key);
                using var poll = await ReadAsync(pollRequest, deadline.Token);
                switch (RequiredString(poll.RootElement, "status"))
                {
                    case "completed":
                        _host?.Log(PluginLogLevel.Info, $"AssemblyAI async API returned the transcript after {started.ElapsedMilliseconds} ms.");
                        return ParseCompleted(poll.RootElement, normalizedLanguage, diarization);
                    case "queued": case "processing": continue;
                    case "error": throw new PluginRequestException("AssemblyAI could not transcribe the recording.", PluginRequestFailureKind.InvalidRequest);
                    default: throw InvalidResponse();
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new PluginRequestException("AssemblyAI transcription timed out.", PluginRequestFailureKind.Timeout); }
    }

    /// <summary>The audio and the settings of a Sync request, so changed settings try the Sync API again.</summary>
    private static string SyncRequestIdentity(byte[] wavAudio, SyncRequest sync)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(wavAudio);
        hash.AppendData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(sync)));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private bool SyncFailedBefore(string request)
    {
        lock (_failedSyncRequests)
        {
            var now = Clock.GetUtcNow();
            foreach (var expired in _failedSyncRequests.Where(e => now - e.Value > FailedSyncRetryWindow).Select(e => e.Key).ToArray())
                _failedSyncRequests.Remove(expired);
            return _failedSyncRequests.ContainsKey(request);
        }
    }

    private void RememberFailedSync(string request)
    {
        lock (_failedSyncRequests) _failedSyncRequests[request] = Clock.GetUtcNow();
    }

    /// <summary>Where a recording goes when it fits the Sync API's limits.</summary>
    internal enum SyncEndpoint
    {
        /// <summary>The Sync API: the verbatim transcript.</summary>
        Sync,
        /// <summary>The Dictation API: the same request, always on Universal-3.6 Pro, with the transcript cleaned up by an LLM.</summary>
        Dictation
    }

    /// <summary>The Sync or Dictation API request for a recording. <c>Model</c> is the Sync API's <c>X-AAI-Model</c>; the Dictation API takes no model.</summary>
    internal sealed record SyncRequest(string? Language, IReadOnlyList<string> Keyterms, string Model = "", SyncEndpoint Endpoint = SyncEndpoint.Sync);

    /// <summary>
    /// Null when the recording needs the async API: the Async mode, a model without a Sync API, speaker labels,
    /// a language or dictionary the Sync API would reject, or audio over its length or size limit. The Dictation API has
    /// the same limits.
    /// </summary>
    internal static SyncRequest? SyncRequestFor(AssemblyAiModel model, string mode, bool diarization, string? language, string? prompt,
        TimeSpan? duration, long bytes = 0, SyncEndpoint endpoint = SyncEndpoint.Sync)
    {
        if (mode == AssemblyAiModes.Async || diarization || model.Sync is not { } limits || duration > limits.MaxDuration || bytes > limits.MaxBytes)
            return null;
        var code = AssemblyAiModels.Language(language);
        if (code is not null && !limits.Languages.Contains(code)) return null;
        var terms = AssemblyAiModels.Terms(prompt, model);
        if (terms.Count > limits.MaxTerms || terms.Sum(t => t.Length) > limits.MaxTermCharacters) return null;
        return new(code, terms, limits.Model, endpoint);
    }

    /// <summary>
    /// How long a Sync or Dictation request may take, the upload at 1 MB/s included. The Sync server gives up after 30 s.
    /// The Dictation API also rewrites the text, and AssemblyAI recommends a 90 s client timeout for it; a short dictation
    /// gets 30 s plus its length, so a stuck request soon falls back to the async API.
    /// </summary>
    internal static TimeSpan SyncTimeout(SyncEndpoint endpoint, TimeSpan? duration, long bytes) =>
        TimeSpan.FromSeconds(endpoint == SyncEndpoint.Dictation ? Math.Min(90, 30 + (duration?.TotalSeconds ?? 60)) : 45)
        + TimeSpan.FromSeconds(bytes / 1_000_000.0);

    private async Task<PluginTranscriptionResult> TranscribeSyncAsync(byte[] wavAudio, SyncRequest sync, string key, TimeSpan? duration, CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var dictation = sync.Endpoint == SyncEndpoint.Dictation;
        using var request = new HttpRequestMessage(HttpMethod.Post, dictation ? DictationUrl : SyncUrl);
        request.Headers.Add("Authorization", key);
        // The Dictation API always runs Universal-3.6 Pro and takes no model header.
        if (!dictation) request.Headers.Add("X-AAI-Model", sync.Model);
        request.Content = SyncContent(wavAudio, sync);
        using var response = await ReadAsync(request, ct, SyncTimeout(sync.Endpoint, duration, wavAudio.Length));
        var root = response.RootElement;
        if (!root.TryGetProperty("text", out var textField) || textField.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw InvalidResponse();
        var seconds = Number(root, "audio_duration_ms") is { } ms ? ms / 1000 : duration?.TotalSeconds ?? 0;
        if (dictation)
        {
            // The Dictation API returns the verbatim transcript in `text` and the cleaned-up text in `llm_response`, which is
            // null when the rewrite failed; the transcript is then still usable. Its words carry no times.
            var cleaned = OptionalString(root, "llm_response");
            var rewritten = !string.IsNullOrWhiteSpace(cleaned);
            _host?.Log(rewritten ? PluginLogLevel.Info : PluginLogLevel.Warning, rewritten
                ? $"AssemblyAI Dictation API returned the cleaned-up transcript after {started.ElapsedMilliseconds} ms."
                : $"AssemblyAI Dictation API returned the transcript without cleanup ({OptionalString(root, "llm_error") ?? "no rewrite"}) after {started.ElapsedMilliseconds} ms.");
            return new(rewritten ? cleaned!.Trim() : textField.GetString() ?? "", sync.Language, seconds, NoSpeechProbability: null);
        }
        var segments = SyncSegments(root);
        if (segments.Count > 0) seconds = Math.Max(seconds, segments.Max(s => s.End));
        _host?.Log(PluginLogLevel.Info, $"AssemblyAI Sync API returned the transcript after {started.ElapsedMilliseconds} ms.");
        // The Sync API reports no detected language.
        return new(textField.GetString() ?? "", sync.Language, seconds, NoSpeechProbability: null) { Segments = segments };
    }

    /// <summary>
    /// One segment per word, as from the async API, so subtitles keep working. The Sync API leaves out the times of words
    /// it cannot align; such a word joins the segment of the word before it (or after it, at the start), so no text is lost.
    /// </summary>
    internal static List<PluginTranscriptionSegment> SyncSegments(JsonElement root)
    {
        var segments = new List<PluginTranscriptionSegment>();
        if (!root.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array) return segments;
        var leading = new List<string>();
        foreach (var word in words.EnumerateArray())
        {
            var text = OptionalString(word, "text")?.Trim();
            if (string.IsNullOrEmpty(text)) continue;
            if (Number(word, "start") is { } start && Number(word, "end") is { } end && end >= start
                && (segments.Count == 0 || start / 1000 >= segments[^1].Start))
            {
                if (leading.Count > 0) { text = string.Join(" ", leading) + " " + text; leading.Clear(); }
                segments.Add(new(text, start / 1000, end / 1000));
            }
            else if (segments.Count == 0) leading.Add(text);
            else segments[^1] = segments[^1] with { Text = segments[^1].Text + " " + text };
        }
        return segments;
    }

    internal static MultipartFormDataContent SyncContent(byte[] wavAudio, SyncRequest sync)
    {
        var content = new MultipartFormDataContent();
        var audio = new ByteArrayContent(wavAudio);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(audio, "audio", "audio.wav");
        var config = new Dictionary<string, object>();
        // Word timestamps cost 0 to 0.2 s and keep subtitles of files possible, as with the async API. The Dictation API
        // has no timestamps and rejects unknown fields with a 400.
        if (sync.Endpoint == SyncEndpoint.Sync) config["timestamps"] = true;
        if (sync.Language is { } language) config["language_codes"] = new[] { language };
        if (sync.Keyterms.Count > 0) config["keyterms_prompt"] = sync.Keyterms;
        var json = new StringContent(JsonSerializer.Serialize(config), Encoding.UTF8);
        json.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Add(json, "config");
        return content;
    }

    /// <summary>The length of a RIFF/WAVE recording, or null when the header cannot be read.</summary>
    internal static TimeSpan? WavDuration(byte[] wav)
    {
        if (wav.Length < 12 || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8)) return null;
        long byteRate = 0, offset = 12;
        while (offset + 8 <= wav.Length)
        {
            var id = wav.AsSpan((int)offset, 4);
            long size = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan((int)offset + 4, 4)), body = offset + 8;
            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= wav.Length)
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan((int)body + 8, 4));
            else if (id.SequenceEqual("data"u8))
                // A recorder that streams its WAV may leave the data size open; the bytes present count.
                return byteRate > 0 ? TimeSpan.FromSeconds(Math.Min(size, wav.Length - body) / (double)byteRate) : null;
            offset = body + size + (size & 1);
        }
        return null;
    }

    internal static Dictionary<string, object> SubmitBody(string url, AssemblyAiModel model, string? language, string? prompt, bool diarization)
    {
        var body = new Dictionary<string, object>
        {
            ["audio_url"] = url, ["speech_models"] = model.AsyncModels,
            // AssemblyAI-STT-3.7 keeps filler words and false starts by default, unlike the models before it; Universal-2
            // already leaves them out.
            ["disfluencies"] = false
        };
        if (AssemblyAiModels.Language(language) is { } code) body["language_code"] = code;
        else body["language_detection"] = true;
        if (diarization) body["speaker_labels"] = true;
        var terms = AssemblyAiModels.Terms(prompt, model);
        if (terms.Count > 0)
        {
            body[model.UsesKeyterms ? "keyterms_prompt" : "word_boost"] = terms;
            if (!model.UsesKeyterms) body["boost_param"] = "high";
        }
        return body;
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string key)
    {
        var request = new HttpRequestMessage(method, BaseUrl + path);
        request.Headers.Add("Authorization", key);
        return request;
    }

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Sends <paramref name="request"/> with a deadline of <paramref name="timeout"/>, 120 s by default; a missed deadline is a timeout failure.</summary>
    private async Task<JsonDocument> ReadAsync(HttpRequestMessage request, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? RequestTimeout);
        try
        {
            using var response = await _http.SendAsync(request, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var kind = status switch
                {
                    401 => PluginRequestFailureKind.Authentication, 403 => PluginRequestFailureKind.Permission,
                    408 => PluginRequestFailureKind.Timeout, 429 => PluginRequestFailureKind.RateLimit,
                    413 => PluginRequestFailureKind.RequestTooLarge, >= 500 => PluginRequestFailureKind.ServerError,
                    _ => PluginRequestFailureKind.InvalidRequest
                };
                throw new PluginRequestException("AssemblyAI rejected the request.", kind, status, response.Headers.RetryAfter?.Delta);
            }
            var json = await response.Content.ReadAsStringAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { doc.Dispose(); throw InvalidResponse(); }
            return doc;
        }
        catch (JsonException) { throw InvalidResponse(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new PluginRequestException("AssemblyAI request timed out.", PluginRequestFailureKind.Timeout); }
        catch (HttpRequestException) { throw new PluginRequestException("Could not reach AssemblyAI.", PluginRequestFailureKind.Network); }
    }

    private string RequireKey() => IsConfigured ? _apiKey! : throw new PluginRequestException("Configure an AssemblyAI API key first.", PluginRequestFailureKind.Configuration);
    internal static PluginRequestException InvalidResponse() => new("AssemblyAI returned an invalid or incomplete response.", PluginRequestFailureKind.OutputIncomplete);
    internal static string? OptionalString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    private static string RequiredString(JsonElement root, string name) => OptionalString(root, name) is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text) ? text : throw InvalidResponse();
    /// <inheritdoc />
    public void Dispose() { _apiKey = null; _host = null; _http.Dispose(); }
}
