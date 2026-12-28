using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;

using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.CohereTranscribe;

/// <summary>
/// Provides fully local Cohere Transcribe inference on Windows through CrispASR.
/// </summary>
public sealed partial class CohereTranscribePlugin : IPcmTranscriptionEnginePlugin, IPluginTextSettings, IPluginSettingsActions
{
    internal const string ModelId = CohereModelCatalog.DefaultModelId;
    internal const string HuggingFaceTokenSecretName = PluginHuggingFaceTokenHelper.StorageKey;

    private static readonly IReadOnlyList<string> Languages =
        ["en", "de", "fr", "it", "es", "pt", "el", "nl", "pl", "vi", "zh", "ar", "ja", "ko"];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient? _huggingFaceTokenValidationClient;
    private readonly Func<TranscriptionAccelerationPreference, IReadOnlyList<CrispAsrBackend>> _resolveBackends = GetBackendCandidatesForCurrentMachine;
    private ICohereLocalAssetManager? _assets;
    private ICrispAsrServer? _server;
    private IPluginHostServices? _host;
    private string? _selectedModelId;
    private string? _loadedModelId;
    private string? _huggingFaceToken;
    private bool _disposed;
    private TranscriptionAccelerationPreference _accelerationPreference =
        TranscriptionAccelerationPreference.Auto;
    private TranscriptionAccelerationStatus _accelerationStatus = new(
        TranscriptionAccelerationBackend.Cpu,
        "Not loaded",
        "The best available local runtime will be selected when the model loads.");

    /// <summary>
    /// Initializes a new instance of the Cohere Transcribe plugin.
    /// </summary>
    public CohereTranscribePlugin()
    {
    }

    internal CohereTranscribePlugin(
        ICohereLocalAssetManager assets,
        ICrispAsrServer server,
        HttpClient? huggingFaceTokenValidationClient = null,
        Func<TranscriptionAccelerationPreference, IReadOnlyList<CrispAsrBackend>>? resolveBackends = null)
    {
        _assets = assets;
        _server = server;
        _huggingFaceTokenValidationClient = huggingFaceTokenValidationClient;
        _resolveBackends = resolveBackends ?? GetBackendCandidatesForCurrentMachine;
    }

    /// <summary>
    /// Gets the stable plugin identifier used by the host.
    /// </summary>
    public string PluginId => "com.typewhisper.cohere-transcribe";

    /// <summary>
    /// Gets the plugin name displayed by the host.
    /// </summary>
    public string PluginName => "Cohere Transcribe (Local)";

    /// <summary>
    /// Gets the plugin version reported to the host.
    /// </summary>
    public string PluginVersion => "1.3.3";

    /// <inheritdoc />
    public bool SupportsLocalLivePreview => true;

    /// <summary>
    /// Gets the stable transcription provider identifier.
    /// </summary>
    public string ProviderId => "cohere-transcribe";

    /// <summary>
    /// Gets the provider name displayed in the model manager.
    /// </summary>
    public string ProviderDisplayName => "Cohere Transcribe (Local)";

    /// <summary>
    /// Gets whether the local runtime platform is supported.
    /// </summary>
    /// <inheritdoc />
    public bool IsConfigured =>
        OperatingSystem.IsWindows()
        && RuntimeInformation.ProcessArchitecture == Architecture.X64
        && _selectedModelId is { } selected
        && (_loadedModelId == selected && _server?.IsRunning == true || IsModelDownloaded(selected));

    /// <summary>
    /// Gets the available local Cohere transcription models.
    /// </summary>
    public IReadOnlyList<PluginModelInfo> TranscriptionModels { get; } =
        CohereModelCatalog.All
            .Select(model => new PluginModelInfo(model.Id, model.DisplayName)
            {
                SizeDescription = model.SizeDescription,
                EstimatedSizeMB = model.EstimatedSizeMB,
                IsRecommended = model.IsRecommended,
                LanguageCount = 14
            })
            .ToArray();

    /// <summary>
    /// Gets the currently selected model identifier.
    /// </summary>
    public string? SelectedModelId => _selectedModelId;

    /// <summary>
    /// Gets whether speech-to-English translation is supported.
    /// </summary>
    public bool SupportsTranslation => false;

