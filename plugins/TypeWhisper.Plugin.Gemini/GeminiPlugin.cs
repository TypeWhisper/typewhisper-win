// Independent port of Windows Gemini at 4db8f6ac.
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Gemini;

/// <summary>
/// Provides Gemini language-model and transcription capabilities.
/// </summary>
public sealed partial class GeminiPlugin :
    ITranscriptionEnginePlugin,
    ILlmProviderPlugin,
    ILlmRequestHedgingSupport, IApiKeyPlugin, IPluginTextSettings, IPluginSettingsActions
{
    private const string NativeBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    private const string OpenAiBaseUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
    private const string ApiKeySecretName = "api-key";
    private const string FetchedLlmModelsSettingName = "fetchedLlmModels.v2";
    private const string FetchedTranscriptionModelsSettingName = "fetchedTranscriptionModels.v1";
    private const string ModelCatalogFetchedAtSettingName = "modelCatalogFetchedAtUtc";
    private const string SelectedTranscriptionModelSettingName = "selectedTranscriptionModel";
    private const string TranscriptionModeSettingName = "transcriptionMode";
    private const string PluginVersionValue = "1.4.2";
    private const string SmartModeSettingValue = "smart";
    private const string VerbatimModeSettingValue = "verbatim";

    internal const string DefaultModel = "gemini-flash-lite-latest";
    internal const string DefaultTranscriptionModel = "gemini-transcribe-1";
    internal const string DefaultLiveTranscriptionModel = "gemini-transcribe-live-1";
    private const string NumberedTranscriptionModelPrefix = "gemini-transcribe-";

    private static readonly IReadOnlyList<PluginModelInfo> FallbackLlmModels =
    [
        new(DefaultModel, "Gemini Flash Lite Latest") { IsRecommended = true },
        new("gemini-flash-latest", "Gemini Flash Latest"),
        new("gemini-pro-latest", "Gemini Pro Latest"),
    ];

    private static readonly IReadOnlyList<GeminiFetchedTranscriptionModel> FallbackTranscriptionModels =
    [
        new(
            DefaultTranscriptionModel,
            "Gemini Transcribe 1",
            DefaultLiveTranscriptionModel),
        new(
            "gemini-3.5-transcribe",
            "Gemini 3.5 Transcribe",
            "gemini-3.5-transcribe-live"),
    ];

    private static readonly string[] ExcludedLlmModelTokens =
    [
        "embedding",
        "-image",
        "tts",
        "live",
        "audio",
        "transcribe",
        "robotics",
        "computer-use",
        "deep-research",
        "omni",
    ];

    private static readonly DictionaryTermsBudget DictionaryBudget = new(
        MaxTerms: 100,
        MaxTotalChars: 4_000);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _httpClient;
    internal delegate Task<IStreamingSession> StreamConnector(string key, string model, IReadOnlyList<string> languages,
        IReadOnlyList<string> vocabulary, GeminiTranscriptionMode mode, CancellationToken ct);
    private readonly StreamConnector _connectStream;
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private readonly ModelCatalogAutoRefresh _modelRefresh;
    private IPluginHostServices? _host;
    private string? _apiKey;
    private List<GeminiFetchedModel> _fetchedLlmModels = [];
    private List<GeminiFetchedTranscriptionModel> _fetchedTranscriptionModels = [];
    private DateTimeOffset? _modelCatalogFetchedAt;
    // The saved choice. It stays when a model list lacks it and applies again once a list offers it.
    private string? _preferredTranscriptionModelId;
    private GeminiTranscriptionMode _transcriptionMode = GeminiTranscriptionMode.Smart;

    /// <summary>
    /// Initializes a new instance of the Gemini plugin.
    /// </summary>
    public GeminiPlugin()
        : this(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(15) },
            refreshModelsAutomatically: ModelCatalogAutoRefresh.AllowedInThisProcess)
    {
    }

    // Tests keep the background model list refresh off unless they opt in, so they never reach Gemini.
    internal GeminiPlugin(
        HttpClient httpClient,
        StreamConnector? connectStream = null,
        bool refreshModelsAutomatically = false,
        TimeProvider? clock = null)
    {
        _httpClient = httpClient;
        _connectStream = connectStream ?? (async (key, model, languages, vocabulary, mode, ct) =>
            await GeminiStreamingSession.ConnectAsync(key, model, languages, vocabulary, mode, ct));
        _modelRefresh = new ModelCatalogAutoRefresh(refreshModelsAutomatically, clock);
    }

    /// <inheritdoc />
    public bool SupportsRequestHedging => true;

    // ITypeWhisperPlugin

    /// <inheritdoc />
    public string PluginId => "com.typewhisper.gemini";

    /// <inheritdoc />
    public string PluginName => "Google Gemini";

    /// <inheritdoc />
    public string PluginVersion => PluginVersionValue;

    /// <inheritdoc />
    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        _apiKey = NormalizeApiKey(await host.LoadSecretAsync(ApiKeySecretName));
        _fetchedLlmModels = NormalizeFetchedLlmModels(
            host.GetSetting<List<GeminiFetchedModel>>(FetchedLlmModelsSettingName) ?? []);
        _fetchedTranscriptionModels = NormalizeFetchedTranscriptionModels(
            host.GetSetting<List<GeminiFetchedTranscriptionModel>>(FetchedTranscriptionModelsSettingName) ?? []);
        _modelCatalogFetchedAt = LoadCatalogFetchedAt(host);
        _transcriptionMode = ParseTranscriptionMode(
            host.GetSetting<string>(TranscriptionModeSettingName));
        _preferredTranscriptionModelId = TryNormalizeModelId(
            host.GetSetting<string>(SelectedTranscriptionModelSettingName), out var savedTranscriptionModel)
                ? savedTranscriptionModel
                : null;
        var options = host.GetSetting<LlmOptions>("llmOptions") ?? new();
        _llmOptions = options with
        {
            TemperatureMode = options.TemperatureMode == "custom" ? "custom" : "providerDefault",
            Temperature = double.IsFinite(options.Temperature) ? Math.Clamp(options.Temperature, 0, 2) : 0.3
        };

        host.Log(
            PluginLogLevel.Info,
            $"Activated (configured={HasApiKey}, llmModels={_fetchedLlmModels.Count}, " +
            $"transcriptionModels={_fetchedTranscriptionModels.Count})");
        StartModelCatalogRefreshIfStale();
        // The app often runs for days without activating plugins again, so an active plugin checks every hour.
        _modelRefresh.StartRechecks(RecheckModelCatalog);
    }

    /// <inheritdoc />
    public async Task DeactivateAsync()
    {
        // Under the gate, so an hourly check on a timer thread either started its refresh before this cancels
        // it, or finds the plugin deactivated.
        await _configurationGate.WaitAsync();
        try
        {
            _modelRefresh.StopRechecks();
            _modelRefresh.Cancel();
            _host = null;
            _apiKey = null;
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    // ITranscriptionEnginePlugin

    /// <inheritdoc />
    public string ProviderId => "gemini";

    /// <summary>Gemini transcription consumes ordered language hints in its audio prompt.</summary>
    public bool SupportsLanguageHints => true;

    /// <inheritdoc />
    public string ProviderDisplayName => "Google Gemini";

    /// <inheritdoc />
    public bool IsConfigured => HasApiKey && SelectedTranscriptionModel is not null;

    bool IApiKeyPlugin.IsConfigured => HasApiKey;

    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels
    {
        get
        {
            var models = AvailableTranscriptionModels;
            var defaultId = ResolveDefaultTranscriptionModelId(models);
            return models
                .OrderByDescending(model => string.Equals(
                    model.Id,
                    defaultId,
                    StringComparison.OrdinalIgnoreCase))
                .ThenBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .Select(model => new PluginModelInfo(
                    model.Id,
                    model.DisplayName ?? FormatModelDisplayName(model.Id))
                {
                    IsRecommended = string.Equals(
                        model.Id,
                        defaultId,
                        StringComparison.OrdinalIgnoreCase),
                    LanguageCount = SupportedLanguages.Count,
                })
                .ToList();
        }
    }

    /// <inheritdoc />
    public string? SelectedModelId => SelectedTranscriptionModel?.Id;

    /// <inheritdoc />
    public bool SupportsTranslation => false;

    /// <inheritdoc />
    public bool SupportsStreaming => SelectedTranscriptionModel?.LiveModelId is not null;

    /// <inheritdoc />
    public bool SupportsStreamingCompletion => SupportsStreaming;

    /// <inheritdoc />
    public bool SupportsStructuredDictionaryTerms => true;

    /// <inheritdoc />
    public bool SupportsDictionaryTerms => true;

    /// <inheritdoc />
    public DictionaryTermsBudget DictionaryTermsBudget => DictionaryBudget;

    /// <inheritdoc />
    public bool SupportsStreamingForPrompt(string? prompt) =>
        SupportsStreaming;

    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        // Hosts that predate SelectModelAsync call this member and still block on the gate.
        _configurationGate.Wait();
        try { SelectModelCore(modelId); }
        finally { _configurationGate.Release(); }
    }

    // Implemented implicitly: an explicit interface implementation would reference a member older SDKs lack and fail to load there.
    /// <inheritdoc />
    public async Task SelectModelAsync(string modelId, CancellationToken ct)
    {
        await _configurationGate.WaitAsync(ct);
        try { SelectModelCore(modelId); }
        finally { _configurationGate.Release(); }
    }

    private void SelectModelCore(string modelId)
    {
        var normalized = NormalizeModelId(modelId);
        if (AvailableTranscriptionModels.All(model =>
            !string.Equals(model.Id, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"Unknown transcription model: {modelId}", nameof(modelId));
        }

        if (string.Equals(
            _preferredTranscriptionModelId,
            normalized,
            StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _host?.SetSetting(SelectedTranscriptionModelSettingName, normalized);
        _preferredTranscriptionModelId = normalized;
        _host?.NotifyCapabilitiesChanged();
    }

    /// <inheritdoc />
    public Task PrepareConnectionAsync(CancellationToken ct) => IsConfigured ? ConnectionWarmup.OpenAsync(_httpClient, NativeBaseUrl, ct) : Task.CompletedTask;

    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken ct) =>
        TranscribeWithLanguageHintsAsync(
            wavAudio,
            NormalizeLanguage(language) is { } normalizedLanguage ? [normalizedLanguage] : [],
            translate,
            prompt,
            ct);

    /// <inheritdoc />
    public async Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        if (translate)
            throw new InvalidOperationException("Gemini Transcribe does not support translation.");
        if (!IsConfigured || SelectedTranscriptionModel is not { } model)
        {
            throw new PluginRequestException(
                "API key and transcription model required",
                PluginRequestFailureKind.Configuration);
        }

        return await GeminiTranscriptionClient.TranscribeAsync(
            _httpClient,
            NativeBaseUrl,
            _apiKey!,
            model.Id,
            wavAudio,
            NormalizeLanguageHints(languageHints),
            ExtractVocabulary(prompt),
            _transcriptionMode,
            (level, message) => _host?.Log(level, message),
            ct,
            MaxInlineAudioBytes);
    }

    /// <summary>Recordings up to this size go inline; tests lower it to reach the upload path.</summary>
    internal int MaxInlineAudioBytes { get; init; } = GeminiTranscriptionClient.MaxInlineAudioBytes;

    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAsync(
            NormalizeLanguage(language) is { } normalizedLanguage ? [normalizedLanguage] : [],
            ct);

    /// <inheritdoc />
    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
        IReadOnlyList<string> languageHints,
        CancellationToken ct) => StartStreamingWithLanguageHintsAndPromptAsync(languageHints, null, ct);

    /// <inheritdoc />
    public async Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct)
    {
        if (!IsConfigured)
        {
            throw new PluginRequestException(
                "API key not configured",
                PluginRequestFailureKind.Configuration);
        }

        if (SelectedTranscriptionModel?.LiveModelId is not { } liveModelId)
            throw new NotSupportedException("The selected Gemini transcription model does not support live streaming.");

        ct.ThrowIfCancellationRequested();
        return await _connectStream(
            _apiKey!,
            liveModelId,
            NormalizeLanguageHints(languageHints),
            ExtractVocabulary(prompt),
            _transcriptionMode,
            ct);
    }

    // ILlmProviderPlugin

    /// <inheritdoc />
    public string ProviderName => "Google Gemini";

    /// <inheritdoc />
    public bool IsAvailable => HasApiKey && SupportedModels.Count > 0;

    private bool HasApiKey => !string.IsNullOrEmpty(_apiKey);

    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> SupportedModels
    {
        get
        {
            if (_fetchedLlmModels.Count == 0)
                return _modelCatalogFetchedAt is null ? FallbackLlmModels : [];

            var defaultModelId = ResolveDefaultLlmModelId(_fetchedLlmModels);
            return _fetchedLlmModels
                .OrderByDescending(model => string.Equals(
                    model.Id,
                    defaultModelId,
                    StringComparison.OrdinalIgnoreCase))
                .ThenBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .Select(model => new PluginModelInfo(model.Id, model.DisplayName ?? FormatModelDisplayName(model.Id))
                {
                    IsRecommended = string.Equals(
                        model.Id,
                        defaultModelId,
                        StringComparison.OrdinalIgnoreCase),
                })
                .ToList();
        }
    }

    /// <inheritdoc />
    public async Task<string> ProcessAsync(
        string systemPrompt,
        string userText,
        string model,
        CancellationToken ct)
    {
        if (!IsAvailable)
        {
            throw new PluginRequestException(
                "API key not configured",
                PluginRequestFailureKind.Configuration);
        }

        var modelId = string.IsNullOrWhiteSpace(model)
            ? SelectedLlmModel
            : NormalizeModelId(model);
        if (!IsCompatibleChatModelId(modelId)) throw new ArgumentException("Invalid Gemini text model.", nameof(model));
        return await SendChatCompletionAsync(modelId, systemPrompt, userText, ct);
    }

    // Settings and model catalog management

    internal string? ApiKey => _apiKey;
    internal IPluginLocalization? Loc => _host?.Localization;
    internal IReadOnlyList<GeminiFetchedModel> FetchedLlmModels => _fetchedLlmModels;
    internal IReadOnlyList<GeminiFetchedTranscriptionModel> FetchedTranscriptionModels =>
        _fetchedTranscriptionModels;
    internal DateTimeOffset? ModelCatalogFetchedAt => _modelCatalogFetchedAt;
    internal GeminiTranscriptionMode TranscriptionMode => _transcriptionMode;

    /// <summary>True when the saved catalog has no fetch date, is a day old or is dated in the future.</summary>
    internal bool IsModelCatalogStale => _modelRefresh.IsStale(_modelCatalogFetchedAt);

    /// <summary>The running or last background model list refresh. Tests await it.</summary>
    internal Task ModelCatalogRefreshTask => _modelRefresh.Current;

    internal bool RefreshesModelsAutomatically => _modelRefresh.Enabled;

    /// <inheritdoc />
    public async Task SetApiKeyAsync(string apiKey)
    {
        await _configurationGate.WaitAsync();
        try
        {
            var normalized = NormalizeApiKey(apiKey);
            var previousApiKey = _apiKey;
            var wasAvailable = IsAvailable;
            var changed = !string.Equals(previousApiKey, normalized, StringComparison.Ordinal);
            if (!changed)
                return;

            var previousLlmModels = _fetchedLlmModels;
            var previousTranscriptionModels = _fetchedTranscriptionModels;
            var previousFetchedAt = _modelCatalogFetchedAt;
            var catalogChanged = previousLlmModels.Count > 0
                || previousTranscriptionModels.Count > 0
                || previousFetchedAt is not null;

            if (_host is not null)
            {
                var secretPersisted = false;
                try
                {
                    await PersistApiKeyAsync(_host, normalized);
                    secretPersisted = true;
                    if (catalogChanged)
                    {
                        PersistCatalogSettings(
                            _host,
                            llmModels: [],
                            transcriptionModels: [],
                            fetchedAt: null);
                    }
                }
                catch (Exception writeException)
                {
                    var rollbackFailures = new List<Exception>();
                    if (secretPersisted)
                    {
                        try { await PersistApiKeyAsync(_host, previousApiKey); }
                        catch (Exception rollbackException) { rollbackFailures.Add(rollbackException); }
                    }

                    if (catalogChanged)
                    {
                        try
                        {
                            PersistCatalogSettings(
                                _host,
                                previousLlmModels,
                                previousTranscriptionModels,
                                previousFetchedAt);
                        }
                        catch (Exception rollbackException)
                        {
                            rollbackFailures.Add(rollbackException);
                        }
                    }

                    if (rollbackFailures.Count > 0)
                    {
                        throw new InvalidOperationException(
                            "Failed to persist the API key and restore the previous state.",
                            new AggregateException([writeException, .. rollbackFailures]));
                    }

                    throw;
                }
            }

            // A refresh still loading the previous account's catalog must not apply it. The catalog is
            // dropped because another account can see other models; the saved model choices stay and
            // apply again once the new account's catalog offers them.
            _modelRefresh.Cancel();
            _apiKey = normalized;
            _fetchedLlmModels = [];
            _fetchedTranscriptionModels = [];
            _modelCatalogFetchedAt = null;

            if (_host is not null && (wasAvailable != IsAvailable || catalogChanged))
                _host.NotifyCapabilitiesChanged();

            StartModelCatalogRefreshIfStale();
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    internal void SetTranscriptionMode(GeminiTranscriptionMode mode)
    {
        if (_transcriptionMode == mode)
            return;

        _host?.SetSetting(TranscriptionModeSettingName, FormatTranscriptionMode(mode));
        _transcriptionMode = mode;
    }

    internal Task<GeminiModelCatalog?> FetchModelCatalogAsync(CancellationToken ct = default) =>
        FetchModelCatalogAsync(_apiKey, ct);

    private async Task<GeminiModelCatalog?> FetchModelCatalogAsync(string? apiKey, CancellationToken ct)
    {
        if (apiKey is null)
            return null;

        try
        {
            var nativeModels = new List<GeminiNativeModel>();
            var seenPageTokens = new HashSet<string>(StringComparer.Ordinal);
            string? pageToken = null;
            const int maxPageCount = 100;
            var pageCount = 0;
            do
            {
                pageCount++;
                var url = $"{NativeBaseUrl}/models?pageSize=1000";
                if (!string.IsNullOrWhiteSpace(pageToken))
                    url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

                using var request = CreateNativeRequest(HttpMethod.Get, url, apiKey);
                using var response = await _httpClient.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    _host?.Log(
                        PluginLogLevel.Warning,
                        $"Model catalog request failed with HTTP status {(int)response.StatusCode}.");
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync(ct);
                var page = JsonSerializer.Deserialize<GeminiNativeModelsResponse>(json, JsonOptions);
                if (page?.Models is null)
                {
                    _host?.Log(
                        PluginLogLevel.Warning,
                        "Model catalog response did not contain a models array.");
                    return null;
                }

                nativeModels.AddRange(page.Models.OfType<GeminiNativeModel>());
                var nextPageToken = string.IsNullOrWhiteSpace(page.NextPageToken)
                    ? null
                    : page.NextPageToken;

                if (nextPageToken is not null && !seenPageTokens.Add(nextPageToken))
                {
                    _host?.Log(
                        PluginLogLevel.Warning,
                        "Model catalog pagination returned a repeated page token.");
                    return null;
                }

                pageToken = nextPageToken;
            }
            while (pageToken is not null && pageCount < maxPageCount);

            if (pageToken is not null)
            {
                _host?.Log(
                    PluginLogLevel.Warning,
                    $"Model catalog pagination exceeded {maxPageCount} pages.");
                return null;
            }

            if (!string.Equals(_apiKey, apiKey, StringComparison.Ordinal))
            {
                _host?.Log(
                    PluginLogLevel.Debug,
                    "Discarded a model catalog fetched for a previous API key.");
                return null;
            }

            return new GeminiModelCatalog(
                NormalizeFetchedLlmModels(nativeModels),
                NormalizeFetchedTranscriptionModels(nativeModels),
                _modelRefresh.UtcNow);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            _host?.Log(PluginLogLevel.Warning, "Model catalog request timed out.");
            return null;
        }
        catch (OperationCanceledException)
        {
            _host?.Log(PluginLogLevel.Debug, "Model catalog request was canceled by the caller.");
            throw;
        }
        catch (HttpRequestException ex)
        {
            _host?.Log(PluginLogLevel.Warning, $"Model catalog request failed with {ex.GetType().Name}.");
            return null;
        }
        catch (JsonException ex)
        {
            _host?.Log(PluginLogLevel.Warning, $"Model catalog parsing failed with {ex.GetType().Name}.");
            return null;
        }
        catch (InvalidOperationException ex)
        {
            _host?.Log(PluginLogLevel.Warning, $"Model catalog request failed with {ex.GetType().Name}.");
            return null;
        }
    }

    internal async Task<List<GeminiFetchedModel>?> FetchLlmModelsAsync(CancellationToken ct = default) =>
        (await FetchModelCatalogAsync(ct))?.LlmModels.ToList();

    internal Task<bool> SetFetchedModelCatalogAsync(
        GeminiModelCatalog catalog,
        string? expectedApiKey = null) =>
        ApplyModelCatalogAsync(catalog, expectedApiKey, automatic: false, CancellationToken.None);

    /// <summary>
    /// Saves a fetched catalog with its fetch date. The saved model choices stay even when the catalog lacks
    /// them, so a model that returns later applies again.
    /// </summary>
    private async Task<bool> ApplyModelCatalogAsync(
        GeminiModelCatalog catalog,
        string? expectedApiKey,
        bool automatic,
        CancellationToken refreshToken)
    {
        var normalizedLlmModels = NormalizeFetchedLlmModels(catalog.LlmModels);
        var normalizedTranscriptionModels = NormalizeFetchedTranscriptionModels(
            catalog.TranscriptionModels);
        var normalizedFetchedAt = catalog.FetchedAtUtc.ToUniversalTime();

        await _configurationGate.WaitAsync(refreshToken);
        try
        {
            // Checked under the gate that guards the key: deactivation and a key change cancel the
            // background refresh before they change anything, so a cancelled result arrived too late.
            if (automatic && (refreshToken.IsCancellationRequested || _host is null))
                return false;

            if (expectedApiKey is not null
                && !string.Equals(_apiKey, expectedApiKey, StringComparison.Ordinal))
            {
                _host?.Log(
                    PluginLogLevel.Debug,
                    "Discarded a model catalog fetched for a previous API key.");
                return false;
            }

            if (automatic && SwitchesOffACapability(normalizedLlmModels, normalizedTranscriptionModels))
            {
                _host?.Log(
                    PluginLogLevel.Warning,
                    "Gemini listed no text or no transcription models. Keeping the current model list.");
                return false;
            }

            var previousSelectedModelId = SelectedTranscriptionModel?.Id;
            var catalogsChanged = _modelCatalogFetchedAt is null
                || !ModelCatalogsEqual(_fetchedLlmModels, normalizedLlmModels)
                || !TranscriptionModelCatalogsEqual(
                    _fetchedTranscriptionModels,
                    normalizedTranscriptionModels);

            var host = _host;
            if (host is not null)
            {
                var previousLlmModels = _fetchedLlmModels;
                var previousTranscriptionModels = _fetchedTranscriptionModels;
                var previousFetchedAt = _modelCatalogFetchedAt;
                try
                {
                    PersistCatalogSettings(
                        host,
                        normalizedLlmModels,
                        normalizedTranscriptionModels,
                        normalizedFetchedAt);
                }
                catch (Exception writeException)
                {
                    try
                    {
                        PersistCatalogSettings(
                            host,
                            previousLlmModels,
                            previousTranscriptionModels,
                            previousFetchedAt);
                    }
                    catch (Exception rollbackException)
                    {
                        throw new InvalidOperationException(
                            "Failed to persist the model catalog and restore the previous value.",
                            new AggregateException(writeException, rollbackException));
                    }

                    throw;
                }
            }

            _fetchedLlmModels = normalizedLlmModels;
            _fetchedTranscriptionModels = normalizedTranscriptionModels;
            _modelCatalogFetchedAt = normalizedFetchedAt;

            var selectionChanged = !string.Equals(
                previousSelectedModelId,
                SelectedTranscriptionModel?.Id,
                StringComparison.OrdinalIgnoreCase);
            if (catalogsChanged || selectionChanged)
                host?.NotifyCapabilitiesChanged();
            return true;
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    /// <summary>
    /// A catalog that lacks every text or every transcription model a saved catalog had would switch that
    /// capability off. The button applies such a catalog on purpose; the background refresh keeps the saved
    /// one, because a short or broken listing must not disable a provider that worked a moment ago. The
    /// built-in lists prove nothing about the account, so a first catalog applies as listed, for example for
    /// an account without transcription models. A catalog without any model is always refused.
    /// </summary>
    private bool SwitchesOffACapability(
        IReadOnlyList<GeminiFetchedModel> llmModels,
        IReadOnlyList<GeminiFetchedTranscriptionModel> transcriptionModels) =>
        (llmModels.Count == 0 && transcriptionModels.Count == 0)
        || (llmModels.Count == 0 && _fetchedLlmModels.Count > 0)
        || (transcriptionModels.Count == 0 && _fetchedTranscriptionModels.Count > 0);

    /// <summary>
    /// Gemini renames and retires models. Reloading the catalog once a day drops a retired model instead of
    /// failing every request with HTTP 404.
    /// </summary>
    private void StartModelCatalogRefreshIfStale()
    {
        if (_host is not { } host || _apiKey is not { } apiKey || !_modelRefresh.IsStale(_modelCatalogFetchedAt))
            return;

        _modelRefresh.Start(
            ct => RefreshModelCatalogInBackgroundAsync(apiKey, ct),
            ex => host.Log(
                PluginLogLevel.Warning,
                $"Gemini model list refresh failed with {ex.GetType().Name}. Keeping the current model list."));
    }

    /// <summary>
    /// The hourly check. It runs on a timer thread, so it reads the key, host and catalog date under the gate that
    /// a key change and deactivation hold while they change them; otherwise it could refresh with a replaced key
    /// or after deactivation. While the gate is busy the check is skipped, and the next one follows an hour later.
    /// </summary>
    private void RecheckModelCatalog()
    {
        if (!_configurationGate.Wait(0))
            return;

        try
        {
            // A key change can start a refresh after the helper checked for one; that refresh keeps running.
            if (_modelRefresh.Current.IsCompleted)
                StartModelCatalogRefreshIfStale();
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    private async Task RefreshModelCatalogInBackgroundAsync(string apiKey, CancellationToken ct)
    {
        var catalog = await FetchModelCatalogAsync(apiKey, ct);
        ct.ThrowIfCancellationRequested();
        if (catalog is null)
        {
            // The fetch already logged why; a request for a replaced key ends here as well.
            _host?.Log(PluginLogLevel.Warning, "Keeping the current Gemini model list.");
            return;
        }

        await ApplyModelCatalogAsync(catalog, apiKey, automatic: true, ct);
    }

    internal async Task<bool> SetFetchedLlmModelsAsync(
        IEnumerable<GeminiFetchedModel> models,
        string? expectedApiKey = null)
    {
        var catalog = new GeminiModelCatalog(
            models.ToList(),
            _fetchedTranscriptionModels,
            _modelRefresh.UtcNow);
        return await SetFetchedModelCatalogAsync(catalog, expectedApiKey);
    }

    internal async Task<bool> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        var normalized = NormalizeApiKey(apiKey);
        if (normalized is null)
            return false;

        using var request = CreateNativeRequest(
            HttpMethod.Get,
            $"{NativeBaseUrl}/models?pageSize=1",
            normalized);
        try
        {
            using var response = await _httpClient.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool IsCompatibleChatModelId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var normalized = NormalizeModelId(id);
        if (!normalized.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
            && !normalized.StartsWith("gemma-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !ExcludedLlmModelTokens.Any(token =>
            normalized.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsCompatibleTranscriptionModelId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        var normalized = NormalizeModelId(id);
        return normalized.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
            && normalized.Contains("-transcribe", StringComparison.OrdinalIgnoreCase)
            && !IsLiveTranscriptionModelId(normalized);
    }

    internal static IReadOnlyList<string> ExtractVocabulary(string? prompt) =>
        PluginDictionaryTerms.Clip(
            string.IsNullOrWhiteSpace(prompt)
                ? []
                : PluginDictionaryTerms.ParsePrompt(prompt),
            DictionaryBudget);

    private async Task<string> SendChatCompletionAsync(
        string model,
        string systemPrompt,
        string userText,
        CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userText },
            },
            ["max_tokens"] = LlmOutputTokenBudget.Calculate(systemPrompt, userText),
        };
        if (model.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
            body["reasoning_effort"] = "low";
        if (_llmOptions.TemperatureMode == "custom") body["temperature"] = _llmOptions.Temperature;

        using var request = CreateOpenAiCompatibleRequest(
            HttpMethod.Post,
            $"{OpenAiBaseUrl}/chat/completions",
            _apiKey!);
        request.Content = new StringContent(
            JsonSerializer.Serialize(body),
            Encoding.UTF8,
            "application/json");

        try
        {
            using var response = await OpenAiApiHelper.SendWithErrorHandlingAsync(_httpClient, request, ct);
            var json = await response.Content.ReadAsStringAsync(ct);
            return ParseChatCompletionResponse(json);
        }
        catch (PluginRequestException ex) when (ex.HttpStatusCode == 413)
        {
            throw new PluginRequestException(
                "The text request is too large. Shorten the workflow input or instructions.",
                PluginRequestFailureKind.RequestTooLarge, 413, innerException: ex);
        }
    }

    private static string ParseChatCompletionResponse(string json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                throw new PluginRequestException(
                    "The provider returned a malformed response.",
                    PluginRequestFailureKind.EmptyResponse,
                    innerException: ex);
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new PluginRequestException("The provider returned a malformed response.", PluginRequestFailureKind.EmptyResponse);
                LlmResponseTruncationGuard.ThrowIfOpenAiChatCompletionTruncated(root, "Gemini");
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("choices", out var choices)
                    && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0
                    && choices[0].ValueKind == JsonValueKind.Object
                    && choices[0].TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.Object
                    && message.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.String)
                {
                    var text = content.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
            }
        }

        throw new PluginRequestException(
            "The provider returned an empty response.",
            PluginRequestFailureKind.EmptyResponse);
    }

    private IReadOnlyList<GeminiFetchedTranscriptionModel> AvailableTranscriptionModels =>
        _modelCatalogFetchedAt is not null || _fetchedTranscriptionModels.Count > 0
            ? _fetchedTranscriptionModels
            : FallbackTranscriptionModels;

    /// <summary>The saved model while the current list offers it, otherwise the list's default.</summary>
    private GeminiFetchedTranscriptionModel? SelectedTranscriptionModel
    {
        get
        {
            var available = AvailableTranscriptionModels;
            return FindTranscriptionModel(available, _preferredTranscriptionModelId)
                ?? FindTranscriptionModel(available, ResolveDefaultTranscriptionModelId(available));
        }
    }

    private static GeminiFetchedTranscriptionModel? FindTranscriptionModel(
        IReadOnlyList<GeminiFetchedTranscriptionModel> available,
        string? modelId) =>
        modelId is null
            ? null
            : available.FirstOrDefault(model => string.Equals(
                model.Id,
                modelId,
                StringComparison.OrdinalIgnoreCase));

    private static Task PersistApiKeyAsync(IPluginHostServices host, string? apiKey) =>
        apiKey is null
            ? host.DeleteSecretAsync(ApiKeySecretName)
            : host.StoreSecretAsync(ApiKeySecretName, apiKey);

    private static void PersistCatalogSettings(
        IPluginHostServices host,
        IReadOnlyList<GeminiFetchedModel> llmModels,
        IReadOnlyList<GeminiFetchedTranscriptionModel> transcriptionModels,
        DateTimeOffset? fetchedAt)
    {
        host.SetSetting(FetchedLlmModelsSettingName, llmModels.ToList());
        host.SetSetting(FetchedTranscriptionModelsSettingName, transcriptionModels.ToList());
        host.SetSetting(ModelCatalogFetchedAtSettingName, fetchedAt);
    }

    private static HttpRequestMessage CreateOpenAiCompatibleRequest(
        HttpMethod method,
        string url,
        string apiKey)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    internal static HttpRequestMessage CreateNativeRequest(
        HttpMethod method,
        string url,
        string apiKey)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
        return request;
    }

    private static List<GeminiFetchedModel> NormalizeFetchedLlmModels(
        IEnumerable<GeminiNativeModel> models) =>
        NormalizeFetchedLlmModels(models
            .Where(model => model.SupportedGenerationMethods is null ||
                model.SupportedGenerationMethods.Contains("generateContent", StringComparer.Ordinal))
            .Select(model => new GeminiFetchedModel(
                ResolveNativeModelId(model),
                model.DisplayName)));

    private static List<GeminiFetchedModel> NormalizeFetchedLlmModels(
        IEnumerable<GeminiFetchedModel> models) =>
        models
            .Where(model => model is not null && TryNormalizeModelId(model.Id, out _))
            .Select(model => new GeminiFetchedModel(
                NormalizeModelId(model.Id),
                string.IsNullOrWhiteSpace(model.DisplayName) ? null : model.DisplayName.Trim()))
            .Where(model => IsCompatibleChatModelId(model.Id))
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(model => string.Equals(
                model.Id,
                DefaultModel,
                StringComparison.OrdinalIgnoreCase))
            .ThenBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<GeminiFetchedTranscriptionModel> NormalizeFetchedTranscriptionModels(
        IEnumerable<GeminiNativeModel> models)
    {
        var available = models
            .Where(model => model is not null && TryNormalizeModelId(ResolveNativeModelId(model), out _))
            .Select(model => new GeminiFetchedModel(
                NormalizeModelId(ResolveNativeModelId(model)),
                model.DisplayName))
            .Where(model => !string.IsNullOrWhiteSpace(model.Id))
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var liveModelIds = available
            .Where(model => IsLiveTranscriptionModelId(model.Id))
            .Select(model => model.Id)
            .ToList();

        return NormalizeFetchedTranscriptionModels(available
            .Where(model => IsCompatibleTranscriptionModelId(model.Id))
            .Select(model => new GeminiFetchedTranscriptionModel(
                model.Id,
                model.DisplayName,
                ResolveLiveSibling(model.Id, liveModelIds))));
    }

    private static List<GeminiFetchedTranscriptionModel> NormalizeFetchedTranscriptionModels(
        IEnumerable<GeminiFetchedTranscriptionModel> models) =>
        models
            .Where(model => model is not null && TryNormalizeModelId(model.Id, out _))
            .Select(model => new GeminiFetchedTranscriptionModel(
                NormalizeModelId(model.Id),
                string.IsNullOrWhiteSpace(model.DisplayName) ? null : model.DisplayName.Trim(),
                TryNormalizeModelId(model.LiveModelId, out var liveModel)
                    && IsLiveTranscriptionModelId(liveModel)
                    && IsLiveSiblingOf(liveModel, NormalizeModelId(model.Id))
                        ? liveModel : null))
            .Where(model => IsCompatibleTranscriptionModelId(model.Id))
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => model.Id, TranscriptionModelPreference)
            .ToList();

    private static string? ResolveLiveSibling(
        string unaryModelId,
        IReadOnlyList<string> liveModelIds) =>
        LiveSiblingCandidates(unaryModelId)
            .Select(candidate => liveModelIds.FirstOrDefault(liveModelId => string.Equals(
                liveModelId,
                candidate,
                StringComparison.OrdinalIgnoreCase)))
            .FirstOrDefault(liveModelId => liveModelId is not null);

    private static bool IsLiveSiblingOf(string liveModelId, string unaryModelId) =>
        LiveSiblingCandidates(unaryModelId).Any(candidate => string.Equals(
            candidate,
            liveModelId,
            StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The IDs Google uses for a batch model's live counterpart: <c>gemini-3.5-transcribe</c> pairs with
    /// <c>gemini-3.5-transcribe-live</c>, <c>gemini-transcribe-1</c> with <c>gemini-transcribe-live-1</c>.
    /// </summary>
    private static IEnumerable<string> LiveSiblingCandidates(string unaryModelId)
    {
        var transcribeEnd = unaryModelId.IndexOf("-transcribe", StringComparison.OrdinalIgnoreCase);
        if (transcribeEnd >= 0)
        {
            transcribeEnd += "-transcribe".Length;
            var inserted = unaryModelId[..transcribeEnd] + "-live" + unaryModelId[transcribeEnd..];
            yield return inserted;
            if (transcribeEnd == unaryModelId.Length)
                yield break;
        }

        yield return unaryModelId + "-live";
    }

    private static string ResolveDefaultLlmModelId(IReadOnlyList<GeminiFetchedModel> models)
    {
        var alias = models.FirstOrDefault(model => string.Equals(
            model.Id,
            DefaultModel,
            StringComparison.OrdinalIgnoreCase));
        if (alias is not null)
            return alias.Id;

        return models
            .Where(model => model.Id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)
                && model.Id.Contains("flash", StringComparison.OrdinalIgnoreCase)
                && !model.Id.Contains("lite", StringComparison.OrdinalIgnoreCase))
            .OrderBy(model => model.Id.Contains("preview", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(model => GetModelVersion(model.Id))
            .ThenByDescending(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .Select(model => model.Id)
            .FirstOrDefault()
            ?? models[0].Id;
    }

    /// <summary>
    /// The preferred model among those with a live sibling, so the default keeps live dictation. A list saved
    /// by plugin 1.4.0 has <c>gemini-transcribe-1</c> without its live sibling; it becomes the default once the
    /// next refresh pairs them.
    /// </summary>
    private static string ResolveDefaultTranscriptionModelId(
        IReadOnlyList<GeminiFetchedTranscriptionModel> models) =>
        models
            .OrderBy(model => model.LiveModelId is null)
            .ThenBy(model => model.Id, TranscriptionModelPreference)
            .Select(model => model.Id)
            .FirstOrDefault() ?? string.Empty;

    /// <summary>
    /// Stable models before previews, the numbered <c>gemini-transcribe-N</c> line before the older
    /// <c>gemini-X-transcribe</c> names, and newer versions first within each line.
    /// </summary>
    private static readonly IComparer<string> TranscriptionModelPreference = Comparer<string>.Create((first, second) =>
    {
        var result = IsPreviewModelId(first).CompareTo(IsPreviewModelId(second));
        if (result != 0) return result;

        var firstNumbered = TryGetNumberedTranscriptionVersion(first, out var firstNumber);
        var secondNumbered = TryGetNumberedTranscriptionVersion(second, out var secondNumber);
        result = secondNumbered.CompareTo(firstNumbered);
        if (result != 0) return result;

        result = firstNumbered
            ? secondNumber.CompareTo(firstNumber)
            : GetModelVersion(second).CompareTo(GetModelVersion(first));
        return result != 0
            ? result
            : StringComparer.OrdinalIgnoreCase.Compare(second, first);
    });

    private static bool IsPreviewModelId(string id) =>
        id.Contains("preview", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetNumberedTranscriptionVersion(string id, out Version version)
    {
        version = new Version(0, 0);
        if (!id.StartsWith(NumberedTranscriptionModelPrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var versionStart = NumberedTranscriptionModelPrefix.Length;
        var versionEnd = id.IndexOf('-', versionStart);
        var versionText = versionEnd < 0 ? id[versionStart..] : id[versionStart..versionEnd];
        if (!versionText.Contains('.'))
            versionText += ".0";

        if (!Version.TryParse(versionText, out var parsed))
            return false;

        version = parsed;
        return true;
    }

    private static Version GetModelVersion(string id)
    {
        const string prefix = "gemini-";
        if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return new Version(0, 0);

        var versionEnd = id.IndexOf('-', prefix.Length);
        if (versionEnd <= prefix.Length)
            return new Version(0, 0);

        var versionText = id[prefix.Length..versionEnd];
        if (!versionText.Contains('.'))
            versionText += ".0";

        return Version.TryParse(versionText, out var version)
            ? version
            : new Version(0, 0);
    }

    private static bool ModelCatalogsEqual(
        IReadOnlyList<GeminiFetchedModel> first,
        IReadOnlyList<GeminiFetchedModel> second) =>
        first.Count == second.Count
        && first.Zip(second).All(pair =>
            string.Equals(pair.First.Id, pair.Second.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pair.First.DisplayName, pair.Second.DisplayName, StringComparison.Ordinal));

    private static bool TranscriptionModelCatalogsEqual(
        IReadOnlyList<GeminiFetchedTranscriptionModel> first,
        IReadOnlyList<GeminiFetchedTranscriptionModel> second) =>
        first.Count == second.Count
        && first.Zip(second).All(pair =>
            string.Equals(pair.First.Id, pair.Second.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(pair.First.DisplayName, pair.Second.DisplayName, StringComparison.Ordinal)
            && string.Equals(pair.First.LiveModelId, pair.Second.LiveModelId, StringComparison.OrdinalIgnoreCase));

    private static string ResolveNativeModelId(GeminiNativeModel model) =>
        !string.IsNullOrWhiteSpace(model.BaseModelId)
            ? model.BaseModelId!
            : model.Name ?? "";

    private static string NormalizeModelId(string id)
    {
        var normalized = id.Trim();
        if (normalized.Length > 256 || normalized.Any(char.IsControl) || normalized.Any(char.IsWhiteSpace)
            || normalized.IndexOfAny(['?', '#', '\\']) >= 0)
            throw new ArgumentException("Invalid Gemini model ID.");
        return normalized.StartsWith("models/", StringComparison.OrdinalIgnoreCase)
            ? normalized["models/".Length..]
            : normalized;
    }

    private static bool TryNormalizeModelId(string? id, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(id)) return false;
        try { normalized = NormalizeModelId(id); return normalized.Length > 0; }
        catch (ArgumentException) { return false; }
    }

    private static bool IsLiveTranscriptionModelId(string id)
    {
        var normalized = NormalizeModelId(id);
        return normalized.Contains("-transcribe-live", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeLanguage(string? language)
    {
        var normalized = language?.Trim().Replace('_', '-');
        return string.IsNullOrWhiteSpace(normalized)
            || normalized.Equals("auto", StringComparison.OrdinalIgnoreCase)
                ? null
                : LanguageCodes.GetValueOrDefault(normalized, normalized);
    }

    private static IReadOnlyList<string> NormalizeLanguageHints(
        IReadOnlyList<string> languageHints)
    {
        var normalized = new List<string>();
        foreach (var languageHint in languageHints)
        {
            if (NormalizeLanguage(languageHint) is not { } value
                || normalized.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            normalized.Add(value);
        }

        return normalized;
    }

    private static string FormatModelDisplayName(string modelId) =>
        string.Join(' ', NormalizeModelId(modelId)
            .Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Length == 0
                ? part
                : char.ToUpperInvariant(part[0]) + part[1..]));

    private static string? NormalizeApiKey(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return null;
        var key = apiKey.Trim();
        if (key.Length > 512 || key.Any(char.IsControl)) throw new ArgumentException("Invalid API key format.");
        return key;
    }

    private static GeminiTranscriptionMode ParseTranscriptionMode(string? mode) =>
        string.Equals(mode, VerbatimModeSettingValue, StringComparison.OrdinalIgnoreCase)
            ? GeminiTranscriptionMode.Verbatim
            : GeminiTranscriptionMode.Smart;

    private static string FormatTranscriptionMode(GeminiTranscriptionMode mode) =>
        mode == GeminiTranscriptionMode.Verbatim
            ? VerbatimModeSettingValue
            : SmartModeSettingValue;

    private static DateTimeOffset? LoadCatalogFetchedAt(IPluginHostServices host)
    {
        try
        {
            var value = host.GetSetting<DateTimeOffset?>(ModelCatalogFetchedAtSettingName);
            return value == default ? null : value?.ToUniversalTime();
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _modelRefresh.Dispose();
        _configurationGate.Dispose();
        _httpClient.Dispose();
    }
}

internal enum GeminiTranscriptionMode
{
    Smart,
    Verbatim,
}

internal sealed record GeminiFetchedModel(string Id, string? DisplayName);

internal sealed record GeminiFetchedTranscriptionModel(
    string Id,
    string? DisplayName,
    string? LiveModelId);

internal sealed record GeminiModelCatalog(
    IReadOnlyList<GeminiFetchedModel> LlmModels,
    IReadOnlyList<GeminiFetchedTranscriptionModel> TranscriptionModels,
    DateTimeOffset FetchedAtUtc);

internal sealed record GeminiNativeModelsResponse(
    [property: JsonPropertyName("models")] List<GeminiNativeModel?>? Models,
    [property: JsonPropertyName("nextPageToken")] string? NextPageToken);

internal sealed record GeminiNativeModel(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("baseModelId")] string? BaseModelId,
    [property: JsonPropertyName("displayName")] string? DisplayName,
    [property: JsonPropertyName("supportedGenerationMethods")]
    IReadOnlyList<string>? SupportedGenerationMethods);
