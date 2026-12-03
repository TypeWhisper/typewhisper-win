using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.MicrosoftAi;

/// <summary>Microsoft MAI Transcribe through Azure Speech's LLM speech API, with an optional backup endpoint.</summary>
public sealed partial class MicrosoftAiPlugin : ITranscriptionEnginePlugin, IApiKeyPlugin,
    IPluginProfileSettings, IPluginSettingsActions, IPluginConnectionSettings
{
    /// <summary>
    /// One hour of 16 kHz PCM16 WAV, 115.2 MB. Azure takes up to 250 MB and two hours per request; within an hour a
    /// recording keeps one speaker numbering, as on macOS. The host splits longer audio at quiet points.
    /// </summary>
    internal const int MaximumWavBytes = 44 + 3600 * 16_000 * 2;

    private readonly HttpClient _http;
    private IPluginHostServices? _host;
    private string? _apiKey;
    private string? _backupApiKey;
    private Configuration _configuration = Configuration.Initial;

    /// <summary>All saved settings; the encrypted keys are referenced by name, so every field changes at one commit point.</summary>
    private sealed record Configuration(string Endpoint, string Model, string TranscriptStyle, bool SpeakerDiarizationEnabled,
        string? SecretName, string BackupEndpoint = "", string? BackupSecretName = null)
    {
        internal static Configuration Initial { get; } = new("", MicrosoftAiModels.Default.Id, MicrosoftAiTranscriptStyles.Clean, false, "api-key");
    }

    /// <summary>Creates the provider with its own HTTP transport.</summary>
    // Each request sets its own deadline in ReadAsync.
    public MicrosoftAiPlugin() : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan }) { }
    internal MicrosoftAiPlugin(HttpClient http) => _http = http;

    /// <inheritdoc />
    public string PluginId => "com.typewhisper.microsoft-ai";
    /// <inheritdoc />
    public string PluginName => "Microsoft AI";
    /// <inheritdoc />
    public string PluginVersion => "1.1.0";
    /// <inheritdoc />
    public string ProviderId => "microsoft-ai";
    /// <inheritdoc />
    public string ProviderDisplayName => "Microsoft AI (MAI Transcribe)";
    /// <inheritdoc />
    public bool IsConfigured => _host is not null && _apiKey is not null && MicrosoftAiEndpoint.Normalize(_configuration.Endpoint) is not null;
    /// <inheritdoc />
    public int MaximumAudioUploadBytes => MaximumWavBytes;
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } = [.. MicrosoftAiModels.All.Select(model =>
        new PluginModelInfo(model.Id, model.Name)
        {
            Publisher = "Microsoft", LanguageCodes = model.Languages, LanguageCount = model.Languages.Count,
            IsRecommended = model == MicrosoftAiModels.Default
        })];
    /// <inheritdoc />
    public string? SelectedModelId => Model.Id;
    /// <inheritdoc />
    public bool SupportsTranslation => false;
    /// <inheritdoc />
    /// <remarks>Several hints let MAI detect the language; one hint the model transcribes is sent as the language.</remarks>
    public bool SupportsLanguageHints => true;
    /// <inheritdoc />
    public bool SupportsDictionaryTerms => true;
    /// <inheritdoc />
    public bool SupportsStructuredDictionaryTerms => true;
    /// <inheritdoc />
    public DictionaryTermsBudget DictionaryTermsBudget => Model.Budget;
    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages => Model.Languages;
    internal MicrosoftAiModel Model => MicrosoftAiModels.Find(_configuration.Model) ?? MicrosoftAiModels.Default;

    /// <inheritdoc />
    public async Task ActivateAsync(IPluginHostServices host)
    {
        var stored = host.GetSetting<Configuration>("configuration");
        var saved = stored ?? Legacy(host) ?? Configuration.Initial;
        var normalized = Normalize(saved);
        var key = normalized.SecretName is null ? null : await host.LoadSecretAsync(normalized.SecretName);
        var backupKey = normalized.BackupSecretName is null ? null : await host.LoadSecretAsync(normalized.BackupSecretName);
        if (saved != normalized || stored is null && saved != Configuration.Initial) host.SetSetting("configuration", normalized);
        _configuration = normalized;
        _apiKey = NormalizeKey(key);
        _backupApiKey = NormalizeKey(backupKey);
        _host = host;
    }

    /// <summary>
    /// The settings of the former WPF plugin (1.0.0), which the profile migration copies unchanged: separate keys for
    /// the endpoint, model, style and diarization, and the key as the secret <c>api-key</c>. Null when there are none.
    /// MAI-Transcribe-1.5, which the WPF plugin also offered, becomes the default model in <see cref="Normalize"/>.
    /// </summary>
    private static Configuration? Legacy(IPluginHostServices host)
    {
        var endpoint = host.GetSetting<string>("endpoint");
        var model = host.GetSetting<string>("selectedModel");
        if (string.IsNullOrWhiteSpace(endpoint) && string.IsNullOrWhiteSpace(model)) return null;
        return Configuration.Initial with
        {
            Endpoint = endpoint?.Trim() ?? "",
            Model = model?.Trim() ?? Configuration.Initial.Model,
            TranscriptStyle = host.GetSetting<string>("transcriptStyle")?.Trim().ToLowerInvariant() ?? Configuration.Initial.TranscriptStyle,
            SpeakerDiarizationEnabled = host.GetSetting<bool?>("speakerDiarizationEnabled") ?? false
        };
    }

    /// <summary>A saved configuration with a known model and style; an unknown model falls back to the default.</summary>
    private static Configuration Normalize(Configuration saved) => saved with
    {
        Endpoint = saved.Endpoint ?? "",
        Model = (MicrosoftAiModels.Find(saved.Model) ?? MicrosoftAiModels.Default).Id,
        TranscriptStyle = MicrosoftAiTranscriptStyles.Normalize(saved.TranscriptStyle),
        BackupEndpoint = saved.BackupEndpoint ?? ""
    };

    /// <inheritdoc />
    public Task DeactivateAsync() { _host = null; _apiKey = null; _backupApiKey = null; return Task.CompletedTask; }

    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        var model = MicrosoftAiModels.Find(modelId) ?? throw new ArgumentException("Unknown MAI Transcribe model.", nameof(modelId));
        if (model.Id == _configuration.Model) return;
        Commit(_configuration with { Model = model.Id });
    }

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeAsync(wavAudio, [language], translate, prompt, TranscriptionRequestContext.Purpose == TranscriptionPurpose.Dictation, ct);

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate,
        string? prompt, CancellationToken ct) =>
        TranscribeAsync(wavAudio, languageHints, translate, prompt, TranscriptionRequestContext.Purpose == TranscriptionPurpose.Dictation, ct);

    /// <summary>
    /// Transcribes a recording; <paramref name="dictation"/> says whether the host transcribes a dictation, which leaves
    /// speaker diarization out because dictated text never shows the labels.
    /// </summary>
    internal async Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, IEnumerable<string?> languageHints, bool translate,
        string? prompt, bool dictation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connections = Connections();
        if (translate) throw new NotSupportedException("MAI Transcribe does not support translation.");
        if (wavAudio.Length == 0) throw new ArgumentException("Audio is empty.", nameof(wavAudio));
        var model = Model;
        var request = new MicrosoftAiRequest(model.Id, MicrosoftAiModels.LanguageCode(languageHints, model),
            PluginDictionaryTerms.Clip(PluginDictionaryTerms.ParsePrompt(prompt), model.Budget),
            _configuration.TranscriptStyle, _configuration.SpeakerDiarizationEnabled && !dictation);
        var started = Stopwatch.StartNew();
        var result = await SendToFirstAcceptingAsync(connections, request, wavAudio, ct);
        _host?.Log(PluginLogLevel.Info, $"Microsoft AI returned the transcript with {model.Id} after {started.ElapsedMilliseconds} ms.");
        return result;
    }

    /// <summary>
    /// Sends the request to each endpoint in turn while they refuse it for capacity (429, 408, 5xx, a timeout or a failed
    /// connection) and surfaces the last refusal when none accepts it. Without a backup, the host's retry policy handles it.
    /// </summary>
    private async Task<PluginTranscriptionResult> SendToFirstAcceptingAsync(IReadOnlyList<Connection> connections,
        MicrosoftAiRequest request, byte[] wavAudio, CancellationToken ct)
    {
        for (var index = 0; ; index++)
        {
            try
            {
                using var message = TranscriptionRequest(connections[index], request, wavAudio);
                using var response = await ReadAsync(message, connections[index].Endpoint, ct, RequestTimeout(wavAudio.Length));
                return ParseResult(response.RootElement, request);
            }
            catch (PluginRequestException ex) when (index + 1 < connections.Count && IsRegionRefusal(ex))
            {
                _host?.Log(PluginLogLevel.Warning, $"The Microsoft AI endpoint refused the request ({ex.FailureKind}); sending it to the backup endpoint.");
            }
        }
    }

    /// <summary>Failures that point at the region's capacity rather than the request.</summary>
    internal static bool IsRegionRefusal(PluginRequestException ex) => ex.FailureKind is PluginRequestFailureKind.RateLimit
        or PluginRequestFailureKind.ServerError or PluginRequestFailureKind.Timeout or PluginRequestFailureKind.Network;

    /// <summary>An endpoint and the key that belongs to it.</summary>
    internal sealed record Connection(Uri Endpoint, string Key);

    private IReadOnlyList<Connection> Connections()
    {
        if (!IsConfigured)
            throw new PluginRequestException("Configure an Azure Speech endpoint and API key for Microsoft AI first.", PluginRequestFailureKind.Configuration);
        var primary = new Connection(MicrosoftAiEndpoint.Normalize(_configuration.Endpoint)!, _apiKey!);
        return MicrosoftAiEndpoint.Normalize(_configuration.BackupEndpoint) is { } backup && _backupApiKey is { } backupKey
            ? [primary, new Connection(backup, backupKey)] : [primary];
    }

    /// <summary>What one transcription asks MAI Transcribe for.</summary>
    internal sealed record MicrosoftAiRequest(string Model, string? Language, IReadOnlyList<string> Phrases, string TranscriptStyle, bool Diarization);

    /// <summary>
    /// The <c>definition</c> part: the language (MAI detects it when none is set), MAI Transcribe in enhanced mode with
    /// segment timestamps and the transcript style, speaker diarization, the dictionary terms as a phrase list, and no
    /// profanity filter.
    /// </summary>
    internal static JsonObject Definition(MicrosoftAiRequest request)
    {
        var definition = new JsonObject();
        if (request.Language is not null) definition["locales"] = new JsonArray(request.Language);
        definition["enhancedMode"] = new JsonObject
        {
            ["enabled"] = true,
            ["model"] = request.Model,
            ["modelOptions"] = new JsonObject { ["timestamps"] = "segment", ["transcribeStyle"] = request.TranscriptStyle }
        };
        if (request.Diarization) definition["diarization"] = new JsonObject { ["enabled"] = true };
        if (request.Phrases.Count > 0) definition["phraseList"] = new JsonObject { ["phrases"] = new JsonArray([.. request.Phrases.Select(p => (JsonNode)p)]) };
        definition["profanityFilterMode"] = "None";
        return definition;
    }

    /// <summary>One <c>POST speechtotext/transcriptions:transcribe</c> with the definition and the WAV as multipart form data.</summary>
    internal static HttpRequestMessage TranscriptionRequest(Connection connection, MicrosoftAiRequest request, byte[] wavAudio)
    {
        var form = new MultipartFormDataContent("TypeWhisper-" + Guid.NewGuid().ToString("N"));
        var definition = new StringContent(Definition(request).ToJsonString());
        definition.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        form.Add(definition, "definition");
        var audio = new ByteArrayContent(wavAudio);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(audio, "audio", "audio.wav");
        var message = new HttpRequestMessage(HttpMethod.Post, MicrosoftAiEndpoint.TranscriptionUri(connection.Endpoint)) { Content = form };
        message.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", connection.Key);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return message;
    }

    /// <summary>
    /// The transcript of a response. With speaker diarization each phrase becomes a line such as <c>Speaker 1: …</c>;
    /// otherwise the combined phrases make up the text. Segments carry the phrase timestamps, the language is the first
    /// phrase's locale, or the requested language.
    /// </summary>
    internal static PluginTranscriptionResult ParseResult(JsonElement root, MicrosoftAiRequest request)
    {
        if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        var hasCombined = root.TryGetProperty("combinedPhrases", out var combined) && combined.ValueKind == JsonValueKind.Array;
        var hasPhrases = root.TryGetProperty("phrases", out var phrases) && phrases.ValueKind == JsonValueKind.Array;
        if (!hasCombined && !hasPhrases) throw InvalidResponse();

        var segments = new List<PluginTranscriptionSegment>();
        string? detected = null;
        var labelled = false;
        if (hasPhrases)
        {
            foreach (var phrase in phrases.EnumerateArray())
            {
                var text = OptionalString(phrase, "text")?.Trim();
                if (string.IsNullOrEmpty(text)) continue;
                detected ??= OptionalString(phrase, "locale") is { Length: > 0 } locale ? locale.Trim().Split('-', '_')[0].ToLowerInvariant() : null;
                if (request.Diarization && SpeakerLabel(phrase) is { } speaker) { text = speaker + ": " + text; labelled = true; }
                var start = Milliseconds(phrase, "offsetMilliseconds") / 1000;
                segments.Add(new(text, start, start + Milliseconds(phrase, "durationMilliseconds") / 1000));
            }
        }
        var combinedText = hasCombined
            ? string.Join("\n", combined.EnumerateArray().Select(item => OptionalString(item, "text")?.Trim()).Where(t => !string.IsNullOrEmpty(t)))
            : "";
        var transcript = labelled ? string.Join("\n", segments.Select(s => s.Text))
            : combinedText.Length > 0 ? combinedText : string.Join(" ", segments.Select(s => s.Text));
        var duration = Math.Max(Milliseconds(root, "durationMilliseconds") / 1000, segments.Count > 0 ? segments.Max(s => s.End) : 0);
        return new(transcript, detected ?? request.Language, duration, NoSpeechProbability: null) { Segments = segments };
    }

    /// <summary>The label of a phrase's speaker, as on macOS: <c>Speaker 1</c> for <c>1</c>; none for an unknown speaker.</summary>
    private static string? SpeakerLabel(JsonElement phrase)
    {
        if (!phrase.TryGetProperty("speaker", out var field)) return null;
        var value = field.ValueKind switch
        {
            JsonValueKind.String => field.GetString()?.Trim(),
            JsonValueKind.Number when field.TryGetInt64(out var number) => number.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
        if (string.IsNullOrEmpty(value) || value.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return null;
        if (value.Length > 64) value = value[..64];
        return value.Contains("speaker", StringComparison.OrdinalIgnoreCase) ? value : "Speaker " + value;
    }

    private static double Milliseconds(JsonElement element, string name) =>
        element.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var value)
        && double.IsFinite(value) && value > 0 ? value : 0;

    /// <summary>Three minutes plus one second for every 250 KB, so an hour of WAV on a slow upload still fits.</summary>
    internal static TimeSpan RequestTimeout(int bytes) => TimeSpan.FromSeconds(180 + bytes / 250_000.0);

    /// <summary>Sends <paramref name="request"/> with a deadline of <paramref name="timeout"/>; a missed deadline is a timeout failure.</summary>
    private async Task<JsonDocument> ReadAsync(HttpRequestMessage request, Uri endpoint, CancellationToken ct, TimeSpan timeout)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await _http.SendAsync(request, deadline.Token);
            var json = await response.Content.ReadAsStringAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!response.IsSuccessStatusCode) throw Rejected((int)response.StatusCode, json, endpoint, RetryAfter(response));
            var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) { doc.Dispose(); throw InvalidResponse(); }
            return doc;
        }
        catch (JsonException) { throw InvalidResponse(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new PluginRequestException("Azure Speech did not answer in time.", PluginRequestFailureKind.Timeout); }
        catch (HttpRequestException) { throw new PluginRequestException("Could not reach the Azure Speech endpoint.", PluginRequestFailureKind.Network); }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var delay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } at ? at - DateTimeOffset.UtcNow : null);
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    /// <summary>
    /// The failure for a rejected request. Azure's error <c>code</c> is included when it is an identifier; Azure's free-text
    /// message is left out, so no request content reaches logs. A 400 about enhanced mode names the regions that offer MAI
    /// Transcribe.
    /// </summary>
    internal static PluginRequestException Rejected(int status, string body, Uri endpoint, TimeSpan? retryAfter = null)
    {
        var (code, message) = ErrorDetails(body);
        return status switch
        {
            401 => new("Azure Speech rejected the API key. Check that the key belongs to this endpoint's resource.", PluginRequestFailureKind.Authentication, status),
            403 => new("This Azure Speech resource may not use MAI Transcribe.", PluginRequestFailureKind.Permission, status),
            408 => new("Azure Speech timed out on the request.", PluginRequestFailureKind.Timeout, status),
            413 => new("The audio is too large for one Azure Speech request.", PluginRequestFailureKind.RequestTooLarge, status),
            429 => new("The Azure Speech resource's rate limit is reached. Try again in a moment.", PluginRequestFailureKind.RateLimit, status, retryAfter),
            400 when message?.Contains("enhanced mode", StringComparison.OrdinalIgnoreCase) == true =>
                new(RegionMessage(endpoint), PluginRequestFailureKind.InvalidRequest, status),
            >= 500 => new("Azure Speech could not process the request" + (code is null ? "." : $" ({code})."), PluginRequestFailureKind.ServerError, status),
            _ => new("Azure Speech rejected the request" + (code is null ? "." : $" ({code})."), PluginRequestFailureKind.InvalidRequest, status)
        };
    }

    /// <summary>Why MAI Transcribe refused the endpoint, with the regions that offer it.</summary>
    internal static string RegionMessage(Uri endpoint)
    {
        var regions = string.Join(", ", MicrosoftAiEndpoint.SupportedRegions);
        return MicrosoftAiEndpoint.UnsupportedRegion(endpoint) is { } region
            ? $"MAI Transcribe is not available in the Azure region {region}. Use a Speech resource in one of these regions: {regions}."
            : $"This Azure Speech resource cannot use MAI Transcribe. Use a Speech resource in one of these regions: {regions}.";
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex SafeIdentifier();

    /// <summary>
    /// Azure's error <c>code</c> when it is an identifier, and its message for classification only. Errors come as
    /// <c>{"error":{"code","message"}}</c>, as <c>{"code","message"}</c>, or as text with the JSON at its end, such as
    /// <c>MAI service returned an error: BadRequest - {"error":{…}}</c>.
    /// </summary>
    private static (string? Code, string? Message) ErrorDetails(string body)
    {
        try
        {
            var start = body.IndexOf('{');
            using var doc = JsonDocument.Parse(start > 0 ? body[start..] : body);
            var error = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var nested)
                && nested.ValueKind == JsonValueKind.Object ? nested : doc.RootElement;
            var code = OptionalString(error, "code") is { } value && SafeIdentifier().IsMatch(value) ? value : null;
            return (code, OptionalString(error, "message") ?? OptionalString(doc.RootElement, "message"));
        }
        catch (JsonException) { return (null, body.Length > 4096 ? body[..4096] : body); }
    }

    internal static PluginRequestException InvalidResponse() => new("Azure Speech returned an invalid or incomplete response.", PluginRequestFailureKind.OutputIncomplete);
    private static string? OptionalString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    /// <inheritdoc />
    public void Dispose() { _apiKey = null; _backupApiKey = null; _host = null; _http.Dispose(); }
}

/// <summary>MAI Transcribe's transcript styles: clean leaves out filler words and repetitions, verbatim keeps them.</summary>
internal static class MicrosoftAiTranscriptStyles
{
    internal const string Clean = "clean";
    internal const string Verbatim = "verbatim";
    internal static readonly IReadOnlyList<string> All = [Clean, Verbatim];
    internal static string Normalize(string? value) => value is Verbatim ? Verbatim : Clean;
}