    /// <summary>
    /// Gets whether the host can download the model and runtime.
    /// </summary>
    public bool SupportsModelDownload => true;

    /// <summary>
    /// Gets whether individual Cohere model quantizations can be removed.
    /// </summary>
    public bool SupportsModelRemoval => true;

    /// <summary>
    /// Gets the language codes supported by Cohere Transcribe.
    /// </summary>
    public IReadOnlyList<string> SupportedLanguages => Languages;

    /// <summary>
    /// Gets the local acceleration backends offered on Windows.
    /// </summary>
    public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends { get; } =
    [
        TranscriptionAccelerationBackend.Cpu,
        TranscriptionAccelerationBackend.NvidiaCuda,
        TranscriptionAccelerationBackend.AmdVulkan
    ];

    /// <summary>
    /// Gets the requested acceleration preference.
    /// </summary>
    public TranscriptionAccelerationPreference AccelerationPreference => _accelerationPreference;

    /// <summary>
    /// Gets the active acceleration status.
    /// </summary>
    public TranscriptionAccelerationStatus AccelerationStatus =>
        _loadedModelId is not null && _server?.IsRunning != true
            ? CreatePendingStatus(_accelerationPreference)
            : _accelerationStatus;

    // Why the host refuses every download now, or null. Hosts that do not know this setting answer null too.
    private string? DownloadRefusal =>
        _host?.GetSetting<string>(PluginHostSettings.ModelDownloadRefusal) is { Length: > 0 } refusal ? refusal : null;

    /// <summary>
    /// Activates the plugin and prepares its isolated asset storage.
    /// </summary>
    public async Task ActivateAsync(IPluginHostServices host)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(host);

        _host = host;
        _assets ??= new CohereLocalAssetManager(host.PluginAssetDirectory, downloadRefusal: () => DownloadRefusal);
        _server ??= new CrispAsrServer(host.Log);
        string? storedToken = null;
        try { storedToken = await host.LoadSecretAsync(HuggingFaceTokenSecretName); }
        catch (Exception exception) when (IsExpectedSecretStorageFailure(exception))
        { host.Log(PluginLogLevel.Warning, "The optional Hugging Face credential could not be read. Public downloads remain available."); }
        try
        {
            _huggingFaceToken = PluginHuggingFaceTokenHelper.NormalizeToken(storedToken);
        }
        catch (ArgumentException)
        {
            _huggingFaceToken = null;
            host.Log(
                PluginLogLevel.Warning,
                "Ignoring and removing the stored Hugging Face token because it is malformed.");
            try
            {
                await host.DeleteSecretAsync(HuggingFaceTokenSecretName);
            }
            catch (Exception exception) when (IsExpectedSecretStorageFailure(exception))
            {
                host.Log(
                    PluginLogLevel.Warning,
                    $"The malformed Hugging Face token could not be removed: {exception.Message}");
            }
        }

        _assets.SetHuggingFaceToken(_huggingFaceToken);
        if (Enum.TryParse<TranscriptionAccelerationPreference>(host.GetSetting<string>("acceleration"), out var preference)
            && preference is TranscriptionAccelerationPreference.Auto or TranscriptionAccelerationPreference.Cpu
                or TranscriptionAccelerationPreference.NvidiaCuda or TranscriptionAccelerationPreference.AmdVulkan)
            SetAccelerationPreference(preference);

        var persistedModel = host.GetSetting<string>("selectedModel");
        _selectedModelId = CohereModelCatalog.Contains(persistedModel) ? persistedModel : null;

