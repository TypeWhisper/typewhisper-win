using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.FishAudio;

/// <summary>Fish Audio speech to text: Transcribe 2 Pro for recordings and files, Transcribe Stream 2 for live dictations.</summary>
public sealed partial class FishAudioPlugin : ITranscriptionEnginePlugin, IApiKeyPlugin,
    IPluginProfileSettings, IPluginSettingsActions, IPluginConnectionSettings
{
    internal const string BatchUrl = "https://api.fish.audio/v1/asr";
    internal const string CreditUrl = "https://api.fish.audio/wallet/self/api-credit";

    /// <summary>
    /// Ten minutes of 16 kHz PCM16 WAV, 19.2 MB. Transcribe 2 Pro takes up to an hour per request but states no size limit
    /// for WAV, so the host splits longer audio at quiet points into pieces of this size. macOS sends ten-minute M4A pieces.
    /// </summary>
    internal const int MaximumWavBytes = 44 + 600 * 16_000 * 2;

    private readonly HttpClient _http;
    private readonly Func<string, FishAudioStreamRequest, CancellationToken, Task<IStreamingSession>> _connectLive;
    private IPluginHostServices? _host;
    private string? _apiKey;
    private Configuration _configuration = new(FishAudioModes.Live, "api-key");
    private sealed record Configuration(string? Mode, string? SecretName);

    /// <summary>Creates the provider with its own HTTP transport.</summary>
    // Each request sets its own deadline in ReadAsync.
    public FishAudioPlugin() : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan }) { }
    internal FishAudioPlugin(HttpClient http, Func<string, FishAudioStreamRequest, CancellationToken, Task<IStreamingSession>>? connectLive = null)
    {
        _http = http;
        _connectLive = connectLive ?? FishAudioStreamingSession.ConnectAsync;
    }

    /// <inheritdoc />
    public string PluginId => "com.typewhisper.fish-audio";
    /// <inheritdoc />
    public string PluginName => "Fish Audio";
    /// <inheritdoc />
    public string PluginVersion => "1.0.0";
    /// <inheritdoc />
    public string ProviderId => "fish-audio";
    /// <inheritdoc />
    public string ProviderDisplayName => PluginName;
    /// <inheritdoc />
    public bool IsConfigured => _host is not null && !string.IsNullOrWhiteSpace(_apiKey);
    /// <inheritdoc />
    public int MaximumAudioUploadBytes => MaximumWavBytes;
    /// <inheritdoc />
    /// <remarks>One model: live dictations use Transcribe Stream 2 in the Live mode.</remarks>
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
    [
        new(FishAudioModels.BatchModelId, FishAudioModels.BatchModelName)
        {
            LanguageCodes = FishAudioModels.Languages, LanguageCount = FishAudioModels.Languages.Count, IsRecommended = true
        }
    ];
    /// <inheritdoc />
    public string? SelectedModelId => FishAudioModels.BatchModelId;
    /// <inheritdoc />
    public bool SupportsTranslation => false;
    /// <inheritdoc />
    /// <remarks>Only the Live mode streams; After recording shows no live preview from Fish Audio, so it costs what the recording costs.</remarks>
    public bool SupportsStreaming => Mode == FishAudioModes.Live;
    /// <inheritdoc />
    public bool SupportsStreamingCompletion => true;
    /// <inheritdoc />
    public bool SupportsStructuredDictionaryTerms => true;
    /// <inheritdoc />
    /// <remarks>Live sessions take the terms as <c>context.terms</c>, so a dictation streams with them.</remarks>
    public bool SupportsDictionaryTerms => true;
    /// <inheritdoc />
    public DictionaryTermsBudget DictionaryTermsBudget => FishAudioKeyterms.Budget;
    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages => FishAudioModels.Languages;
    internal string Mode => FishAudioModes.Normalize(_configuration.Mode);

    /// <inheritdoc />
    public async Task ActivateAsync(IPluginHostServices host)
    {
        var saved = host.GetSetting<Configuration>("configuration") ?? new(FishAudioModes.Live, "api-key");
        var normalized = saved with { Mode = FishAudioModes.Normalize(saved.Mode) };
        var key = normalized.SecretName is null ? null : await host.LoadSecretAsync(normalized.SecretName);
        if (saved != normalized) host.SetSetting("configuration", normalized);
        _configuration = normalized;
        _apiKey = NormalizeKey(key);
        _host = host;
    }

    /// <inheritdoc />
    public Task DeactivateAsync() { _host = null; _apiKey = null; return Task.CompletedTask; }

    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        if (modelId != FishAudioModels.BatchModelId) throw new ArgumentException("Unknown Fish Audio model.", nameof(modelId));
    }

    /// <inheritdoc />
    /// <remarks>A live session takes fewer and shorter terms than Transcribe 2 Pro, so a larger dictionary keeps its terms through the recording.</remarks>
    public bool SupportsStreamingForPrompt(string? prompt) => SupportsStreaming && FishAudioKeyterms.FitLiveSession(FishAudioKeyterms.Terms(prompt));

    /// <inheritdoc />
    /// <remarks>Such a dictation still shows live text; its final text comes from the complete recording with the terms Transcribe 2 Pro takes.</remarks>
    public bool SupportsStreamingPreviewForPrompt(string? prompt) => SupportsStreaming && !SupportsStreamingForPrompt(prompt);

    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) => StartStreamAsync([language], null, ct);
    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct) =>
        StartStreamAsync(languageHints, prompt, ct);

    private async Task<IStreamingSession> StartStreamAsync(IEnumerable<string?> languageHints, string? prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        if (!SupportsStreaming) throw new NotSupportedException("Live transcription is off in the Fish Audio settings.");
        var terms = FishAudioKeyterms.Terms(prompt);
        if (!FishAudioKeyterms.FitLiveSession(terms)) throw new NotSupportedException("These dictionary terms need the complete recording.");
        var request = new FishAudioStreamRequest(FishAudioModels.LanguageCodes(languageHints), terms);
        try { return await _connectLive(key, request, ct).ConfigureAwait(false); }
        catch (FishAudioConfigRejectedException) when (request.Terms.Count > 0)
        {
            // A dictionary term Fish Audio does not take should not cost the live preview.
            _host?.Log(PluginLogLevel.Warning, "Fish Audio refused the live settings with dictionary terms; retrying without them.");
            return await _connectLive(key, request.WithoutTerms(), ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    /// <remarks>Recordings, files and dictations without a live session use Transcribe 2 Pro.</remarks>
    public async Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = RequireKey();
        if (translate) throw new NotSupportedException("Fish Audio does not support native translation.");
        if (wavAudio.Length == 0) throw new ArgumentException("Audio is empty.", nameof(wavAudio));
        var code = FishAudioModels.LanguageCode(language);
        var keyterms = FishAudioKeyterms.Terms(prompt);
        var started = Stopwatch.StartNew();
        try { return Finish(await PostAsync(key, wavAudio, code, keyterms, ct)); }
        catch (PluginRequestException ex) when (ex.HttpStatusCode == 400 && ex.Data[ErrorCodeKey] is "invalid_parameter" && keyterms.Count > 0)
        {
            // A dictionary term Fish Audio does not take fails the whole request; the text without terms is better than none.
            _host?.Log(PluginLogLevel.Warning, "Fish Audio refused the request with dictionary terms; retrying without them.");
            return Finish(await PostAsync(key, wavAudio, code, [], ct));
        }

        PluginTranscriptionResult Finish(JsonDocument response)
        {
            using (response)
            {
                var result = ParseResult(response.RootElement, code);
                _host?.Log(PluginLogLevel.Info, $"Fish Audio returned the transcript with {FishAudioModels.BatchModelId} after {started.ElapsedMilliseconds} ms.");
                return result;
            }
        }
    }

    private async Task<JsonDocument> PostAsync(string key, byte[] wavAudio, string? language, IReadOnlyList<string> keyterms, CancellationToken ct)
    {
        using var request = BatchRequest(key, wavAudio, language, keyterms);
        return await ReadAsync(request, ct);
    }

    /// <summary>
    /// One <c>POST /v1/asr</c> with Transcribe 2 Pro, selected by the <c>model</c> header. <c>diarize=false</c> and
    /// <c>tag_audio_events=false</c> keep speaker markers such as <c>&lt;|speaker:0|&gt;</c> and cues such as
    /// <c>[typing sound]</c> out of the text. Without a language Fish Audio detects it.
    /// </summary>
    internal static HttpRequestMessage BatchRequest(string key, byte[] wavAudio, string? language, IReadOnlyList<string> keyterms)
    {
        var form = new MultipartFormDataContent("TypeWhisper-" + Guid.NewGuid().ToString("N"));
        var audio = new ByteArrayContent(wavAudio);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "audio", "audio.wav");
        if (language is not null) form.Add(Field(language), "language");
        form.Add(Field("false"), "diarize");
        form.Add(Field("false"), "tag_audio_events");
        foreach (var term in keyterms) form.Add(Field(term), "keyterms");
        var request = new HttpRequestMessage(HttpMethod.Post, BatchUrl) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.TryAddWithoutValidation("model", FishAudioModels.BatchModelId);
        return request;
    }

    /// <summary>A plain form field, without the text/plain header StringContent adds.</summary>
    private static StringContent Field(string value)
    {
        var content = new StringContent(value);
        content.Headers.ContentType = null;
        return content;
    }

    /// <summary>
    /// The transcript of a Transcribe 2 Pro response: <c>text</c>, the detected <c>language_code</c> (or the requested
    /// language) and the audio's <c>duration</c>.
    /// </summary>
    internal static PluginTranscriptionResult ParseResult(JsonElement root, string? requestedLanguage)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            throw InvalidResponse();
        var detected = OptionalString(root, "language_code") is { Length: > 0 } code ? code.Trim().Split('-', '_')[0].ToLowerInvariant() : null;
        var duration = root.TryGetProperty("duration", out var seconds) && seconds.ValueKind == JsonValueKind.Number
            && seconds.TryGetDouble(out var value) && double.IsFinite(value) && value >= 0 ? value : 0;
        return new((text.GetString() ?? "").Trim(), detected ?? requestedLanguage, duration, NoSpeechProbability: null);
    }

    /// <summary>
    /// Fish Audio recommends a long client timeout: one request holds the account's concurrency slot until the whole
    /// transcript is ready. Ten minutes of audio take well under this.
    /// </summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(300);

    /// <summary>Sends <paramref name="request"/> with a deadline of <paramref name="timeout"/>; a missed deadline is a timeout failure.</summary>
    private async Task<JsonDocument> ReadAsync(HttpRequestMessage request, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout ?? RequestTimeout);
        try
        {
            using var response = await _http.SendAsync(request, deadline.Token);
            var json = await response.Content.ReadAsStringAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode) throw Rejected((int)response.StatusCode, json, retryAfter: response.Headers.RetryAfter?.Delta);
            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { doc.Dispose(); throw InvalidResponse(); }
            return doc;
        }
        catch (JsonException) { throw InvalidResponse(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new PluginRequestException("Fish Audio request timed out.", PluginRequestFailureKind.Timeout); }
        catch (HttpRequestException) { throw new PluginRequestException("Could not reach Fish Audio.", PluginRequestFailureKind.Network); }
    }

    /// <summary>
    /// The failure for a rejected request or live session. Fish Audio's errors carry a <c>code</c> such as
    /// <c>invalid_parameter</c>, which the message includes; Fish Audio's free-text message is left out, so no request
    /// content reaches logs. 402 means the account has no API credit left and is not retried.
    /// </summary>
    internal static PluginRequestException Rejected(int status, string body, bool live = false, TimeSpan? retryAfter = null)
    {
        var what = live ? "the live session" : "the request";
        var code = ErrorCode(body);
        PluginRequestException failure = status switch
        {
            401 => new("Fish Audio rejected the API key.", PluginRequestFailureKind.Authentication, status),
            403 => new("This Fish Audio API key may not use speech to text.", PluginRequestFailureKind.Permission, status),
            402 => new("Your Fish Audio account has no API credit left. Add credit at fish.audio.",
                PluginRequestFailureKind.RateLimit, status, isTransient: false),
            429 => new("Fish Audio's limit of parallel requests for your account is reached. Try again in a moment.",
                PluginRequestFailureKind.RateLimit, status, retryAfter),
            408 => new($"Fish Audio timed out on {what}.", PluginRequestFailureKind.Timeout, status),
            413 => new("The audio is too large for one Fish Audio request.", PluginRequestFailureKind.RequestTooLarge, status),
            >= 500 => new($"Fish Audio could not process {what}" + (code is null ? "." : $" ({code})."), PluginRequestFailureKind.ServerError, status),
            _ => new($"Fish Audio rejected {what}" + (code is null ? "." : $" ({code})."), PluginRequestFailureKind.InvalidRequest, status)
        };
        failure.Data[ErrorCodeKey] = code;
        return failure;
    }

    /// <summary>The <see cref="Exception.Data"/> key of Fish Audio's error <c>code</c>.</summary>
    internal const string ErrorCodeKey = "FishAudioErrorCode";

    /// <summary>The <c>code</c> of a Fish Audio error body, when it is an identifier.</summary>
    internal static string? ErrorCode(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return OptionalString(doc.RootElement, "code") is { } code && FishAudioStreamingSession.SafeIdentifier().IsMatch(code) ? code : null;
        }
        catch (JsonException) { return null; }
    }

    private string RequireKey() => IsConfigured ? _apiKey! : throw new PluginRequestException("Configure a Fish Audio API key first.", PluginRequestFailureKind.Configuration);
    internal static PluginRequestException InvalidResponse() => new("Fish Audio returned an invalid or incomplete response.", PluginRequestFailureKind.OutputIncomplete);
    private static string? OptionalString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    /// <inheritdoc />
    public void Dispose() { _apiKey = null; _host = null; _http.Dispose(); }
}
