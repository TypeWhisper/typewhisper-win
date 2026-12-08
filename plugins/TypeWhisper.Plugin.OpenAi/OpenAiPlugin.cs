using System.Net.Http;
using System.Net.Http.Headers;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.MediaFoundation;
using NAudio.Wave;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.OpenAi;

/// <summary>
/// Provides open ai plugin behavior.
/// </summary>
public sealed partial class OpenAiPlugin : ITranscriptionEnginePlugin, ILlmProviderPlugin, ILlmRequestHedgingSupport, ITtsProviderPlugin, IApiKeyPlugin, IPluginTextSettings, IPluginSettingsActions, IPluginConnectionSettings
{
    private const string BaseUrl = "https://api.openai.com";
    private const string ChatGptModelsEndpoint = "https://chatgpt.com/backend-api/codex/models";
    private const string PluginVersionValue = "1.2.1";
    private const int TranscriptionUploadBitRate = 48_000;
    private const string ApiKeySecretName = "api-key";
    private const string SelectedModelSettingName = "selectedModel";
    private const string SelectedVoiceSettingName = "selectedVoice";
    private const string TtsInstructionsSettingName = "ttsInstructions";
    private const string ReasoningEffortSettingName = "reasoningEffort";
    private const string FetchedLlmModelsSettingName = "fetchedLLMModels";
    private const string HasFetchedApiCatalogSettingName = "hasFetchedApiModelCatalog";
    private const string ApiCatalogSnapshotSettingName = "apiModelCatalogSnapshot";
    private const string FetchedTranscriptionModelsSettingName = "fetchedTranscriptionModels";
    private const string FetchedChatGptModelsSettingName = "fetchedChatGPTModels";
    private const string HasFetchedChatGptCatalogSettingName = "hasFetchedChatGPTModelCatalog";
    private const string ChatGptCatalogSnapshotSettingName = "chatGPTModelCatalogSnapshot";
    private const string AuthModeSettingName = "authMode";
    private const string SelectedLlmModelSettingName = "selectedLLMModel";
    private const string LlmSelectionSettingName = "llmSelection";
    private const string TemperatureModeSettingName = "llmTemperatureMode";
    private const string TemperatureValueSettingName = "llmTemperatureValue";
    private const string TemperatureModeProviderDefault = "providerDefault";
    private const string TemperatureModeCustom = "custom";
    private const string OAuthSessionSecretName = "chatgpt-session";
    private sealed record SavedOAuthSession(string AccessToken, string RefreshToken, string? IdToken, string? AccountId, string? PlanType, DateTimeOffset? ExpiresAt);
    private const string OAuthAccessTokenSecretName = "oauth-access-token";

    /// <inheritdoc />
    public bool SupportsRequestHedging => true;
    private const string OAuthRefreshTokenSecretName = "oauth-refresh-token";
    private const string OAuthIdTokenSecretName = "oauth-id-token";
    private const string OAuthAccountIdSettingName = "oauthAccountID";
    private const string OAuthPlanTypeSettingName = "oauthPlanType";
    private const string OAuthExpiresAtSettingName = "oauthExpiresAt";
    private static readonly DictionaryTermsBudget DictionaryBudget = new(MaxTotalChars: 600);

    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _oauthRefreshLock = new(1, 1);
    private readonly Func<byte[], ITtsPlaybackSession>? _ttsPlaybackFactory;
    private readonly Func<string, CancellationToken, Task<WebSocket>> _ttsSocketFactory;
    private readonly TimeProvider _clock;
    private readonly Func<byte[], OpenAiTranscriptionUpload> _compressedUploadFactory;
    // Only the API-key catalog refreshes in the background. The ChatGPT catalog can rotate the login's
    // tokens, so it refreshes only when the user asks.
    private readonly ModelCatalogAutoRefresh _apiCatalogRefresh;
    // Guards the key, the catalogs and the selections against a refresh that finishes on another thread.
    private readonly object _catalogLock = new();
    // Bumped on a key change, an auth-mode change and deactivation, so a refresh started before is dropped.
    private int _catalogVersion;
    private bool _keyChangePending;
    private DateTimeOffset? _apiCatalogFetchedAt;
    // The saved choices. A list that lacks one uses the default in memory and keeps the saved value.
    private string? _preferredLlmModelId;
    private string? _preferredTranscriptionModelId;
    private IPluginHostServices? _host;
    private string? _apiKey;
    private string? _selectedVoiceId;
    private string _ttsInstructions = "";
    private string _reasoningEffort = "medium";
    private string _temperatureMode = TemperatureModeProviderDefault;
    private double _temperatureValue = 0.3;
    private List<OpenAiFetchedModel> _fetchedLlmModels = [];
    private bool _hasFetchedApiCatalog;
    private bool _lastModelRefreshSucceeded;
    private List<OpenAiFetchedModel> _fetchedTranscriptionModels = [];
    private List<OpenAiChatGptModel> _fetchedChatGptModels = [];
    private bool _hasFetchedChatGptCatalog;
    private IReadOnlyList<TranscriptionModelEntry> _availableTranscriptionModelEntries = [];
    private OpenAiAuthMode _authMode = OpenAiAuthMode.ApiKey;
    private string? _selectedLlmModelId;
    private string? _oauthAccessToken;
    private string? _oauthRefreshToken;
    private string? _oauthIdToken;
    private string? _oauthAccountId;
    private string? _oauthPlanType;
    private DateTimeOffset? _oauthExpiresAt;

    // OpenAI shuts these models down on this date and names GPT Transcribe or GPT Live Transcribe as replacements.
    private static readonly DateOnly TranscriptionShutdown20270226 = new(2027, 2, 26);

    private static readonly IReadOnlyList<TranscriptionModelEntry> FallbackTranscriptionModelEntries =
    [
        new(
            "gpt-transcribe",
            "GPT Transcribe",
            "gpt-transcribe",
            ResponseFormat: null,
            SupportsTranslation: false,
            LanguageFormat: TranscriptionLanguageFormat.Plural,
            SupportsDictionaryTerms: true),
        new("whisper-1", "Whisper 1", "whisper-1", "verbose_json", SupportsTranslation: true,
            ShutdownOn: TranscriptionShutdown20270226),
        new("gpt-4o-transcribe", "GPT-4o Transcribe", "gpt-4o-transcribe", "json", SupportsTranslation: false,
            ShutdownOn: TranscriptionShutdown20270226),
        new("gpt-4o-mini-transcribe", "GPT-4o Mini Transcribe", "gpt-4o-mini-transcribe", "json", SupportsTranslation: false,
            ShutdownOn: TranscriptionShutdown20270226),
        new(
            OpenAiRealtimeStreamingSession.LiveModelId,
            "GPT Live Transcribe",
            OpenAiRealtimeStreamingSession.LiveModelId,
            "json",
            SupportsTranslation: false,
            Transport: TranscriptionTransport.Realtime,
            LanguageFormat: TranscriptionLanguageFormat.Plural, SupportsDictionaryTerms: true),
        new(
            OpenAiRealtimeStreamingSession.LegacyModelId,
            "GPT Realtime Whisper",
            OpenAiRealtimeStreamingSession.LegacyModelId,
            "json",
            SupportsTranslation: false,
            Transport: TranscriptionTransport.Realtime),
    ];

    /// <summary>The recommended text model, and the first entry of the built-in list.</summary>
    internal const string DefaultLlmModelId = "gpt-5.5";

    // The order is also the preference order for a default when a fetched list lacks the saved model.
    // GPT-4.1 Nano and o4-mini are left out: OpenAI shut both down on 23 October 2026.
    private static readonly IReadOnlyList<PluginModelInfo> FallbackLlmModels =
    [
        new(DefaultLlmModelId, "GPT-5.5"),
        new("gpt-4.1-mini", "GPT-4.1 Mini"),
        new("gpt-4.1", "GPT-4.1"),
        new("gpt-4o", "GPT-4o"),
        new("gpt-4o-mini", "GPT-4o Mini"),
    ];

    private static readonly IReadOnlyList<PluginModelInfo> FallbackChatGptModels =
    [
        new("gpt-5.5", "GPT-5.5"),
        new("gpt-5.4", "GPT-5.4"),
        new("gpt-5.4-mini", "GPT-5.4 Mini"),
        new("gpt-5.4-nano", "GPT-5.4 Nano"),
        new("gpt-5.3-codex", "GPT-5.3 Codex"),
        new("gpt-5.3-codex-spark", "GPT-5.3 Codex Spark"),
        new("gpt-5.2", "GPT-5.2"),
        new("gpt-5.2-codex", "GPT-5.2 Codex"),
        new("gpt-5.1-codex", "GPT-5.1 Codex"),
        new("gpt-5.1-codex-max", "GPT-5.1 Codex Max"),
        new("gpt-5.1-codex-mini", "GPT-5.1 Codex Mini"),
    ];