        host.Log(
            PluginLogLevel.Info,
            $"Activated local Cohere Transcribe support (CrispASR {CohereLocalAssetManager.Transcribe2CrispAsrVersion} for Transcribe 2, "
            + $"{CohereLocalAssetManager.CrispAsrVersion} for 03-2026).");
    }

    /// <summary>
    /// Deactivates the plugin and stops its loopback-only sidecar process.
    /// </summary>
    public async Task DeactivateAsync()
    {
        await UnloadModelAsync();
        _assets?.SetHuggingFaceToken(null);
        _huggingFaceToken = null;
        _host = null;
    }

    /// <summary>
    /// Selects a Cohere Transcribe quantization.
    /// </summary>
    public void SelectModel(string modelId)
    {
        ValidateModelId(modelId);
        _host?.SetSetting("selectedModel", modelId);
        _selectedModelId = modelId;
    }

    /// <summary>
    /// Gets whether all pinned model files and a compatible runtime are present.
    /// </summary>
    public bool IsModelDownloaded(string modelId)
    {
        ValidateModelId(modelId);
        if (_assets?.IsModelInstalled(modelId) != true) return false;
        var family = GetFamily(modelId);
        try { return GetBackendCandidates().Any(backend => _assets.IsRuntimeInstalled(family, backend)); }
        catch (Exception error) when (error is not OutOfMemoryException) { return false; }
    }

    /// <summary>
    /// Downloads and verifies the local model plus the selected Windows runtime.
    /// </summary>
    public async Task DownloadModelAsync(
        string modelId,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        ValidateModelId(modelId);
        EnsureSupportedPlatform();
        var assets = GetAssets();
        var family = GetFamily(modelId);

        await _gate.WaitAsync(cancellationToken);
        var previousStatus = _accelerationStatus;
        try
        {
            _accelerationStatus = new(
                TranscriptionAccelerationBackend.Cpu,
                "Downloading local model",
                CohereModelCatalog.Resolve(modelId).UsesAuxiliaryModels
                    ? "Downloading SHA-256 verified Cohere, VAD, and language-ID files."
                    : "Downloading the SHA-256 verified Cohere model file.");

            var candidates = GetPreferredBackendCandidates(assets, family);
            var initialBackend = candidates[0];
            var modelTransferSize = assets.GetModelTransferSize(modelId);
            var totalBytes = modelTransferSize + assets.GetRuntimeTransferSize(family, initialBackend);

            var modelProgress = progress is null
                ? null
                : new Progress<ArtifactTransferProgress>(value =>
                    progress.Report(totalBytes <= 0
                        ? 0
                        : Math.Clamp((double)value.BytesTransferred / totalBytes, 0, 1)));

            await assets.EnsureModelAsync(modelId, modelProgress, cancellationToken);

            Exception? lastError = null;
            ModelDownloadRefusedException? refused = null;
            foreach (var backend in candidates)
            {
                try
                {
                    var runtimeSize = assets.GetRuntimeTransferSize(family, backend);
                    var runtimeTotal = modelTransferSize + runtimeSize;
                    var runtimeProgress = progress is null
                        ? null
                        : new Progress<ArtifactTransferProgress>(value =>
                            progress.Report(Math.Clamp(
                                (double)(modelTransferSize + value.BytesTransferred) / runtimeTotal,
                                0,
                                1)));

                    _accelerationStatus = CreateInstallingStatus(backend, family);
                    await assets.EnsureRuntimeAsync(family, backend, runtimeProgress, cancellationToken);
                    progress?.Report(1);
                    _accelerationStatus = CreatePendingStatus(_accelerationPreference);
                    return;
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException
                    && (_accelerationPreference == TranscriptionAccelerationPreference.Auto || candidates.Count > 1))
                {
                    if (exception is ModelDownloadRefusedException refusal) refused = refusal;
                    else lastError = exception;
                    _host?.Log(
                        PluginLogLevel.Warning,
                        $"{GetBackendDisplayName(backend)} runtime download failed; trying the next local backend: {exception.Message}");
                }
            }

            if (refused is not null)
                throw new ModelDownloadRefusedException(refused.Message, lastError);
            throw lastError ?? new InvalidOperationException("No compatible CrispASR runtime is available.");
        }
        catch (OperationCanceledException)
        {
            _accelerationStatus = CreatePendingStatus(_accelerationPreference);
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _accelerationStatus = CreateUnavailableStatus(_accelerationPreference, exception.Message);
            throw;
        }
        finally
        {
            if (_loadedModelId is not null && _server is { IsRunning: true })
                _accelerationStatus = previousStatus;
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops the active sidecar when necessary and removes one model quantization.
    /// Shared VAD, language-ID, and runtime assets are retained.
    /// </summary>
    public async Task RemoveModelAsync(string modelId, CancellationToken cancellationToken)
    {
        ValidateModelId(modelId);
        if (string.Equals(_loadedModelId, modelId, StringComparison.Ordinal))
            await UnloadModelAsync();

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_selectedModelId == modelId)
            {
                _host?.SetSetting<string?>("selectedModel", null);
                _selectedModelId = null;
            }
            await GetAssets().RemoveModelAsync(modelId, cancellationToken);
            _host?.NotifyCapabilitiesChanged();
            if (_loadedModelId is null || _server?.IsRunning != true)
                _accelerationStatus = CreatePendingStatus(_accelerationPreference);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Loads the verified model into a persistent loopback-only CrispASR process.
    /// </summary>
    public async Task LoadModelAsync(string modelId, CancellationToken cancellationToken)
    {
        ValidateModelId(modelId);
        EnsureSupportedPlatform();

        var assets = GetAssets();
        var family = GetFamily(modelId);
        if (!assets.IsModelInstalled(modelId))
        {
            if (DownloadRefusal is { } refusal)
                throw new ModelDownloadRefusedException(refusal);
            throw new FileNotFoundException(
                "Cohere Transcribe model files are not downloaded. Download the model first.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Rehash cached weights and auxiliary models before starting native inference.
            await assets.EnsureModelAsync(modelId, progress: null, cancellationToken);
            var server = GetServer();
            IReadOnlyList<CrispAsrBackend> candidates;
            try
            {
                candidates = GetPreferredBackendCandidates(assets, family);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            { _accelerationStatus = CreateUnavailableStatus(_accelerationPreference, error.Message); throw; }
            Exception? lastError = null;
            ModelDownloadRefusedException? refused = null;

            foreach (var backend in candidates)
            {
                try
                {
                    if (server.IsRunning
                        && server.ActiveBackend == backend
                        && string.Equals(_loadedModelId, modelId, StringComparison.Ordinal))
                    {
                        _accelerationStatus = CreateLoadedStatus(backend, family, fallbackDetail: null);
                        return;
                    }

                    _accelerationStatus = CreateInstallingStatus(backend, family);
                    await assets.EnsureRuntimeAsync(family, backend, progress: null, cancellationToken);

                    _accelerationStatus = new(
                        TranscriptionAccelerationBackend.Cpu,
                        $"Loading with {GetBackendDisplayName(backend)}",
                        "Starting the local Cohere Transcribe runtime.");

                    var configuration = new CrispAsrServerConfiguration(
                        modelId,
                        assets.GetRuntimeExecutablePath(family, backend),
                        assets.GetModelPaths(modelId),
                        backend,
                        GetRecommendedThreadCount(Environment.ProcessorCount));

                    _loadedModelId = null;
                    await server.StartAsync(configuration, cancellationToken);

                    _loadedModelId = modelId;
                    _accelerationStatus = CreateLoadedStatus(
                        backend,
                        family,
                        (lastError ?? refused) is { } failure
                            ? $"Automatic fallback after another local backend failed: {failure.Message}"
                            : null);
                    return;
                }
                catch (Exception exception) when (
                    exception is not OperationCanceledException
                    && (_accelerationPreference == TranscriptionAccelerationPreference.Auto || candidates.Count > 1))
                {
                    if (exception is ModelDownloadRefusedException refusal) refused = refusal;
                    else lastError = exception;
                    _loadedModelId = null;
                    await server.StopAsync();
                    _host?.Log(
                        PluginLogLevel.Warning,
                        $"{GetBackendDisplayName(backend)} could not load Cohere Transcribe; trying the next local backend: {exception.Message}");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _loadedModelId = null;
                    await server.StopAsync();
                    _accelerationStatus = CreateUnavailableStatus(
                        _accelerationPreference,
                        exception.Message);
                    throw;
                }
            }

            _accelerationStatus = new(
                TranscriptionAccelerationBackend.Cpu,
                "Local runtime error",
                refused?.Message ?? lastError?.Message ?? "No compatible CrispASR runtime is available.");
            _loadedModelId = null;
            // A runtime that could have replaced the failed one is missing; the log names what failed.
            if (refused is not null)
                throw new ModelDownloadRefusedException(refused.Message, lastError);
            throw new InvalidOperationException(
                "Cohere Transcribe could not start with any available local runtime.",
                lastError);
        }
        catch (OperationCanceledException)
        {
            _accelerationStatus = _loadedModelId is { } loadedModelId && _server is { IsRunning: true, ActiveBackend: { } backend }
                ? CreateLoadedStatus(backend, GetFamily(loadedModelId), fallbackDetail: null)
                : CreatePendingStatus(_accelerationPreference);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Applies the host-selected acceleration preference.
    /// </summary>
    public void SetAccelerationPreference(TranscriptionAccelerationPreference preference)
    {
        _accelerationPreference = preference;

        if (preference == TranscriptionAccelerationPreference.AmdRocm)
        {
            _accelerationStatus = new(
                TranscriptionAccelerationBackend.Cpu,
                "ROCm unavailable",
                "CrispASR currently provides CPU, CUDA, and Vulkan runtimes for this Windows plugin.");
            return;
        }

        if (_server is { IsRunning: true, ActiveBackend: { } activeBackend })
        {
            var loadedFamily = _loadedModelId is { } loadedModelId ? GetFamily(loadedModelId) : CohereModelFamily.Transcribe2;
            if (preference == TranscriptionAccelerationPreference.Auto)
            {
                _accelerationStatus = CreateLoadedStatus(activeBackend, loadedFamily,
                    "Automatic selection prefers an installed compatible runtime on the next load.");
                return;
            }
            var preferredBackend = GetPreferredBackendForStatus(preference);
            _accelerationStatus = preferredBackend == activeBackend
                ? CreateLoadedStatus(activeBackend, loadedFamily, fallbackDetail: null)
                : new TranscriptionAccelerationStatus(
                    ToPublicBackend(activeBackend),
                    $"Using {GetBackendDisplayName(activeBackend)}",
                    $"{GetBackendDisplayName(preferredBackend)} will be used when the model reloads.");
            return;
        }

        _accelerationStatus = CreatePendingStatus(preference);
    }

    /// <summary>
    /// Transcribes WAV audio using the loaded local model.
    /// </summary>
    public async Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio,
        string? language,
        bool translate,
        string? prompt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wavAudio);
        if (translate)
            throw new NotSupportedException("Cohere Transcribe does not support speech translation.");

        var normalizedLanguage = NormalizeLanguage(language);
        cancellationToken.ThrowIfCancellationRequested();
        var selected = _selectedModelId ?? throw new InvalidOperationException("Select a Cohere Transcribe model first.");
        if (!string.Equals(_loadedModelId, selected, StringComparison.Ordinal))
            await LoadModelAsync(selected, cancellationToken);
        var restartAttempted = false;

        while (true)
        {
            string? modelToRestart = null;
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_loadedModelId is null)
                    throw new InvalidOperationException("No Cohere Transcribe model is loaded.");

                var server = GetServer();
                if (!server.IsRunning)
                {
                    if (restartAttempted)
                        throw new InvalidOperationException("The local Cohere Transcribe model is not loaded.");

                    modelToRestart = _loadedModelId;
                    _loadedModelId = null;
                    _accelerationStatus = CreatePendingStatus(_accelerationPreference);
                }
                else
                {
                    try
                    {
                        return await server.TranscribeAsync(
                            wavAudio,
                            normalizedLanguage,
                            cancellationToken);
                    }
                    catch (Exception exception) when (
                        exception is not OperationCanceledException
                        && !restartAttempted
                        && !server.IsRunning)
                    {
                        modelToRestart = _loadedModelId;
                        _loadedModelId = null;
                        _accelerationStatus = CreatePendingStatus(_accelerationPreference);
                    }
                }
            }
            finally
            {
                _gate.Release();
            }

            if (modelToRestart is null)
                throw new InvalidOperationException("The local Cohere Transcribe model is not loaded.");

            restartAttempted = true;
            _host?.Log(
                PluginLogLevel.Warning,
                $"CrispASR stopped unexpectedly; restarting {modelToRestart} before transcription.");
            await LoadModelAsync(modelToRestart, cancellationToken);
        }
    }

    /// <summary>
    /// Transcribes WAV audio using the first Cohere-supported language hint.
    /// </summary>
    public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        bool translate,
        string? prompt,
        CancellationToken cancellationToken)
    {
        var language = languageHints
            .Select(NormalizeLanguageOrNull)
            .FirstOrDefault(static candidate => candidate is not null);
        return TranscribeAsync(wavAudio, language, translate, prompt, cancellationToken);
    }

    /// <summary>
    /// Stops the local sidecar and releases model memory.
    /// </summary>
    public async Task UnloadModelAsync()
    {
        if (_disposed)
            return;

        await _gate.WaitAsync();
        try
        {
            if (_server is not null)
                await _server.StopAsync();

            _loadedModelId = null;
            _accelerationStatus = CreatePendingStatus(_accelerationPreference);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Releases the local sidecar, download client, and synchronization resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _server?.Dispose();
        if (_assets is IDisposable disposableAssets)
            disposableAssets.Dispose();

        _gate.Dispose();
        _disposed = true;
    }

    internal static IReadOnlyList<CrispAsrBackend> ResolveBackendCandidates(
        TranscriptionAccelerationPreference preference,
        bool cudaAvailable,
        bool vulkanAvailable)
    {
        return preference switch
        {
            TranscriptionAccelerationPreference.Cpu => [CrispAsrBackend.Cpu],
            TranscriptionAccelerationPreference.NvidiaCuda => [CrispAsrBackend.Cuda],
            TranscriptionAccelerationPreference.AmdVulkan => [CrispAsrBackend.Vulkan],
            TranscriptionAccelerationPreference.AmdRocm =>
                throw new NotSupportedException("ROCm is not available for the local CrispASR Windows runtime."),
            _ => BuildAutomaticBackendOrder(cudaAvailable, vulkanAvailable)
        };
    }

    internal static int GetRecommendedThreadCount(int logicalProcessorCount) =>
        Math.Clamp(Math.Max(1, logicalProcessorCount / 2), 1, 12);

    internal string? HuggingFaceToken => _huggingFaceToken;

    internal async Task SetHuggingFaceTokenAsync(string? token)
    {
        var normalized = PluginHuggingFaceTokenHelper.NormalizeToken(token);
        if (normalized is not null
            && string.Equals(_huggingFaceToken, normalized, StringComparison.Ordinal))
        {
            return;
        }

        if (_host is not null)
        {
            normalized = await PluginHuggingFaceTokenHelper.SaveTokenAsync(_host, normalized);
        }

        _huggingFaceToken = normalized;
        _assets?.SetHuggingFaceToken(normalized);
    }

    internal static string? NormalizeHuggingFaceToken(string? token)
        => PluginHuggingFaceTokenHelper.NormalizeToken(token);

    internal static bool IsExpectedSecretStorageFailure(Exception exception) =>
        exception is InvalidOperationException
            or IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or System.Security.Cryptography.CryptographicException
            or System.Security.SecurityException;

    internal static string? NormalizeLanguageOrNull(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)
            || language.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalized = language.Trim().ToLowerInvariant().Replace('_', '-');
        if (Languages.Contains(normalized, StringComparer.Ordinal))
            return normalized;

        var separator = normalized.IndexOf('-');
        if (separator > 0)
        {
            var primary = normalized[..separator];
            if (Languages.Contains(primary, StringComparer.Ordinal))
                return primary;
        }

        return null;
    }

    private static string? NormalizeLanguage(string? language)
    {
        var normalized = NormalizeLanguageOrNull(language);
        if (normalized is not null
            || string.IsNullOrWhiteSpace(language)
            || language.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        throw new NotSupportedException(
            $"Cohere Transcribe does not support language '{language}'.");
    }

    private static IReadOnlyList<CrispAsrBackend> BuildAutomaticBackendOrder(
        bool cudaAvailable,
        bool vulkanAvailable)
    {
        var backends = new List<CrispAsrBackend>(3);
        if (cudaAvailable)
            backends.Add(CrispAsrBackend.Cuda);
        if (vulkanAvailable)
            backends.Add(CrispAsrBackend.Vulkan);
        backends.Add(CrispAsrBackend.Cpu);
        return backends;
    }

    private static IReadOnlyList<CrispAsrBackend> GetBackendCandidatesForCurrentMachine(
        TranscriptionAccelerationPreference preference)
    {
        var cudaAvailable = IsNativeLibraryAvailable("nvcuda.dll");
        var vulkanAvailable = IsNativeLibraryAvailable("vulkan-1.dll");

        if (preference == TranscriptionAccelerationPreference.NvidiaCuda && !cudaAvailable)
        {
            throw new InvalidOperationException(
                "NVIDIA CUDA was selected, but the NVIDIA driver runtime (nvcuda.dll) is unavailable.");
        }

        if (preference == TranscriptionAccelerationPreference.AmdVulkan && !vulkanAvailable)
        {
            throw new InvalidOperationException(
                "Vulkan was selected, but the Vulkan loader (vulkan-1.dll) is unavailable.");
        }

        return ResolveBackendCandidates(preference, cudaAvailable, vulkanAvailable);
    }

    // The GPU driver libraries are probed in the host process, so only the system directory is searched:
    // a missing driver must not let a same-named DLL from the application, working or PATH directories load.
    internal static bool IsNativeLibraryAvailable(string libraryName)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!NativeLibrary.TryLoad(
                libraryName,
                typeof(CohereTranscribePlugin).Assembly,
                DllImportSearchPath.System32,
                out var handle))
            return false;

        NativeLibrary.Free(handle);
        return true;
    }

    // While the host refuses downloads, the runtime of the chosen graphics card may be missing or damaged for good. Any
    // other runtime for this PC takes its place then; the saved choice stays and counts again once downloads are allowed.
    private IReadOnlyList<CrispAsrBackend> GetBackendCandidates()
    {
        var candidates = _resolveBackends(_accelerationPreference);
        return IsGraphicsCardChosen && DownloadRefusal is not null
            ? candidates.Concat(_resolveBackends(TranscriptionAccelerationPreference.Auto)).Distinct().ToArray()
            : candidates;
    }

    private bool IsGraphicsCardChosen =>
        _accelerationPreference is TranscriptionAccelerationPreference.NvidiaCuda or TranscriptionAccelerationPreference.AmdVulkan;

    private IReadOnlyList<CrispAsrBackend> GetPreferredBackendCandidates(
        ICohereLocalAssetManager assets,
        CohereModelFamily family)
    {
        var candidates = GetBackendCandidates();
        if (_accelerationPreference == TranscriptionAccelerationPreference.Auto)
            return candidates
                .OrderByDescending(backend => assets.IsRuntimeInstalled(family, backend))
                .ThenByDescending(backend => assets.CanVerifyRuntimeCache(family, backend))
                .ToArray();
        // The chosen device comes first as long as its files are there.
        return candidates.Count > 1
            ? candidates.OrderByDescending(backend => assets.CanVerifyRuntimeCache(family, backend)).ToArray()
            : candidates;
    }

    /// <summary>
    /// Which device takes the place of the chosen graphics card while the host refuses the missing files, and why; otherwise null.
    /// </summary>
    private string? MissingRuntimeNote()
    {
        if (!IsGraphicsCardChosen || _assets is not { } assets || _selectedModelId is not { } selected || DownloadRefusal is not { } refusal)
            return null;
        try
        {
            var family = GetFamily(selected);
            var chosen = GetPreferredBackendForStatus(_accelerationPreference);
            if (assets.CanVerifyRuntimeCache(family, chosen))
                return null;
            // A runtime that is there can still fail to start, and then the next one runs.
            var running = _loadedModelId == selected && _server is { IsRunning: true, ActiveBackend: { } active } ? active : (CrispAsrBackend?)null;
            var used = running ?? GetPreferredBackendCandidates(assets, family)[0];
            if (used == chosen || running is null && !assets.CanVerifyRuntimeCache(family, used))
                return null;
            return string.Format(System.Globalization.CultureInfo.CurrentCulture,
                L("Runs on {0}, because the files for the chosen device are missing and are not downloaded. {1}",
                    "Läuft auf {0}, weil die Dateien für das gewählte Gerät fehlen und nicht heruntergeladen werden. {1}"),
                used == CrispAsrBackend.Cuda ? "NVIDIA CUDA" : GetBackendDisplayName(used), refusal);
        }
        // The driver of the chosen device is missing; loading reports that itself.
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    private static CohereModelFamily GetFamily(string modelId) => CohereModelCatalog.Resolve(modelId).Family;

    private static TranscriptionAccelerationStatus CreatePendingStatus(
        TranscriptionAccelerationPreference preference)
    {
        if (preference == TranscriptionAccelerationPreference.Auto)
            return new(TranscriptionAccelerationBackend.Cpu, "Not loaded",
                "Automatic selection prefers an installed compatible runtime when the model loads.");
        if (preference == TranscriptionAccelerationPreference.AmdRocm)
        {
            return new(
                TranscriptionAccelerationBackend.Cpu,
                "ROCm unavailable",
                "CrispASR currently provides CPU, CUDA, and Vulkan runtimes for this Windows plugin.");
        }

        var backend = GetPreferredBackendForStatus(preference);
        return new(
            TranscriptionAccelerationBackend.Cpu,
            "Not loaded",
            $"{GetBackendDisplayName(backend)} will be used when the model loads.");
    }

    private static CrispAsrBackend GetPreferredBackendForStatus(
        TranscriptionAccelerationPreference preference) =>
        preference switch
        {
            TranscriptionAccelerationPreference.Cpu => CrispAsrBackend.Cpu,
            TranscriptionAccelerationPreference.NvidiaCuda => CrispAsrBackend.Cuda,
            TranscriptionAccelerationPreference.AmdVulkan => CrispAsrBackend.Vulkan,
            _ => ResolveBackendCandidates(
                TranscriptionAccelerationPreference.Auto,
                IsNativeLibraryAvailable("nvcuda.dll"),
                IsNativeLibraryAvailable("vulkan-1.dll"))[0]
        };

    private static TranscriptionAccelerationStatus CreateInstallingStatus(CrispAsrBackend backend, CohereModelFamily family) =>
        new(
            TranscriptionAccelerationBackend.Cpu,
            $"Preparing {GetBackendDisplayName(backend)}",
            $"Installing the verified local CrispASR {CohereLocalAssetManager.GetRuntimeVersion(family)} {GetBackendDisplayName(backend)} runtime if needed.");

    private static TranscriptionAccelerationStatus CreateLoadedStatus(
        CrispAsrBackend backend,
        CohereModelFamily family,
        string? fallbackDetail) =>
        new(
            ToPublicBackend(backend),
            $"Using {GetBackendDisplayName(backend)}",
            fallbackDetail ?? $"CrispASR {CohereLocalAssetManager.GetRuntimeVersion(family)}, local loopback process.");

    private static TranscriptionAccelerationStatus CreateUnavailableStatus(
        TranscriptionAccelerationPreference preference,
        string detail)
    {
        var displayName = preference switch
        {
            TranscriptionAccelerationPreference.NvidiaCuda => "CUDA unavailable",
            TranscriptionAccelerationPreference.AmdVulkan => "Vulkan unavailable",
            TranscriptionAccelerationPreference.AmdRocm => "ROCm unavailable",
            _ => "Local runtime error"
        };

        return new(TranscriptionAccelerationBackend.Cpu, displayName, detail);
    }

    private static TranscriptionAccelerationBackend ToPublicBackend(CrispAsrBackend backend) =>
        backend switch
        {
            CrispAsrBackend.Cpu => TranscriptionAccelerationBackend.Cpu,
            CrispAsrBackend.Cuda => TranscriptionAccelerationBackend.NvidiaCuda,
            CrispAsrBackend.Vulkan => TranscriptionAccelerationBackend.AmdVulkan,
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null)
        };

    private static string GetBackendDisplayName(CrispAsrBackend backend) =>
        backend switch
        {
            CrispAsrBackend.Cpu => "CPU",
            CrispAsrBackend.Cuda => "CUDA",
            CrispAsrBackend.Vulkan => "Vulkan",
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null)
        };

    private static void ValidateModelId(string modelId)
    {
        if (!CohereModelCatalog.Contains(modelId))
            throw new ArgumentException($"Unknown model: {modelId}", nameof(modelId));
    }

    private static void EnsureSupportedPlatform()
    {
        if (!OperatingSystem.IsWindows()
            || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException(
                "Cohere Transcribe local inference currently requires Windows x64.");
        }
    }

    private ICohereLocalAssetManager GetAssets() =>
        _assets ?? throw new InvalidOperationException("Plugin is not activated.");

    private ICrispAsrServer GetServer() =>
        _server ?? throw new InvalidOperationException("Plugin is not activated.");
}