    /// <summary>
    /// Initializes a new instance of the OpenAiPlugin class.
    /// </summary>
    public OpenAiPlugin()
        : this(new HttpClient { Timeout = TimeSpan.FromSeconds(120) }, refreshApiModelsAutomatically: ModelCatalogAutoRefresh.AllowedInThisProcess)
    {
    }

    internal OpenAiPlugin(
        HttpClient httpClient,
        Func<byte[], ITtsPlaybackSession>? ttsPlaybackFactory = null,
        Func<byte[], OpenAiTranscriptionUpload>? compressedUploadFactory = null,
        bool refreshApiModelsAutomatically = false,
        TimeProvider? clock = null,
        Func<string, CancellationToken, Task<WebSocket>>? ttsSocketFactory = null)
    {
        _httpClient = httpClient;
        _ttsPlaybackFactory = ttsPlaybackFactory;
        _ttsSocketFactory = ttsSocketFactory ?? ConnectSpeechSocketAsync;
        _clock = clock ?? TimeProvider.System;
        _compressedUploadFactory = compressedUploadFactory ?? CreateCompressedUpload;
        _apiCatalogRefresh = new ModelCatalogAutoRefresh(refreshApiModelsAutomatically, clock);
    }

    // ITypeWhisperPlugin

    /// <summary>
    /// Gets the stable plugin identifier used by the host.
    /// </summary>
    public string PluginId => "com.typewhisper.openai";
    /// <summary>
    /// Gets the plugin display name shown by the host.
    /// </summary>
    public string PluginName => "OpenAI / ChatGPT";
    /// <summary>
    /// Gets the plugin version reported to the host.
    /// </summary>
    public string PluginVersion => PluginVersionValue;

    /// <summary>
    /// Activates the plugin and loads any persisted configuration.
    /// </summary>
    public async Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        _apiKey = NormalizeApiKey(await host.LoadSecretAsync(ApiKeySecretName));
        _oauthAccessToken = NormalizeApiKey(await host.LoadSecretAsync(OAuthAccessTokenSecretName));
        _oauthRefreshToken = NormalizeApiKey(await host.LoadSecretAsync(OAuthRefreshTokenSecretName));
        _oauthIdToken = NormalizeApiKey(await host.LoadSecretAsync(OAuthIdTokenSecretName));
        _authMode = OpenAiAuthModeExtensions.Parse(host.GetSetting<string>(AuthModeSettingName));
        _preferredLlmModelId = host.GetSetting<string>(SelectedLlmModelSettingName);
        if (host.GetSetting<LlmSelectionSnapshot>(LlmSelectionSettingName) is { } selection)
        {
            _authMode = OpenAiAuthModeExtensions.Parse(selection.AuthMode);
            _preferredLlmModelId = selection.ModelId;
        }
        // A saved retired voice stays, so speech asks for a new voice instead of switching silently.
        var savedVoice = host.GetSetting<string>(SelectedVoiceSettingName);
        _selectedVoiceId = IsRetiredVoice(savedVoice) ? savedVoice : NormalizeVoiceId(savedVoice);
        _ttsInstructions = host.GetSetting<string>(TtsInstructionsSettingName) ?? "";
        _transcriptionContext = host.GetSetting<string>("transcriptionContext") ?? "";
        var delay = host.GetSetting<string>("liveDelay");
        _liveDelay = LiveDelays.Contains(delay) ? delay! : "low";
        _reasoningEffort = NormalizeReasoningEffort(host.GetSetting<string>(ReasoningEffortSettingName));
        _temperatureMode = NormalizeTemperatureMode(host.GetSetting<string>(TemperatureModeSettingName));
        _temperatureValue = NormalizeTemperatureValue(host.GetSetting<double?>(TemperatureValueSettingName));
        _fetchedLlmModels = host.GetSetting<List<OpenAiFetchedModel>>(FetchedLlmModelsSettingName) ?? [];
        _hasFetchedApiCatalog = host.GetSetting<bool>(HasFetchedApiCatalogSettingName) || _fetchedLlmModels.Count > 0;
        _fetchedTranscriptionModels =
            host.GetSetting<List<OpenAiFetchedModel>>(FetchedTranscriptionModelsSettingName) ?? [];
        _hasFetchedApiCatalog |= _fetchedTranscriptionModels.Count > 0;
        // Catalogs saved before 1.2.0 have no fetch date. They stay until the refresh replaces them.
        _apiCatalogFetchedAt = null;
        if (host.GetSetting<ApiCatalogSnapshot>(ApiCatalogSnapshotSettingName) is { } snapshot)
        {
            _hasFetchedApiCatalog = snapshot.HasFetched;
            _fetchedLlmModels = snapshot.LlmModels ?? [];
            _fetchedTranscriptionModels = snapshot.TranscriptionModels ?? [];
            _apiCatalogFetchedAt = snapshot.HasFetched ? snapshot.FetchedAt : null;
        }
        _fetchedChatGptModels =
            host.GetSetting<List<OpenAiChatGptModel>>(FetchedChatGptModelsSettingName) ?? [];
        _hasFetchedChatGptCatalog = host.GetSetting<bool>(HasFetchedChatGptCatalogSettingName) || _fetchedChatGptModels.Count > 0;
        if (host.GetSetting<ChatGptCatalogSnapshot>(ChatGptCatalogSnapshotSettingName) is { } chatSnapshot)
        {
            _hasFetchedChatGptCatalog = chatSnapshot.HasFetched;
            _fetchedChatGptModels = chatSnapshot.Models ?? [];
        }
        _oauthAccountId = host.GetSetting<string>(OAuthAccountIdSettingName);
        _oauthPlanType = host.GetSetting<string>(OAuthPlanTypeSettingName);
        _oauthExpiresAt = LoadExpiresAt(host);
        if (await host.LoadSecretAsync(OAuthSessionSecretName) is { } savedSession)
        {
            // The bundled session is authoritative, even if corrupt: never revive old split credentials.
            ApplyOAuthSession(new("", "", null, null, null, null));
            try
            {
                var session = JsonSerializer.Deserialize<SavedOAuthSession>(savedSession);
                if (session is not null && !string.IsNullOrWhiteSpace(session.AccessToken) && !string.IsNullOrWhiteSpace(session.RefreshToken))
                    ApplyOAuthSession(session);
            }
            catch (JsonException) { host.Log(PluginLogLevel.Warning, "Stored ChatGPT login is invalid; sign in again."); }
        }

        _preferredTranscriptionModelId = host.GetSetting<string>(SelectedModelSettingName)
            ?? FallbackTranscriptionModelEntries[0].Id;
        ApplyTranscriptionCatalog(_fetchedTranscriptionModels);
        NormalizeSelectedLlmModel(preserveUnknownWhenCatalogUnavailable: true);
        host.Log(PluginLogLevel.Info, $"Activated (configured={IsConfigured})");
        StartApiCatalogRefreshIfStale();
        // The app can run for days without activating the plugin again.
        _apiCatalogRefresh.StartRechecks(StartApiCatalogRefreshIfStale);
    }

    /// <summary>
    /// Deactivates the plugin and releases provider resources.
    /// </summary>
    public Task DeactivateAsync()
    {
        lock (_catalogLock)
        {
            _catalogVersion++;
            _host = null;
            _apiKey = _oauthAccessToken = _oauthRefreshToken = _oauthIdToken = null;
        }

        _apiCatalogRefresh.StopRechecks();
        _apiCatalogRefresh.Cancel();
        return Task.CompletedTask;
    }

    // ITranscriptionEnginePlugin

    /// <summary>
    /// Gets the stable provider identifier used for model and settings selection.
    /// </summary>
    public string ProviderId => "openai";
    /// <summary>
    /// Gets the provider name displayed in the UI.
    /// </summary>
    public string ProviderDisplayName => "OpenAI / ChatGPT";
    /// <summary>
    /// Gets whether the provider has the configuration required to run.
    /// </summary>
    public bool IsConfigured => !string.IsNullOrEmpty(_apiKey);

    bool ITranscriptionEnginePlugin.IsConfigured => IsConfigured && SelectedModelEntry is not null;

    /// <summary>
    /// Gets whether the host is running the isolated UI automation fixture.
    /// </summary>
    internal bool IsUiAutomation => _host?.IsUiAutomation == true;

    /// <summary>
    /// Gets the transcription models exposed by this provider.
    /// </summary>
    public IReadOnlyList<PluginModelInfo> TranscriptionModels =>
        AvailableTranscriptionModelEntries
            .Select(model => new PluginModelInfo(model.Id, model.DisplayName))
            .ToList();

    /// <summary>
    /// Gets the currently selected provider model identifier.
    /// </summary>
    public string? SelectedModelId => SelectedModelEntry?.Id;

    /// <summary>
    /// Gets whether the provider supports translation requests.
    /// </summary>
    public bool SupportsTranslation =>
        IsConfigured
        && SelectedModelEntry is { SupportsTranslation: true };

    /// <summary>
    /// Gets whether the provider supports live streaming transcription.
    /// </summary>
    public bool SupportsStreaming =>
        IsConfigured
        && SelectedModelEntry is { SupportsStreaming: true };

    /// <inheritdoc />
    public bool SupportsStructuredDictionaryTerms => true;

    /// <summary>
    /// Gets whether active dictionary terms can be passed to the selected transcription model.
    /// </summary>
    public bool SupportsDictionaryTerms =>
        IsConfigured
        && SelectedModelEntry is { SupportsDictionaryTerms: true };

    /// <summary>
    /// Gets the safe conditioning-prompt budget used for active dictionary terms.
    /// </summary>
    public DictionaryTermsBudget DictionaryTermsBudget => DictionaryBudget;

    /// <summary>
    /// Selects the provider model used for subsequent requests.
    /// </summary>
    public void SelectModel(string modelId)
    {
        lock (_catalogLock)
            SelectModelCore(modelId);
    }

    /// <summary>
    /// Transcribes PCM audio using the selected provider configuration.
    /// </summary>
    public Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeWithLanguageHintsAsync(
            wavAudio,
            NormalizeLanguage(language) is { } normalizedLanguage ? [normalizedLanguage] : [],
            translate,
            prompt,
            ct);

    /// <summary>
    /// Transcribes PCM audio using ordered language hints.
    /// </summary>
    public async Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken ct)
    {
        if (!IsConfigured || SelectedModelEntry is not { } entry)
            throw new InvalidOperationException("Plugin not configured. API key and model required.");

        if (translate && !entry.SupportsTranslation)
            throw new InvalidOperationException($"{entry.DisplayName} does not support translation.");

        var normalizedLanguageHints = NormalizeLanguageHints(languageHints);
        if (entry.Transport == TranscriptionTransport.Realtime)
        {
            return await OpenAiRealtimeStreamingSession.TranscribeWavAsync(
                _apiKey!,
                entry.ApiModelName,
                wavAudio,
                normalizedLanguageHints,
                _transcriptionContext,
                ct, DictionaryKeywords(prompt), _liveDelay);
        }

        var preferredUpload = await Task.Run(() => CreatePreferredUpload(wavAudio, ct), ct);

        async Task<PluginTranscriptionResult> TranscribeUploadAsync(OpenAiTranscriptionUpload upload)
        {
            if (entry.LanguageFormat == TranscriptionLanguageFormat.Plural)
            {
                return await OpenAiTranscriptionClient.TranscribeAsync(
                    _httpClient,
                    BaseUrl,
                    _apiKey!,
                    entry.ApiModelName,
                    upload,
                    normalizedLanguageHints,
                    entry.ResponseFormat,
                    _transcriptionContext,
                    ct, DictionaryKeywords(prompt));
            }

            return await OpenAiTranscriptionTransport.TranscribeAsync(
                _httpClient,
                BaseUrl,
                _apiKey!,
                entry.ApiModelName,
                upload,
                normalizedLanguageHints.FirstOrDefault(),
                translate,
                entry.ResponseFormat ?? "json",
                ct,
                PluginDictionaryTerms.ToPlainPrompt(prompt));
        }

        try
        {
            return await TranscribeUploadAsync(preferredUpload);
        }
        catch (PluginRequestException ex) when (
            IsM4aUpload(preferredUpload)
            && ShouldRetryWithWav(ex))
        {
            ct.ThrowIfCancellationRequested();
            _host?.Log(
                PluginLogLevel.Warning,
                "OpenAI rejected the M4A upload; retrying with WAV.");
            return await TranscribeUploadAsync(CreateWavUpload(wavAudio));
        }
    }

    private OpenAiTranscriptionUpload CreatePreferredUpload(byte[] wavAudio, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            return _compressedUploadFactory(wavAudio);
        }
        catch (Exception ex) when (IsExpectedCompressionFailure(ex))
        {
            _host?.Log(
                PluginLogLevel.Warning,
                "OpenAI M4A encoding failed; falling back to WAV.");
            return CreateWavUpload(wavAudio);
        }
    }

    private static bool IsExpectedCompressionFailure(Exception ex) =>
        ex is InvalidDataException
        or FormatException
        or IOException
        or InvalidOperationException
        or COMException
        or NotSupportedException;

    internal static OpenAiTranscriptionUpload CreateCompressedUpload(byte[] wavAudio)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("AAC encoding requires Windows Media Foundation; use WAV on this platform.");
        ArgumentNullException.ThrowIfNull(wavAudio);
        if (wavAudio.Length == 0)
            throw new InvalidOperationException("No WAV audio bytes were provided.");

        using var input = new MemoryStream(wavAudio, writable: false);
        using var reader = new WaveFileReader(input);
        using var output = new MemoryStream();
        MediaFoundationEncoder.EncodeToAac(reader, output, TranscriptionUploadBitRate);

        var bytes = output.ToArray();
        if (bytes.Length == 0)
            throw new InvalidOperationException("Media Foundation produced an empty AAC upload.");

        return new OpenAiTranscriptionUpload(bytes, "audio.m4a", "audio/mp4");
    }

    private static OpenAiTranscriptionUpload CreateWavUpload(byte[] wavAudio) =>
        new(wavAudio, "audio.wav", "audio/wav");

    private static bool IsM4aUpload(OpenAiTranscriptionUpload upload) =>
        upload.FileName.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldRetryWithWav(PluginRequestException exception)
    {
        if (exception.HttpStatusCode == 415)
            return true;

        var message = exception.Message;
        if (exception.HttpStatusCode is 400 or 422)
            return IndicatesUnsupportedAudioUpload(message);

        return exception.HttpStatusCode == 500 && IndicatesMediaProbeFailure(message);
    }

    private static bool IndicatesUnsupportedAudioUpload(string message)
    {
        string[] rejectionTerms =
        [
            "unsupported", "not supported", "does not support", "invalid", "unrecognized",
            "unknown", "could not process", "failed to process", "corrupt"
        ];
        string[] mediaTerms =
        [
            "format", "media", "mime", "content-type", "content type", "codec", "container",
            "file type", "audio", "m4a", "mp4", "aac", "wav"
        ];

        return rejectionTerms.Any(term => message.Contains(term, StringComparison.OrdinalIgnoreCase))
            && mediaTerms.Any(term => message.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IndicatesMediaProbeFailure(string message)
    {
        string[] probeFailures =
        [
            "ffprobe failed", "ffprobe error", "ffprobe returned", "ffprobe exited",
            "ffmpeg failed", "ffmpeg error", "ffmpeg returned", "ffmpeg exited",
            "moov atom not found", "invalid data found when processing input"
        ];

        return probeFailures.Any(term => message.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Opens a streaming transcription session for live audio.
    /// </summary>
    public Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAsync(
            NormalizeLanguage(language) is { } normalizedLanguage ? [normalizedLanguage] : [],
            ct);

    /// <summary>
    /// Opens a streaming transcription session with ordered language hints.
    /// </summary>
    public Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
        IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamingWithLanguageHintsAndPromptAsync(languageHints, null, ct);

    /// <inheritdoc />
    public async Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints, string? prompt, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new PluginRequestException(
                "API key not configured",
                PluginRequestFailureKind.Configuration);
        if (SelectedModelEntry is not { Transport: TranscriptionTransport.Realtime } entry)
            throw new NotSupportedException("Select an OpenAI realtime transcription model to use streaming.");

        return await OpenAiRealtimeStreamingSession.ConnectAsync(
            _apiKey!,
            entry.ApiModelName,
            NormalizeLanguageHints(languageHints),
            _transcriptionContext,
            ct, DictionaryKeywords(prompt), _liveDelay);
    }

    // ILlmProviderPlugin

    /// <summary>
    /// Gets the provider name displayed in the UI.
    /// </summary>
    public string ProviderName => "OpenAI";
    /// <summary>
    /// Gets whether the provider can currently accept requests.
    /// </summary>
    public bool IsAvailable => _authMode switch
    {
        OpenAiAuthMode.ChatGpt => HasChatGptCredentials,
        _ => IsConfigured,
    };

    /// <summary>
    /// Gets the models exposed by this provider.
    /// </summary>
    public IReadOnlyList<PluginModelInfo> SupportedModels => ModelsForAuthMode(_authMode);

    private IReadOnlyList<PluginModelInfo> ModelsForAuthMode(OpenAiAuthMode mode) =>
        mode == OpenAiAuthMode.ChatGpt
            ? AvailableChatGptModels
            : _hasFetchedApiCatalog
            ? _fetchedLlmModels.Select(model => new PluginModelInfo(model.Id, model.Id)).ToList()
            : FallbackLlmModels;

    internal OpenAiAuthMode AuthMode => _authMode;
    internal DateTimeOffset? ApiCatalogFetchedAt => _apiCatalogFetchedAt;
    internal Task ApiCatalogRefreshTask => _apiCatalogRefresh.Current;
    internal bool HasChatGptCredentials =>
        !string.IsNullOrWhiteSpace(_oauthRefreshToken)
        || !string.IsNullOrWhiteSpace(_oauthAccessToken);
    internal string? ChatGptPlanType => _oauthPlanType;
    internal string? SelectedLlmModelId => _selectedLlmModelId;
    internal string ReasoningEffort => _reasoningEffort;
    internal string TemperatureMode => _temperatureMode;
    internal double TemperatureValue => _temperatureValue;

    /// <summary>
    /// Processes input text with the selected provider configuration.
    /// </summary>
    public async Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
    {
        var modelId = string.IsNullOrWhiteSpace(model)
            ? _selectedLlmModelId ?? SupportedModels.FirstOrDefault()?.Id
                ?? throw new InvalidOperationException("No text models are available for this account. Refresh models or select another provider.")
            : model;

        if (_authMode == OpenAiAuthMode.ChatGpt)
        {
            var accessToken = await ValidOAuthAccessTokenAsync(ct);
            var client = new OpenAiChatGptClient(_httpClient, accessToken, _oauthAccountId);
            return await client.ProcessAsync(
                systemPrompt,
                userText,
                modelId,
                EffectiveReasoningEffort(modelId),
                ct);
        }

        if (!IsConfigured)
            throw new PluginRequestException(
                "API key not configured",
                PluginRequestFailureKind.Configuration);

        if (UsesResponsesApi(modelId))
        {
            var client = new OpenAiResponsesClient(_httpClient, BaseUrl, _apiKey!);
            return await client.ProcessAsync(
                systemPrompt,
                userText,
                modelId,
                EffectiveReasoningEffort(modelId),
                ct, ResolvedTemperature(modelId));
        }

        return await OpenAiChatTransport.SendChatCompletionAsync(
            _httpClient,
            BaseUrl,
            _apiKey!,
            modelId,
            systemPrompt,
            userText,
            ct,
            maxOutputTokens: UsesReasoningTokens(modelId)
                ? LlmOutputTokenBudget.CalculateWithReasoningReserve(systemPrompt, userText)
                : LlmOutputTokenBudget.Calculate(systemPrompt, userText),
            maxOutputTokenParameter: OutputTokenParameter(modelId),
            reasoningEffort: EffectiveReasoningEffort(modelId),
            temperature: ResolvedTemperature(modelId));
    }

    internal static bool UsesResponsesApi(string modelId) =>
        modelId.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase)
        || IsGpt6Model(modelId)
        || modelId.Equals("o1-pro", StringComparison.OrdinalIgnoreCase)
        || modelId.StartsWith("o1-pro-", StringComparison.OrdinalIgnoreCase)
        || modelId.Equals("o3-pro", StringComparison.OrdinalIgnoreCase)
        || modelId.StartsWith("o3-pro-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// GPT-6 Astra, Luna and Sol, GPT-6.1 Sol and Terra, GPT-6.2 Astra and Sol, their snapshots and the
    /// GPT-6 models that follow them. They are reasoning models like GPT-5, so they take the same path.
    /// </summary>
    internal static bool IsGpt6Model(string modelId) =>
        modelId.Equals("gpt-6", StringComparison.OrdinalIgnoreCase)
        || modelId.StartsWith("gpt-6-", StringComparison.OrdinalIgnoreCase)
        || modelId.StartsWith("gpt-6.", StringComparison.OrdinalIgnoreCase);

    internal static bool SupportsReasoningEffort(string modelId) => SupportedReasoningEfforts(modelId).Length > 0;

    internal static bool UsesReasoningTokens(string modelId) =>
        !modelId.Contains("-chat", StringComparison.OrdinalIgnoreCase) &&
        (UsesResponsesApi(modelId) || modelId.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
            || modelId.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
            || modelId.StartsWith("o4", StringComparison.OrdinalIgnoreCase));

    // GPT-5 and older match the macOS plugin's per-model reasoning capabilities.
    internal static string[] SupportedReasoningEfforts(string modelId)
    {
        var id = modelId.ToLowerInvariant();
        if (id.Contains("-chat")) return [];
        if (IsGpt6Model(id)) return Gpt6ReasoningEfforts(id);
        if (id.StartsWith("gpt-5.6")) return ["none", "low", "medium", "high", "xhigh", "max"];
        if (id.StartsWith("gpt-5.5-pro") || id.StartsWith("gpt-5.4-pro") || id.StartsWith("gpt-5.2-pro")) return ["medium", "high", "xhigh"];
        if (id.StartsWith("gpt-5-pro")) return ["high"];
        if (id.StartsWith("gpt-5.3-codex") || id.StartsWith("gpt-5.2-codex") || id.StartsWith("gpt-5.1-codex-max")) return ["low", "medium", "high", "xhigh"];
        if (id.Contains("codex")) return ["low", "medium", "high"];
        if (id.StartsWith("gpt-5.5") || id.StartsWith("gpt-5.4") || id.StartsWith("gpt-5.2")) return ["none", "low", "medium", "high", "xhigh"];
        if (id.StartsWith("gpt-5.1")) return ["none", "low", "medium", "high"];
        if (id.StartsWith("gpt-5")) return ["minimal", "low", "medium", "high"];
        if (id.StartsWith("o1-mini") || id.StartsWith("o1-preview") || id.StartsWith("o1-pro") || id.StartsWith("o3-pro")) return [];
        if (id.StartsWith("o1") || id.StartsWith("o3") || id.StartsWith("o4")) return ["low", "medium", "high"];
        return [];
    }

    // Checked against the API in December 2026: every GPT-6 model takes "low" to "max", but only Luna,
    // the first Sol and GPT-6.1 Terra take "none". Astra, GPT-6.1 Sol and GPT-6.2 reject it with HTTP 400.
    private static string[] Gpt6ReasoningEfforts(string id) =>
        IsModelOrSnapshot(id, "gpt-6-luna") || IsModelOrSnapshot(id, "gpt-6-sol") || IsModelOrSnapshot(id, "gpt-6.1-terra")
            ? ["none", "low", "medium", "high", "xhigh", "max"]
            : ["low", "medium", "high", "xhigh", "max"];

    private static bool IsModelOrSnapshot(string id, string model) =>
        id == model || id.StartsWith(model + "-", StringComparison.Ordinal);

    private string? EffectiveReasoningEffort(string modelId)
    {
        var supported = SupportedReasoningEfforts(modelId);
        if (supported.Contains(_reasoningEffort)) return _reasoningEffort;
        if (modelId.StartsWith("gpt-5.5-pro", StringComparison.OrdinalIgnoreCase) || modelId.StartsWith("gpt-5-pro", StringComparison.OrdinalIgnoreCase)) return "high";
        if (supported.Contains("none") && !modelId.StartsWith("gpt-5.5", StringComparison.OrdinalIgnoreCase)) return "none";
        return supported.Contains("medium") ? "medium" : supported.FirstOrDefault();
    }

    // Chat Completions deprecated max_tokens, and reasoning models reject it with HTTP 400. Only the
    // GPT-3.5 and GPT-4 generations, ChatGPT-4o and fine-tunes keep the parameter they were always sent,
    // so a model family this list does not know yet gets the one every current model accepts.
    internal static string OutputTokenParameter(string modelId)
    {
        var lowered = modelId.ToLowerInvariant();
        return lowered.StartsWith("gpt-3.5", StringComparison.Ordinal)
            || lowered.StartsWith("gpt-4", StringComparison.Ordinal)
            || lowered.StartsWith("chatgpt-", StringComparison.Ordinal)
            || lowered.StartsWith("ft:", StringComparison.Ordinal)
            ? "max_tokens"
            : "max_completion_tokens";
    }

    internal static bool SupportsCustomTemperature(string modelId, string? reasoningEffort = null) =>
        ChatCompletionTemperature(modelId, reasoningEffort) is not null;

    internal static double? ChatCompletionTemperature(string modelId, string? reasoningEffort)
    {
        var lowered = modelId.ToLowerInvariant();
        // GPT-6 rejects a temperature unless reasoning effort is "none", so these models keep the provider default.
        if (IsGpt6Model(lowered)) return null;
        if (lowered.StartsWith("gpt-5", StringComparison.Ordinal))
            return (lowered.StartsWith("gpt-5.1") || lowered.StartsWith("gpt-5.2")) && reasoningEffort == "none" ? 0.3 : null;
        if (lowered.StartsWith("o1") || lowered.StartsWith("o3") || lowered.StartsWith("o4")) return null;

        return 0.3;
    }

    internal async Task<IReadOnlyList<PluginModelInfo>> RefreshAvailableLlmModelsAsync(CancellationToken ct = default)
    {
        _lastModelRefreshSucceeded = false;
        if (_authMode == OpenAiAuthMode.ChatGpt)
        {
            var apiRefreshed = !IsConfigured || await RefreshApiCatalogAsync(ct);
            var chatGptModels = await FetchChatGptModelsAsync(ct);
            if (chatGptModels is null)
                return [];

            var catalog = chatGptModels.ToList();
            lock (_catalogLock)
            {
                _host?.SetSetting(ChatGptCatalogSnapshotSettingName, new ChatGptCatalogSnapshot(true, catalog));
                _fetchedChatGptModels = catalog;
                _hasFetchedChatGptCatalog = true;
                NormalizeSelectedLlmModel();
            }

            _host?.NotifyCapabilitiesChanged();
            _lastModelRefreshSucceeded = apiRefreshed;
            return SupportedModels;
        }

        _lastModelRefreshSucceeded = await RefreshApiCatalogAsync(ct);
        return _lastModelRefreshSucceeded ? SupportedModels : [];
    }

    private async Task<bool> RefreshApiCatalogAsync(CancellationToken ct)
    {
        string? apiKey;
        int version;
        lock (_catalogLock) (apiKey, version) = (_apiKey, _catalogVersion);
        if (apiKey is null)
            return false;

        // The button supersedes a background refresh, which would otherwise land after it.
        _apiCatalogRefresh.Cancel();
        var models = await FetchApiModelsAsync(apiKey, ct);
        return models is not null && CommitApiCatalog(models, version, automatic: false, ct);
    }

    /// <summary>
    /// A catalog that only refreshes on request keeps offering retired models. Reloading it once a day
    /// drops them instead of failing every request with HTTP 404. The hourly recheck calls this on a
    /// timer thread, so it reads its state only under the lock. It never touches the ChatGPT login.
    /// </summary>
    private void StartApiCatalogRefreshIfStale()
    {
        string apiKey;
        int version;
        lock (_catalogLock)
        {
            // While a key change writes the secret, the old key is still set. The key change refreshes afterwards.
            if (_host is null || _keyChangePending || _apiKey is not { } key || !_apiCatalogRefresh.IsStale(_apiCatalogFetchedAt))
                return;
            (apiKey, version) = (key, _catalogVersion);
        }

        _apiCatalogRefresh.Start(
            ct => RefreshApiCatalogInBackgroundAsync(apiKey, version, ct),
            error => _host?.Log(PluginLogLevel.Warning, $"OpenAI model refresh failed: {error.GetType().Name}"));
    }

    private async Task RefreshApiCatalogInBackgroundAsync(string apiKey, int version, CancellationToken ct)
    {
        var models = await FetchApiModelsAsync(apiKey, ct);
        if (models is null)
        {
            _host?.Log(PluginLogLevel.Warning, "OpenAI returned no usable model list. Keeping the current list.");
            return;
        }

        CommitApiCatalog(models, version, automatic: true, ct);
    }

    private bool CommitApiCatalog(IReadOnlyList<OpenAiFetchedModel> models, int version, bool automatic, CancellationToken ct)
    {
        var llmModels = models
            .Where(model => IsChatModel(model.Id))
            .OrderBy(model => model.Id, StringComparer.Ordinal)
            .ToList();
        var transcriptionModels = models
            .Where(model => CreateDiscoveredTranscriptionModelEntry(model.Id) is not null)
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        IPluginHostServices host;
        lock (_catalogLock)
        {
            // A result that arrives after deactivation, a key change or an auth-mode change belongs to an
            // old connection.
            if ((automatic && ct.IsCancellationRequested) || version != _catalogVersion || _keyChangePending || _host is null)
                return false;
            host = _host;
            if (automatic && WouldSwitchOffApiModels(llmModels, transcriptionModels))
            {
                host.Log(PluginLogLevel.Warning, "OpenAI returned a model list without text or transcription models. Keeping the current list.");
                return false;
            }

            var fetchedAt = _apiCatalogRefresh.UtcNow;
            host.SetSetting(ApiCatalogSnapshotSettingName, new ApiCatalogSnapshot(true, llmModels, transcriptionModels, fetchedAt));
            _fetchedLlmModels = llmModels;
            _fetchedTranscriptionModels = transcriptionModels;
            _hasFetchedApiCatalog = true;
            _apiCatalogFetchedAt = fetchedAt;
            ApplyTranscriptionCatalog(_fetchedTranscriptionModels);
            NormalizeSelectedLlmModel();
        }

        host.NotifyCapabilitiesChanged();
        return true;
    }

    // The background refresh never empties a list that offers models now: that would switch off text
    // processing or dictation that worked. The button can still apply such a list.
    private bool WouldSwitchOffApiModels(List<OpenAiFetchedModel> llmModels, List<OpenAiFetchedModel> transcriptionModels) =>
        (llmModels.Count == 0 && ModelsForAuthMode(OpenAiAuthMode.ApiKey).Count > 0)
        || (transcriptionModels.Count == 0 && AvailableTranscriptionModelEntries.Count > 0);

    internal Task<IReadOnlyList<OpenAiFetchedModel>?> FetchApiModelsAsync(CancellationToken ct = default) =>
        _apiKey is { } apiKey ? FetchApiModelsAsync(apiKey, ct) : Task.FromResult<IReadOnlyList<OpenAiFetchedModel>?>(null);

    private async Task<IReadOnlyList<OpenAiFetchedModel>?> FetchApiModelsAsync(string apiKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        try
        {
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct);
            var decoded = JsonSerializer.Deserialize<OpenAiModelsResponse>(
                json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (decoded?.Data is not { } apiModels)
                return null;

            return apiModels
                .OfType<OpenAiFetchedModel>()
                .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                .ToList();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal async Task<IReadOnlyList<OpenAiChatGptModel>?> FetchChatGptModelsAsync(
        CancellationToken ct = default)
    {
        if (!HasChatGptCredentials)
            return null;

        try
        {
            var accessToken = await ValidOAuthAccessTokenAsync(ct);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{ChatGptModelsEndpoint}?client_version={Uri.EscapeDataString(PluginVersionValue)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd($"TypeWhisper-OpenAI-Plugin/{PluginVersionValue}");
            request.Headers.TryAddWithoutValidation("originator", "typewhisper");
            if (!string.IsNullOrWhiteSpace(_oauthAccountId))
                request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", _oauthAccountId);

            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var json = await response.Content.ReadAsStringAsync(ct);
            var decoded = JsonSerializer.Deserialize<OpenAiChatGptModelsResponse>(
                json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (decoded?.Models is not { } catalogModels)
                return null;

            var visibleModels = catalogModels
                .OfType<OpenAiChatGptModel>()
                .Where(IsVisibleChatGptModel)
                .DistinctBy(model => model.Slug, StringComparer.OrdinalIgnoreCase)
                .OrderBy(model => model.Priority ?? int.MaxValue)
                .ThenBy(model => model.Slug, StringComparer.Ordinal)
                .ToList();
            if (string.IsNullOrWhiteSpace(_oauthPlanType))
                return visibleModels;

            var planModels = visibleModels
                .Where(model => model.AvailableInPlans is not { Count: > 0 }
                    || model.AvailableInPlans.Contains(_oauthPlanType, StringComparer.OrdinalIgnoreCase))
                .ToList();
            return planModels;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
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

    internal static bool IsChatModel(string id)
    {
        var lowered = id.ToLowerInvariant();
        if (lowered.StartsWith("ft:", StringComparison.Ordinal))
        {
            var parts = lowered.Split(':', 3);
            if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[2])) return false;
            lowered = parts[1];
        }
        var hasChatPrefix = lowered.StartsWith("gpt-", StringComparison.Ordinal)
            || lowered is "o1" or "o3"
            || lowered.StartsWith("o1-", StringComparison.Ordinal)
            || lowered.StartsWith("o3-", StringComparison.Ordinal)
            || lowered.StartsWith("o4-", StringComparison.Ordinal)
            || lowered.StartsWith("chatgpt-", StringComparison.Ordinal);
        if (!hasChatPrefix)
            return false;

        string[] excludeSuffixes = ["-tts", "-embedding"];
        string[] excludeContains =
        [
            "dall-e",
            "whisper",
            "transcribe",
            "tts-",
            "text-embedding",
            "audio",
            "realtime",
            "gpt-live",
            "-instruct",
            "gpt-image",
            "-search"
        ];
        return !excludeSuffixes.Any(suffix => lowered.EndsWith(suffix, StringComparison.Ordinal))
            && !excludeContains.Any(fragment => lowered.Contains(fragment, StringComparison.Ordinal));
    }

    internal static bool IsVisibleChatGptModel(OpenAiChatGptModel model) =>
        !string.IsNullOrWhiteSpace(model.Slug)
        && !string.Equals(model.Visibility, "hide", StringComparison.OrdinalIgnoreCase);

    internal void SetAuthMode(OpenAiAuthMode mode)
    {
        if (_authMode == mode)
            return;

        lock (_catalogLock)
        {
            ApplyLlmSelection(mode, NormalizedLlmModel(mode, preserveUnknownWhenCatalogUnavailable: false), persist: true);
            // The mode decides which text list applies, so a refresh started before the switch is dropped.
            _catalogVersion++;
        }

        _apiCatalogRefresh.Cancel();
        _host?.NotifyCapabilitiesChanged();
        StartApiCatalogRefreshIfStale();
    }

    internal void SelectLlmModel(string modelId)
    {
        lock (_catalogLock)
        {
            if (SupportedModels.All(model => !string.Equals(model.Id, modelId, StringComparison.Ordinal)))
                modelId = SupportedModels.FirstOrDefault()?.Id ?? modelId;

            ApplyLlmSelection(_authMode, modelId, persist: true);
        }
    }

    internal void SetReasoningEffort(string effort)
    {
        _host?.SetSetting(ReasoningEffortSettingName, NormalizeReasoningEffort(effort));
        _reasoningEffort = NormalizeReasoningEffort(effort);
    }

    internal void SetTemperatureMode(string mode)
    {
        _host?.SetSetting(TemperatureModeSettingName, NormalizeTemperatureMode(mode));
        _temperatureMode = NormalizeTemperatureMode(mode);
    }

    internal void SetTemperatureValue(double value)
    {
        _host?.SetSetting(TemperatureValueSettingName, NormalizeTemperatureValue(value));
        _temperatureValue = NormalizeTemperatureValue(value);
    }

    internal async Task LoginWithChatGptInBrowserAsync(CancellationToken ct = default)
    {
        var state = OpenAiOAuthClient.RandomState();
        var pkce = OpenAiOAuthClient.GeneratePkceCodes();
        await using var server = new OpenAiLoopbackOAuthServer(state);
        server.Start();

        var authUri = OpenAiOAuthClient.BuildAuthorizeUri(state, pkce);
        Process.Start(new ProcessStartInfo
        {
            FileName = authUri.ToString(),
            UseShellExecute = true
        });

        var code = await server.WaitForCodeAsync(ct);
        var tokens = await OpenAiOAuthClient.ExchangeAuthorizationCodeAsync(_httpClient, code, pkce, ct);
        await StoreOAuthTokensAsync(tokens, preferredAccountId: null);
        SetAuthMode(OpenAiAuthMode.ChatGpt);
        await RefreshAvailableLlmModelsAsync(ct);
    }

    internal async Task ImportExistingLoginAsync(string? authFilePath = null, CancellationToken ct = default)
    {
        authFilePath ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex",
            "auth.json");

        if (!File.Exists(authFilePath))
            throw new FileNotFoundException("No existing login file was found.", authFilePath);

        var json = await File.ReadAllTextAsync(authFilePath, ct);
        var store = JsonSerializer.Deserialize<OpenAiExistingLoginStore>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Existing login file could not be parsed.");

        if (store.Tokens is null)
            throw new InvalidOperationException("Existing login file could not be parsed.");
        var tokens = new OpenAiOAuthTokenResponse(
            store.Tokens.IdToken,
            store.Tokens.AccessToken,
            store.Tokens.RefreshToken,
            ExpiresIn: null);
        await StoreOAuthTokensAsync(tokens, store.Tokens.AccountId);
        SetAuthMode(OpenAiAuthMode.ChatGpt);
        await RefreshAvailableLlmModelsAsync(ct);
    }

    internal async Task ClearChatGptLoginAsync()
    {
        if (_host is not null)
        {
            // A single protected record is authoritative. An empty record also prevents
            // interrupted cleanup from restoring obsolete split credentials on restart.
            await CommitOAuthSessionAsync(new("", "", null, null, null, null), resetCatalog: true);
        }
        if (_host is not null)
        {
            await _host.DeleteSecretAsync(OAuthAccessTokenSecretName);
            await _host.DeleteSecretAsync(OAuthRefreshTokenSecretName);
            await _host.DeleteSecretAsync(OAuthIdTokenSecretName);
        }
    }

    // ITtsProviderPlugin

    IReadOnlyList<PluginVoiceInfo> ITtsProviderPlugin.AvailableVoices => OpenAiTtsConfiguration.AvailableVoices;
    /// <summary>
    /// Gets the voices exposed by this provider.
    /// </summary>
    public IReadOnlyList<PluginVoiceInfo> AvailableVoices => OpenAiTtsConfiguration.AvailableVoices;
    /// <summary>
    /// Gets the currently selected provider voice identifier.
    /// </summary>
    public string? SelectedVoiceId => _selectedVoiceId ?? OpenAiTtsConfiguration.DefaultVoiceId;

    /// <summary>
    /// Gets the user-facing summary of the current settings.
    /// </summary>
    public string? SettingsSummary
    {
        get
        {
            if (SelectedVoiceId is { } retiredId && OpenAiTtsConfiguration.RetiredVoices.TryGetValue(retiredId, out var retired))
                return $"Voice: {retired} (no longer available); OpenAI";
            var voice = AvailableVoices.FirstOrDefault(v => v.Id == SelectedVoiceId)?.DisplayName
                ?? OpenAiTtsConfiguration.DefaultVoiceId;
            return $"Voice: {voice}; OpenAI";
        }
    }

    /// <summary>
    /// Selects the provider voice used for subsequent speech output.
    /// </summary>
    public void SelectVoice(string? voiceId)
    {
        // Keeping the saved retired voice is not a choice of Marin.
        if (IsRetiredVoice(voiceId) && voiceId == _selectedVoiceId)
            return;
        _host?.SetSetting(SelectedVoiceSettingName, NormalizeVoiceId(voiceId));
        _selectedVoiceId = NormalizeVoiceId(voiceId);
    }

    /// <summary>
    /// Synthesizes speech and returns a playback session.
    /// </summary>
    public bool SupportsPlaybackSelection => true;

    /// <inheritdoc />
    public async Task<ITtsPlaybackSession> SpeakAsync(TtsSpeakRequest request, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("API key not configured");

        var text = request.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return OpenAiInactiveTtsPlaybackSession.Instance;

        if (text.Length > 4000) throw new ArgumentException("Speech is limited to 4,000 characters.");
        var voice = request.VoiceId ?? SelectedVoiceId ?? OpenAiTtsConfiguration.DefaultVoiceId;
        if (!AvailableVoices.Any(v => v.Id == voice))
        {
            throw new ArgumentException(OpenAiTtsConfiguration.RetiredVoices.TryGetValue(voice, out var retired)
                ? $"OpenAI no longer offers the {retired} voice. Choose another voice."
                : "Unknown speech voice.");
        }
        var apiKey = _apiKey!;
        var pcm = await OpenAiRealtimeSpeech.SynthesizeAsync(
            token => _ttsSocketFactory(apiKey, token),
            text,
            voice,
            _ttsInstructions,
            ct);
        if (pcm.Length == 0 || pcm.Length > OpenAiTtsConfiguration.MaxPcmBytes || pcm.Length % 2 != 0)
            throw new InvalidDataException("Speech audio is empty, malformed, or exceeds two minutes.");
        ct.ThrowIfCancellationRequested();
        return _ttsPlaybackFactory is not null ? _ttsPlaybackFactory(pcm)
            : OperatingSystem.IsWindows() ? new OpenAiPcmTtsPlaybackSession(pcm, OpenAiTtsConfiguration.SampleRate, request.OutputDeviceId)
            : throw new PlatformNotSupportedException("Speech playback requires Windows.");
    }

    // API key/settings management for settings view

    internal string? ApiKey => _apiKey;
    internal IPluginLocalization? Loc => _host?.Localization;
    internal string TtsInstructions => _ttsInstructions;

    /// <inheritdoc />
    public async Task SetApiKeyAsync(string apiKey)
    {
        var normalized = NormalizeApiKey(apiKey);
        var wasConfigured = IsConfigured;
        var hadFetchedModels = _hasFetchedApiCatalog || _fetchedTranscriptionModels.Count > 0;
        var changed = !string.Equals(_apiKey, normalized, StringComparison.Ordinal);

        if (_host is not null)
        {
            if (changed)
            {
                // The catalog belongs to the old account, and a refresh still running for it must not land. Until the
                // new key is in place, no refresh may save a list either: one started now still sends the old key.
                lock (_catalogLock) { _catalogVersion++; _keyChangePending = true; }
                _apiCatalogRefresh.Cancel();
            }

            try
            {
                var previousCatalog = new ApiCatalogSnapshot(_hasFetchedApiCatalog, _fetchedLlmModels, _fetchedTranscriptionModels,
                    _apiCatalogFetchedAt);
                if (changed)
                    _host.SetSetting(ApiCatalogSnapshotSettingName, new ApiCatalogSnapshot(false, [], []));

                try
                {
                    if (normalized is null)
                        await _host.DeleteSecretAsync(ApiKeySecretName);
                    else
                        await _host.StoreSecretAsync(ApiKeySecretName, normalized);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (changed)
                    {
                        try
                        {
                            // A host can throw after committing a secret. Restore only for the unchanged key.
                            var savedKey = NormalizeApiKey(await _host.LoadSecretAsync(ApiKeySecretName));
                            if (string.Equals(savedKey, _apiKey, StringComparison.Ordinal))
                                _host.SetSetting(ApiCatalogSnapshotSettingName, previousCatalog);
                        }
                        catch (Exception restoreError) when (restoreError is not OutOfMemoryException)
                        { _host.Log(PluginLogLevel.Warning, "Could not restore the previous model catalog after a failed API key change."); }
                    }
                    throw;
                }

                lock (_catalogLock)
                {
                    _apiKey = normalized;
                    if (changed)
                    {
                        // A refresh that started during the secret write captured the old key with the new version.
                        _catalogVersion++;
                        _fetchedLlmModels = [];
                        _hasFetchedApiCatalog = false;
                        _fetchedTranscriptionModels = [];
                        _apiCatalogFetchedAt = null;
                        // The built-in lists stand in until the new account's catalog arrives.
                        ApplyTranscriptionCatalog(_fetchedTranscriptionModels);
                        NormalizeSelectedLlmModel(preserveUnknownWhenCatalogUnavailable: true);
                    }
                }
            }
            finally
            {
                // Also after a failed write, so later refreshes can save again.
                if (changed) lock (_catalogLock) _keyChangePending = false;
            }

            if (changed && (wasConfigured != IsConfigured || hadFetchedModels))
                _host.NotifyCapabilitiesChanged();
            if (changed)
                StartApiCatalogRefreshIfStale();
        }
    }

    internal void SetTtsInstructions(string instructions)
    {
        _host?.SetSetting(TtsInstructionsSettingName, instructions.Trim());
        _ttsInstructions = instructions.Trim();
    }

    internal async Task<bool> ValidateApiKeyAsync(string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        try
        {
            using var response = await _httpClient.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Releases resources held by the instance.
    /// </summary>
    public void Dispose()
    {
        _apiCatalogRefresh.Dispose();
        _oauthRefreshLock.Dispose();
        _httpClient.Dispose();
    }

    private IReadOnlyList<TranscriptionModelEntry> AvailableTranscriptionModelEntries =>
        _hasFetchedApiCatalog || _availableTranscriptionModelEntries.Count > 0
            ? _availableTranscriptionModelEntries
            : BuiltInTranscriptionModelEntries;

    // Built-in models past their shutdown date are left out, so the list used before the first catalog
    // fetch never offers a model that fails. A fetched catalog is authoritative: OpenAI drops retired models.
    private IReadOnlyList<TranscriptionModelEntry> BuiltInTranscriptionModelEntries =>
        FallbackTranscriptionModelEntries
            .Where(entry => entry.ShutdownOn is not { } shutdown
                || DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime) < shutdown)
            .ToList();

    private IReadOnlyList<PluginModelInfo> AvailableChatGptModels =>
        _hasFetchedChatGptCatalog
            ? _fetchedChatGptModels
                .Select(model => new PluginModelInfo(
                    model.Slug,
                    string.IsNullOrWhiteSpace(model.DisplayName)
                        ? model.Slug
                        : model.DisplayName))
                .ToList()
            : FallbackChatGptModels;

    // Resolved on every use, so a built-in model that reaches its shutdown date while the app runs
    // falls back without waiting for a catalog fetch.
    private TranscriptionModelEntry? SelectedModelEntry =>
        AvailableTranscriptionModelEntries.Count == 0 ? null : ResolveTranscriptionModel(_preferredTranscriptionModelId);

    // A selection the user makes: it is saved and becomes the choice that later lists resolve.
    private void SelectModelCore(string modelId)
    {
        if (AvailableTranscriptionModelEntries.Count == 0)
        {
            _host?.SetSetting<string?>(SelectedModelSettingName, null);
            _preferredTranscriptionModelId = null;
            return;
        }
        var entry = ResolveTranscriptionModel(modelId);
        _host?.SetSetting(SelectedModelSettingName, entry.Id);
        _preferredTranscriptionModelId = entry.Id;
    }

    /// <summary>
    /// Uses the saved model only while the current list offers it, so a retired model falls back to GPT
    /// Transcribe instead of failing every request with HTTP 404. The saved value stays and applies again
    /// once a later list offers it.
    /// </summary>
    private TranscriptionModelEntry ResolveTranscriptionModel(string? modelId) =>
        AvailableTranscriptionModelEntries.FirstOrDefault(model =>
            string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase))
        ?? AvailableTranscriptionModelEntries.FirstOrDefault(model =>
            string.Equals(model.Id, FallbackTranscriptionModelEntries[0].Id, StringComparison.OrdinalIgnoreCase))
        ?? AvailableTranscriptionModelEntries[0];

    private void ApplyTranscriptionCatalog(IReadOnlyList<OpenAiFetchedModel> models)
    {
        var discoveredModels = models
            .Select(model => CreateDiscoveredTranscriptionModelEntry(model.Id))
            .Where(model => model is not null)
            .Select(model => model!)
            .DistinctBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(model => TranscriptionModelFamilyOrder(model.Id))
            .ThenBy(model => IsBaseTranscriptionModel(model.Id) ? 0 : 1)
            .ThenBy(model => model.Id, StringComparer.Ordinal)
            .ToList();
        // Without a fetched or cached list, AvailableTranscriptionModelEntries reads the dated built-in list live.
        _availableTranscriptionModelEntries = discoveredModels;
    }

    private static TranscriptionModelEntry? CreateDiscoveredTranscriptionModelEntry(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)
            || modelId.Contains("diarize", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var template = FallbackTranscriptionModelEntries.FirstOrDefault(candidate =>
            MatchesModelFamily(modelId, candidate.Id));
        return template is null
            ? null
            : template with
            {
                Id = modelId,
                DisplayName = string.Equals(modelId, template.Id, StringComparison.OrdinalIgnoreCase)
                    ? template.DisplayName
                    : modelId,
                ApiModelName = modelId,
            };
    }

    private static bool MatchesModelFamily(string modelId, string baseModelId) =>
        string.Equals(modelId, baseModelId, StringComparison.OrdinalIgnoreCase)
        || modelId.StartsWith($"{baseModelId}-", StringComparison.OrdinalIgnoreCase);

    private static int TranscriptionModelFamilyOrder(string modelId)
    {
        for (var index = 0; index < FallbackTranscriptionModelEntries.Count; index++)
        {
            if (MatchesModelFamily(modelId, FallbackTranscriptionModelEntries[index].Id))
                return index;
        }

        return int.MaxValue;
    }

    private static bool IsBaseTranscriptionModel(string modelId) =>
        FallbackTranscriptionModelEntries.Any(model =>
            string.Equals(model.Id, modelId, StringComparison.OrdinalIgnoreCase));

    private static async Task<WebSocket> ConnectSpeechSocketAsync(string apiKey, CancellationToken ct)
    {
        var ws = OpenAiRealtimeStreamingSession.CreateConfiguredWebSocket(apiKey);
        // A rejected upgrade (wrong key, missing access, rate limit) only shows in the HTTP response.
        ws.Options.CollectHttpResponseDetails = true;
        try
        {
            await ws.ConnectAsync(OpenAiTtsConfiguration.RealtimeUri, ct);
            return ws;
        }
        catch (WebSocketException ex) when (ws.HttpStatusCode != 0)
        {
            var status = (int)ws.HttpStatusCode;
            var retryAfter = ws.HttpResponseHeaders?.TryGetValue("Retry-After", out var values) == true
                && int.TryParse(values.FirstOrDefault(), out var seconds) ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
            ws.Dispose();
            throw OpenAiRealtimeSpeech.CreateHandshakeFailure(status, retryAfter, ex);
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    private async Task<string> ValidOAuthAccessTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_oauthAccessToken)
            && _oauthExpiresAt is { } expiresAt
            && expiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
        {
            return _oauthAccessToken;
        }

        await _oauthRefreshLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrWhiteSpace(_oauthAccessToken)
                && _oauthExpiresAt is { } refreshedExpiresAt
                && refreshedExpiresAt > DateTimeOffset.UtcNow.AddSeconds(60))
            {
                return _oauthAccessToken;
            }

            if (string.IsNullOrWhiteSpace(_oauthRefreshToken))
                throw new PluginRequestException(
                    "ChatGPT login is not configured.",
                    PluginRequestFailureKind.Configuration);

            var refreshed = await OpenAiOAuthClient.RefreshTokenAsync(_httpClient, _oauthRefreshToken, ct);
            await StoreOAuthTokensAsync(refreshed, _oauthAccountId, _oauthPlanType);
            return refreshed.AccessToken;
        }
        finally
        {
            _oauthRefreshLock.Release();
        }
    }

    private async Task StoreOAuthTokensAsync(OpenAiOAuthTokenResponse tokens, string? preferredAccountId, string? fallbackPlanType = null)
    {
        var metadata = OpenAiOAuthClient.ExtractMetadata(tokens, preferredAccountId, fallbackPlanType);
        var accountChanged = !string.Equals(
            _oauthAccountId,
            metadata.AccountId,
            StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(tokens.AccessToken) || string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new InvalidDataException("ChatGPT did not return a complete login.");
        var session = new SavedOAuthSession(tokens.AccessToken, tokens.RefreshToken, tokens.IdToken,
            metadata.AccountId, metadata.PlanType, metadata.ExpiresAt);
        await CommitOAuthSessionAsync(session, accountChanged);
    }

    private async Task CommitOAuthSessionAsync(SavedOAuthSession session, bool resetCatalog)
    {
        if (_host is null) throw new InvalidOperationException("The plugin is not active.");
        var previousCatalog = new ChatGptCatalogSnapshot(_hasFetchedChatGptCatalog, _fetchedChatGptModels);
        var previousSession = resetCatalog ? await _host.LoadSecretAsync(OAuthSessionSecretName) : null;
        if (resetCatalog)
            _host.SetSetting(ChatGptCatalogSnapshotSettingName, new ChatGptCatalogSnapshot(false, []));
        try { await _host.StoreSecretAsync(OAuthSessionSecretName, JsonSerializer.Serialize(session)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (resetCatalog)
            {
                try
                {
                    if (string.Equals(await _host.LoadSecretAsync(OAuthSessionSecretName), previousSession, StringComparison.Ordinal))
                        _host.SetSetting(ChatGptCatalogSnapshotSettingName, previousCatalog);
                }
                catch (Exception restoreError) when (restoreError is not OutOfMemoryException)
                { _host.Log(PluginLogLevel.Warning, "Could not restore the previous model catalog after a failed ChatGPT account change."); }
            }
            throw;
        }
        lock (_catalogLock)
        {
            ApplyOAuthSession(session);
            if (resetCatalog)
            {
                _fetchedChatGptModels = [];
                _hasFetchedChatGptCatalog = false;
            }
            NormalizeSelectedLlmModel();
        }

        _host.NotifyCapabilitiesChanged();
    }

    private void ApplyOAuthSession(SavedOAuthSession session)
    {
        _oauthAccessToken = session.AccessToken;
        _oauthRefreshToken = session.RefreshToken;
        _oauthIdToken = session.IdToken;
        _oauthAccountId = session.AccountId;
        _oauthPlanType = session.PlanType;
        _oauthExpiresAt = session.ExpiresAt;
    }

    // Resolves the text model in use from the saved choice. Lists never overwrite the saved choice.
    private void NormalizeSelectedLlmModel(bool preserveUnknownWhenCatalogUnavailable = false) =>
        _selectedLlmModelId = NormalizedLlmModel(_authMode, preserveUnknownWhenCatalogUnavailable);

    // A selection the user makes, or a connection-method switch: it is saved and becomes the choice.
    private void ApplyLlmSelection(OpenAiAuthMode mode, string? modelId, bool persist)
    {
        if (persist) _host?.SetSetting(LlmSelectionSettingName, new LlmSelectionSnapshot(mode.ToStorageValue(), modelId));
        _authMode = mode;
        _preferredLlmModelId = modelId;
        _selectedLlmModelId = modelId;
    }

    /// <summary>
    /// Uses the saved model only while the current list offers it, so a retired model falls back to a
    /// default instead of failing every request with HTTP 404. The saved value applies again once a later
    /// list offers it. Without a fetched list, an unknown saved model stays: the built-in list is a guess.
    /// </summary>
    private string? NormalizedLlmModel(OpenAiAuthMode mode, bool preserveUnknownWhenCatalogUnavailable)
    {
        var available = ModelsForAuthMode(mode);
        var hasFetchedCatalog = mode == OpenAiAuthMode.ChatGpt ? _hasFetchedChatGptCatalog : _hasFetchedApiCatalog;
        if (available.Count == 0)
            return hasFetchedCatalog ? null : _preferredLlmModelId;

        if (_preferredLlmModelId is { } preferred)
        {
            if (available.Any(model => string.Equals(model.Id, preferred, StringComparison.Ordinal)))
                return preferred;
            if (preserveUnknownWhenCatalogUnavailable && !hasFetchedCatalog)
                return preferred;
        }

        return DefaultLlmModel(mode, available);
    }

    // A fetched API list is sorted by ID, so its first entry is not a sensible default. The ChatGPT
    // catalog is sorted by priority and keeps its first entry.
    private static string DefaultLlmModel(OpenAiAuthMode mode, IReadOnlyList<PluginModelInfo> available) =>
        mode == OpenAiAuthMode.ChatGpt
            ? available[0].Id
            : FallbackLlmModels
                .Select(fallback => available.FirstOrDefault(model => string.Equals(model.Id, fallback.Id, StringComparison.Ordinal))?.Id)
                .FirstOrDefault(id => id is not null)
                ?? available[0].Id;

    private double? ResolvedTemperature(string modelId)
    {
        if (_temperatureMode != TemperatureModeCustom)
            return null;

        return SupportsCustomTemperature(
            modelId,
            EffectiveReasoningEffort(modelId))
            ? _temperatureValue
            : null;
    }

    private static DateTimeOffset? LoadExpiresAt(IPluginHostServices host)
    {
        try
        {
            var value = host.GetSetting<DateTimeOffset?>(OAuthExpiresAtSettingName);
            return value == default ? null : value;
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeApiKey(string? apiKey) =>
        string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    private static string? NormalizeLanguage(string? language)
    {
        var normalizedLanguage = language?.Trim();
        return string.IsNullOrWhiteSpace(normalizedLanguage)
            || normalizedLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : normalizedLanguage;
    }

    private static IReadOnlyList<string> NormalizeLanguageHints(IReadOnlyList<string> languageHints)
    {
        var normalizedLanguageHints = new List<string>();
        foreach (var languageHint in languageHints)
        {
            if (NormalizeLanguage(languageHint) is not { } normalizedLanguage
                || normalizedLanguageHints.Contains(normalizedLanguage, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            normalizedLanguageHints.Add(normalizedLanguage);
        }

        return normalizedLanguageHints;
    }

    private static string NormalizeReasoningEffort(string? effort) =>
        effort is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max" ? effort : "medium";

    private static string NormalizeTemperatureMode(string? mode) =>
        string.Equals(mode, TemperatureModeCustom, StringComparison.OrdinalIgnoreCase)
            ? TemperatureModeCustom
            : TemperatureModeProviderDefault;

    private static double NormalizeTemperatureValue(double? value) =>
        Math.Clamp(value ?? 0.3, 0.0, 2.0);

    private static bool IsRetiredVoice(string? voiceId) =>
        voiceId is not null && OpenAiTtsConfiguration.RetiredVoices.ContainsKey(voiceId);

    private static string NormalizeVoiceId(string? voiceId) =>
        !string.IsNullOrWhiteSpace(voiceId)
        && OpenAiTtsConfiguration.AvailableVoices.Any(v => v.Id == voiceId)
            ? voiceId
            : OpenAiTtsConfiguration.DefaultVoiceId;

    private sealed record TranscriptionModelEntry(
        string Id,
        string DisplayName,
        string ApiModelName,
        string? ResponseFormat,
        bool SupportsTranslation,
        TranscriptionTransport Transport = TranscriptionTransport.Rest,
        TranscriptionLanguageFormat LanguageFormat = TranscriptionLanguageFormat.Singular,
        bool SupportsDictionaryTerms = false,
        DateOnly? ShutdownOn = null)
    {
        public bool SupportsStreaming => Transport == TranscriptionTransport.Realtime;
    }

    private enum TranscriptionTransport
    {
        Rest,
        Realtime,
    }

    private enum TranscriptionLanguageFormat
    {
        Singular,
        Plural,
    }

    private sealed record OpenAiModelsResponse(List<OpenAiFetchedModel?> Data);
    // FetchedAt sits next to the lists, so one write keeps both consistent and a key change clears both.
    internal sealed record ApiCatalogSnapshot(bool HasFetched, List<OpenAiFetchedModel> LlmModels, List<OpenAiFetchedModel> TranscriptionModels,
        [property: JsonConverter(typeof(FetchDateConverter))] DateTimeOffset? FetchedAt = null);

    /// <summary>
    /// Reads a damaged fetch date as "no date", so the catalog refreshes instead of failing to load.
    /// </summary>
    private sealed class FetchDateConverter : JsonConverter<DateTimeOffset?>
    {
        public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var value))
                return value.ToUniversalTime();
            reader.Skip();
            return null;
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
        {
            if (value is { } fetchedAt)
                writer.WriteStringValue(fetchedAt.ToUniversalTime());
            else
                writer.WriteNullValue();
        }
    }
    internal sealed record ChatGptCatalogSnapshot(bool HasFetched, List<OpenAiChatGptModel> Models);
    internal sealed record LlmSelectionSnapshot(string AuthMode, string? ModelId);
    private sealed record OpenAiChatGptModelsResponse(List<OpenAiChatGptModel?> Models);
}
