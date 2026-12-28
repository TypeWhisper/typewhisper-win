using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.Plugin.CohereTranscribe;

internal enum CrispAsrBackend
{
    Cpu,
    Cuda,
    Vulkan
}

internal sealed record RemoteArtifact(
    string FileName,
    string DownloadUrl,
    long SizeBytes,
    string Sha256);

/// <summary>
/// The Cohere model generation. Each one runs on its own CrispASR release with its own server arguments.
/// </summary>
internal enum CohereModelFamily
{
    /// <summary>Cohere Transcribe 03-2026: CrispASR <c>cohere</c> backend with VAD and ECAPA language detection.</summary>
    Transcribe03_2026,

    /// <summary>Cohere Transcribe 2 and 2 Nano: CrispASR <c>cohere_v2</c> backend, own language detection, no VAD.</summary>
    Transcribe2
}

internal sealed record CohereModelDefinition(
    string Id,
    string DisplayName,
    string SizeDescription,
    long EstimatedSizeMB,
    bool IsRecommended,
    CohereModelFamily Family,
    RemoteArtifact Artifact)
{
    /// <summary>Whether the model needs the VAD and language-ID files next to its weights.</summary>
    internal bool UsesAuxiliaryModels => Family == CohereModelFamily.Transcribe03_2026;
}

internal static class CohereModelCatalog
{
    internal const string Revision = "2242638d5dfecc6f1dbe6c3a8713b97deb2e150f";
    internal const string Repository = "cstr/cohere-transcribe-03-2026-GGUF";

    // Hugging Face commits of the Transcribe 2 GGUF repositories, published 2026-12-07.
    internal const string Transcribe2Repository = "cstr/cohere-transcribe-2.0-GGUF";
    internal const string Transcribe2Revision = "2965d8452a2b9f951439f66bc287ec469a4118af";
    internal const string Transcribe2NanoRepository = "cstr/cohere-transcribe-2.0-nano-GGUF";
    internal const string Transcribe2NanoRevision = "9a191d6b52e9f34aeb69411cb801c0ec4931f857";

    internal const string Transcribe2Q5KModelId = "cohere-transcribe-2-q5_k";
    internal const string Transcribe2Q8ModelId = "cohere-transcribe-2-q8_0";
    internal const string Transcribe2NanoQ8ModelId = "cohere-transcribe-2-nano-q8_0";
    internal const string Q4KModelId = "cohere-transcribe-03-2026-q4_k";
    internal const string Q5ModelId = "cohere-transcribe-03-2026-q5_0";
    internal const string Q6KModelId = "cohere-transcribe-03-2026-q6_k";
    internal const string Q8ModelId = "cohere-transcribe-03-2026-q8_0";

    /// <summary>The recommended model for new installations. Saved selections are never changed.</summary>
    internal const string DefaultModelId = Transcribe2Q5KModelId;

    /// <summary>
    /// The folder that holds the shared VAD and language-ID files. It was named after the 03-2026 Q5_0 default
    /// and stays there, so existing installations keep their verified files.
    /// </summary>
    internal const string AuxiliaryModelFolderId = Q5ModelId;

    internal static readonly IReadOnlyList<CohereModelDefinition> All =
    [
        Create(
            Transcribe2Q5KModelId,
            "Cohere Transcribe 2 (Q5_K)",
            "~1.5 GB + local runtime",
            1_517,
            true,
            CohereModelFamily.Transcribe2,
            Transcribe2Repository,
            Transcribe2Revision,
            "cohere-transcribe-2-q5_k.gguf",
            1_517_371_360,
            "f13ebce25f139a2cff7055b185a54238bc63f47f849ca41cedc5592a9761bb41"),
        Create(
            Transcribe2Q8ModelId,
            "Cohere Transcribe 2 (Q8_0)",
            "~2.3 GB + local runtime",
            2_314,
            false,
            CohereModelFamily.Transcribe2,
            Transcribe2Repository,
            Transcribe2Revision,
            "cohere-transcribe-2-q8_0.gguf",
            2_313_732_064,
            "4f9e7fa9b5af1f4f993d6984f2218ffa38502a8578dc821f99aecefbea561820"),
        Create(
            Transcribe2NanoQ8ModelId,
            "Cohere Transcribe 2 Nano (Q8_0)",
            "~0.5 GB + local runtime",
            505,
            false,
            CohereModelFamily.Transcribe2,
            Transcribe2NanoRepository,
            Transcribe2NanoRevision,
            "cohere-transcribe-2-nano-q8_0.gguf",
            504_498_240,
            "190d17c4cc5eb57cea55d4b8dae41ec1c033c6f7e8a7bd1efcd526d0cc4e9037"),
        Create(
            Q4KModelId,
            "Cohere Transcribe 03-2026 (Q4_K)",
            "~1.5 GB + local runtime",
            1_510,
            false,
            CohereModelFamily.Transcribe03_2026,
            Repository,
            Revision,
            "cohere-transcribe-q4_k.gguf",
            1_510_362_752,
            "2931fc0ac6d6708eef5389aadf1ebd5eec7b8e764bac385be585e910c0e7b410"),
        Create(
            Q5ModelId,
            "Cohere Transcribe 03-2026 (Q5_0)",
            "~1.7 GB + local runtime",
            1_739,
            false,
            CohereModelFamily.Transcribe03_2026,
            Repository,
            Revision,
            "cohere-transcribe-q5_0.gguf",
            1_738_722_944,
            "a09696c5cc2ed5052bf290c4f2beb35abc69c0d6986842042d92bebb22c9184e"),
        Create(
            Q6KModelId,
            "Cohere Transcribe 03-2026 (Q6_K)",
            "~2.0 GB + local runtime",
            1_982,
            false,
            CohereModelFamily.Transcribe03_2026,
            Repository,
            Revision,
            "cohere-transcribe-q6_k.gguf",
            1_981_355_648,
            "0ad2634e0ba34efa38a47d4fd4cf34d7a2d738d8486d83b8d5a178f823109c52"),
        Create(
            Q8ModelId,
            "Cohere Transcribe 03-2026 (Q8_0)",
            "~2.4 GB + local runtime",
            2_424,
            false,
            CohereModelFamily.Transcribe03_2026,
            Repository,
            Revision,
            "cohere-transcribe-q8_0.gguf",
            2_423_803_520,
            "c8620cb182a7c04e311e6c24e478b94f7ecd7f1b5230bf39fffa8daf94644f51")
    ];

    internal static bool Contains(string? modelId) =>
        modelId is not null
        && All.Any(model => string.Equals(model.Id, modelId, StringComparison.Ordinal));

    internal static CohereModelDefinition Resolve(string modelId) =>
        All.FirstOrDefault(model => string.Equals(model.Id, modelId, StringComparison.Ordinal))
        ?? throw new ArgumentException($"Unknown model: {modelId}", nameof(modelId));

    private static CohereModelDefinition Create(
        string id,
        string displayName,
        string sizeDescription,
        long estimatedSizeMB,
        bool isRecommended,
        CohereModelFamily family,
        string repository,
        string revision,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            id,
            displayName,
            sizeDescription,
            estimatedSizeMB,
            isRecommended,
            family,
            new RemoteArtifact(
                fileName,
                $"https://huggingface.co/{repository}/resolve/{revision}/{fileName}",
                sizeBytes,
                sha256));
}

/// <summary>
/// One CrispASR release archive for one backend. Each release version installs into its own folder, so a model
/// family that needs a newer release never reuses or replaces the runtime another family runs on.
/// </summary>
internal sealed record RuntimePackage(
    CrispAsrBackend Backend,
    string Id,
    string Version,
    RemoteArtifact Archive);

internal sealed record CohereModelPaths(
    string ModelPath,
    string VadModelPath,
    string LanguageIdModelPath,
    string CacheDirectory);

internal readonly record struct ArtifactTransferProgress(long BytesTransferred, long TotalBytes);

internal interface ICohereLocalAssetManager
{
    void SetHuggingFaceToken(string? token);

    long GetModelTransferSize(string modelId);

    bool IsModelInstalled(string modelId);

    bool IsRuntimeInstalled(CohereModelFamily family, CrispAsrBackend backend);

    bool CanVerifyRuntimeCache(CohereModelFamily family, CrispAsrBackend backend);

    long GetRuntimeTransferSize(CohereModelFamily family, CrispAsrBackend backend);

    CohereModelPaths GetModelPaths(string modelId);

    string GetRuntimeExecutablePath(CohereModelFamily family, CrispAsrBackend backend);

    Task EnsureModelAsync(
        string modelId,
        IProgress<ArtifactTransferProgress>? progress,
        CancellationToken cancellationToken);

    Task RemoveModelAsync(string modelId, CancellationToken cancellationToken);

    bool HasPartialDownloads { get; }

    Task DiscardPartialDownloadsAsync(CancellationToken cancellationToken);

    Task EnsureRuntimeAsync(
        CohereModelFamily family,
        CrispAsrBackend backend,
        IProgress<ArtifactTransferProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// The host refuses a download that is needed. The message is exactly the host's text, so the host can tell this from
/// other failures. No I/O error, because those are retried and may discard files.
/// </summary>
internal sealed class ModelDownloadRefusedException(string refusal, Exception? cause = null)
    : InvalidOperationException(refusal, cause);

internal sealed class CohereLocalAssetManager : ICohereLocalAssetManager, IDisposable
{
    private const int DefaultDownloadChunkSizeBytes = 16 * 1024 * 1024;
    private const int DefaultMaxDownloadAttempts = 5;

    private static readonly TimeSpan DefaultDownloadInactivityTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultDownloadRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>The CrispASR release that runs Cohere Transcribe 03-2026. It stays pinned for existing installations.</summary>
    internal const string CrispAsrVersion = "0.8.24";

    // The first CrispASR release with the cohere_v2 backend. Each Windows archive below must be
    // self-contained: crispasr.exe and its ggml DLLs in one folder; the plugin adds the Visual C++ runtime itself.
    internal const string Transcribe2CrispAsrVersion = "0.8.57";
    internal const string CohereModelRevision = CohereModelCatalog.Revision;
    internal const string VadModelRevision = "9ffd54a1e1ee413ddf265af9913beaf518d1639b";
    internal const string LanguageIdModelRevision = "95fb0613bf78c6e48305fccd9ce023ac15f0b5a6";

    internal static readonly RemoteArtifact VadModel = new(
        "ggml-silero-v6.2.0.bin",
        $"https://huggingface.co/ggml-org/whisper-vad/resolve/{VadModelRevision}/ggml-silero-v6.2.0.bin",
        885_098,
        "2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987");

    internal static readonly RemoteArtifact LanguageIdModel = new(
        "ecapa-lid-107-f16.gguf",
        $"https://huggingface.co/cstr/ecapa-lid-107-GGUF/resolve/{LanguageIdModelRevision}/ecapa-lid-107-f16.gguf",
        42_838_944,
        "59db30ba67cec2f36304f794420779c181124332246f75fc66c349f184110340");

    internal static readonly RuntimePackage CpuRuntime = CreateRuntime(
        CrispAsrBackend.Cpu,
        CrispAsrVersion,
        "crispasr-windows-x86_64-cpu.zip",
        7_635_428,
        "a05456c9adac276289060ae83bd77ed7b4d87ccfd447aed804e497d76e73f8f8");

    internal static readonly RuntimePackage CudaRuntime = CreateRuntime(
        CrispAsrBackend.Cuda,
        CrispAsrVersion,
        "crispasr-windows-x86_64-cuda.zip",
        729_126_487,
        "832af6218508ac52fc71ac5653c433786bdfae81f775e2c77bfefd05df6f255b");

    internal static readonly RuntimePackage VulkanRuntime = CreateRuntime(
        CrispAsrBackend.Vulkan,
        CrispAsrVersion,
        "crispasr-windows-x86_64-vulkan.zip",
        35_580_185,
        "70956638045042b49f61f9f04ee9ceae9fc8b450f6f56a10fc98c2088207628a");

    // The Windows archives of CrispASR 0.8.57, which runs Cohere Transcribe 2 and 2 Nano.
    internal static readonly RuntimePackage Transcribe2CpuRuntime = CreateRuntime(
        CrispAsrBackend.Cpu,
        Transcribe2CrispAsrVersion,
        "crispasr-windows-x86_64-cpu.zip",
        9_898_428,
        "08beddf6eb2fed9e4c099211945e0ddb591c16b8825edee46b664a2b2d04807e");

    internal static readonly RuntimePackage Transcribe2CudaRuntime = CreateRuntime(
        CrispAsrBackend.Cuda,
        Transcribe2CrispAsrVersion,
        "crispasr-windows-x86_64-cuda.zip",
        838_953_975,
        "4b05f79318c5938f476ff850b4493b21ea30dd1200d9fc4ff2c0a857d004df6a");

    internal static readonly RuntimePackage Transcribe2VulkanRuntime = CreateRuntime(
        CrispAsrBackend.Vulkan,
        Transcribe2CrispAsrVersion,
        "crispasr-windows-x86_64-vulkan.zip",
        38_090_665,
        "71170db79c9d0e42f1d652a98eabca19198e5eaceb517201437c9d28a38db568");

    internal static readonly IReadOnlyList<RuntimePackage> AllRuntimePackages =
        [CpuRuntime, CudaRuntime, VulkanRuntime, Transcribe2CpuRuntime, Transcribe2CudaRuntime, Transcribe2VulkanRuntime];

    private static RuntimePackage CreateRuntime(
        CrispAsrBackend backend,
        string version,
        string fileName,
        long sizeBytes,
        string sha256) =>
        new(
            backend,
            backend switch
            {
                CrispAsrBackend.Cuda => "cuda",
                CrispAsrBackend.Vulkan => "vulkan",
                _ => "cpu"
            },
            version,
            new RemoteArtifact(
                fileName,
                $"https://github.com/CrispStrobe/CrispASR/releases/download/v{version}/{fileName}",
                sizeBytes,
                sha256));

    /// <summary>The CrispASR release a model family runs on.</summary>
    internal static string GetRuntimeVersion(CohereModelFamily family) =>
        family == CohereModelFamily.Transcribe2 ? Transcribe2CrispAsrVersion : CrispAsrVersion;

    private readonly string _assetRoot;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly int _downloadChunkSizeBytes;
    private readonly TimeSpan _downloadInactivityTimeout;
    private readonly int _maxDownloadAttempts;
    private readonly TimeSpan _downloadRetryDelay;
    private readonly Func<string, long?>? _availableBytes;
    private readonly string _vcRuntimeDirectory;
    private readonly Func<string?>? _downloadRefusal;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _huggingFaceToken;

    internal CohereLocalAssetManager(
        string assetRoot,
        HttpClient? httpClient = null,
        int downloadChunkSizeBytes = DefaultDownloadChunkSizeBytes,
        TimeSpan? downloadInactivityTimeout = null,
        int maxDownloadAttempts = DefaultMaxDownloadAttempts,
        TimeSpan? downloadRetryDelay = null,
        Func<string, long?>? availableBytes = null,
        string? vcRuntimeDirectory = null,
        Func<string?>? downloadRefusal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(downloadChunkSizeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDownloadAttempts);

        var inactivityTimeout = downloadInactivityTimeout ?? DefaultDownloadInactivityTimeout;
        if (inactivityTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(downloadInactivityTimeout));

        var retryDelay = downloadRetryDelay ?? DefaultDownloadRetryDelay;
        if (retryDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(downloadRetryDelay));

        _assetRoot = Path.GetFullPath(assetRoot);
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _downloadChunkSizeBytes = downloadChunkSizeBytes;
        _downloadInactivityTimeout = inactivityTimeout;
        _maxDownloadAttempts = maxDownloadAttempts;
        _downloadRetryDelay = retryDelay;
        _availableBytes = availableBytes;
        _vcRuntimeDirectory = vcRuntimeDirectory ?? DefaultVcRuntimeDirectory;
        _downloadRefusal = downloadRefusal;

        if (!_httpClient.DefaultRequestHeaders.UserAgent.Any())
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("TypeWhisper-CohereTranscribe/1.0");
    }

    // Asked before each step that downloads or discards something, because the host may refuse at any time.
    private void ThrowIfDownloadRefused()
    {
        if (_downloadRefusal?.Invoke() is { } refusal)
            throw new ModelDownloadRefusedException(refusal);
    }

    public void SetHuggingFaceToken(string? token)
    {
        Volatile.Write(ref _huggingFaceToken, token);
    }

    public long GetModelTransferSize(string modelId) =>
        GetModelTargets(modelId).Sum(target => target.Artifact.SizeBytes);

    public bool IsModelInstalled(string modelId) =>
        GetModelTargets(modelId).All(target => IsArtifactReady(target.Artifact, target.Path));

    /// <summary>
    /// The files a model needs: its weights, plus the shared VAD and language-ID files for Cohere Transcribe 03-2026.
    /// Transcribe 2 detects the language itself and runs without VAD, so it needs neither.
    /// </summary>
    private (RemoteArtifact Artifact, string Path)[] GetModelTargets(string modelId)
    {
        var model = CohereModelCatalog.Resolve(modelId);
        var paths = GetModelPaths(modelId);
        return model.UsesAuxiliaryModels
            ? [(model.Artifact, paths.ModelPath), (VadModel, paths.VadModelPath), (LanguageIdModel, paths.LanguageIdModelPath)]
            : [(model.Artifact, paths.ModelPath)];
    }

    public bool IsRuntimeInstalled(CohereModelFamily family, CrispAsrBackend backend) =>
        RuntimeCacheMatches(family, backend, checkTimestamps: true);

    public bool CanVerifyRuntimeCache(CohereModelFamily family, CrispAsrBackend backend) =>
        RuntimeCacheMatches(family, backend, checkTimestamps: false);

    private bool RuntimeCacheMatches(CohereModelFamily family, CrispAsrBackend backend, bool checkTimestamps)
    {
        var package = GetRuntimePackage(family, backend);
        var runtimeDirectory = GetRuntimeDirectory(package);
        var markerPath = GetRuntimeMarkerPath(runtimeDirectory);

        return Directory.Exists(runtimeDirectory)
            && MarkerMatches(markerPath, package.Archive.Sha256)
            && FindRuntimeExecutable(runtimeDirectory) is not null
            && RuntimeFilesMatchMetadata(runtimeDirectory, checkTimestamps);
    }

    public long GetRuntimeTransferSize(CohereModelFamily family, CrispAsrBackend backend) =>
        GetRuntimePackage(family, backend).Archive.SizeBytes;

    public CohereModelPaths GetModelPaths(string modelId)
    {
        var model = CohereModelCatalog.Resolve(modelId);
        var modelDirectory = Path.Join(_assetRoot, "Models", model.Id);
        var auxiliaryDirectory = Path.Join(
            _assetRoot,
            "Models",
            CohereModelCatalog.AuxiliaryModelFolderId,
            "Auxiliary");

        return new CohereModelPaths(
            Path.Join(modelDirectory, model.Artifact.FileName),
            Path.Join(auxiliaryDirectory, VadModel.FileName),
            Path.Join(auxiliaryDirectory, LanguageIdModel.FileName),
            Path.Join(_assetRoot, "Cache", "CrispASR"));
    }

    public string GetRuntimeExecutablePath(CohereModelFamily family, CrispAsrBackend backend)
    {
        var runtimeDirectory = GetRuntimeDirectory(GetRuntimePackage(family, backend));
        return FindRuntimeExecutable(runtimeDirectory)
            ?? throw new FileNotFoundException(
                $"CrispASR executable was not found in '{runtimeDirectory}'.");
    }

    public async Task EnsureModelAsync(
        string modelId,
        IProgress<ArtifactTransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var model = CohereModelCatalog.Resolve(modelId);
            var transferSize = GetModelTransferSize(modelId);
            var paths = GetModelPaths(modelId);
            var targets = GetModelTargets(modelId);

            // Partial .download files are kept for resuming, so only the bytes still missing need free space.
            if (_downloadRefusal?.Invoke() is null)
            {
                ModelStorageSpace.EnsureAvailable(
                    Path.GetDirectoryName(paths.ModelPath)!,
                    targets.Sum(target => RemainingTransferBytes(target.Artifact, target.Path)),
                    model.DisplayName,
                    _availableBytes);
            }

            long completed = 0;
            foreach (var target in targets)
            {
                var completedBeforeArtifact = completed;
                var adapter = progress is null
                    ? null
                    : new Progress<ArtifactTransferProgress>(value =>
                        progress.Report(new ArtifactTransferProgress(
                            completedBeforeArtifact + value.BytesTransferred,
                            transferSize)));

                await EnsureArtifactAsync(
                    target.Artifact,
                    target.Path,
                    adapter,
                    cancellationToken);

                completed += target.Artifact.SizeBytes;
                progress?.Report(new ArtifactTransferProgress(completed, transferSize));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveModelAsync(string modelId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var paths = GetModelPaths(modelId);
            var modelPath = paths.ModelPath;
            var markerPath = GetArtifactMarkerPath(modelPath);
            var partialPath = modelPath + ".download";
            EnsurePathWithinAssetRoot(modelPath);
            EnsurePathWithinAssetRoot(markerPath);
            EnsurePathWithinAssetRoot(partialPath);

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(modelPath))
                File.Delete(modelPath);
            if (File.Exists(markerPath))
                File.Delete(markerPath);
            if (File.Exists(partialPath))
                File.Delete(partialPath);

            var modelDirectory = Path.GetDirectoryName(modelPath);
            if (modelDirectory is not null
                && Directory.Exists(modelDirectory)
                && !Directory.EnumerateFileSystemEntries(modelDirectory).Any())
            {
                Directory.Delete(modelDirectory);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnsureRuntimeAsync(
        CohereModelFamily family,
        CrispAsrBackend backend,
        IProgress<ArtifactTransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        EnsureSupportedPlatform();
        var package = GetRuntimePackage(family, backend);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var runtimeDirectory = GetRuntimeDirectory(package);
            if (MarkerMatches(GetRuntimeMarkerPath(runtimeDirectory), package.Archive.Sha256)
                && FindRuntimeExecutable(runtimeDirectory) is not null
                && await VerifyRuntimeFilesAsync(runtimeDirectory, cancellationToken, IsBundledVcRuntimeFile))
            {
                // The bundled Visual C++ files are checked against the plugin's copies instead of the
                // manifest, so a damaged one is repaired locally. 1.2.4 and earlier did not install them.
                if (InstallVcRuntime(runtimeDirectory) || !RuntimeFilesMatchMetadata(runtimeDirectory))
                    await WriteRuntimeFilesAsync(runtimeDirectory, cancellationToken);
                progress?.Report(new ArtifactTransferProgress(
                    package.Archive.SizeBytes,
                    package.Archive.SizeBytes));
                return;
            }

            // While the host refuses downloads, damaged files stay as they are: they could not be replaced.
            ThrowIfDownloadRefused();
            var runtimeParent = Path.GetDirectoryName(runtimeDirectory)
                ?? throw new InvalidOperationException("CrispASR runtime directory has no parent.");
            Directory.CreateDirectory(runtimeParent);

            var operationId = Guid.NewGuid().ToString("N");
            var archivePath = Path.Join(runtimeParent, $".{package.Archive.FileName}.download");
            var stagingDirectory = Path.Join(runtimeParent, $".{package.Id}.{operationId}.staging");
            EnsurePathWithinAssetRoot(runtimeDirectory);
            EnsurePathWithinAssetRoot(archivePath);
            EnsurePathWithinAssetRoot(stagingDirectory);

            foreach (var abandoned in RuntimeStagingDirectories())
                TryDeleteDirectory(abandoned);

            // Extracted files need at least as much room as the archive; the exact size is checked before extraction.
            var runtimeName = $"the CrispASR {GetRuntimeDisplayName(backend)} runtime";
            ModelStorageSpace.EnsureAvailable(
                runtimeParent,
                RemainingPartialBytes(package.Archive, archivePath) + package.Archive.SizeBytes,
                runtimeName,
                _availableBytes);

            try
            {
                await DownloadVerifiedAsync(
                    package.Archive,
                    archivePath,
                    progress,
                    cancellationToken);

                long extractedBytes;
                using (var archive = ZipFile.OpenRead(archivePath))
                    extractedBytes = archive.Entries.Sum(entry => entry.Length);
                ModelStorageSpace.EnsureAvailable(runtimeParent, extractedBytes, runtimeName, _availableBytes);

                Directory.CreateDirectory(stagingDirectory);
                await ExtractArchiveAsync(archivePath, stagingDirectory, cancellationToken);

                if (FindRuntimeExecutable(stagingDirectory) is null)
                {
                    throw new InvalidDataException(
                        $"The verified CrispASR {package.Id} archive did not contain crispasr.exe.");
                }

                InstallVcRuntime(stagingDirectory);
                await WriteRuntimeFilesAsync(stagingDirectory, cancellationToken);
                File.WriteAllText(
                    GetRuntimeMarkerPath(stagingDirectory),
                    package.Archive.Sha256);

                if (Directory.Exists(runtimeDirectory))
                    Directory.Delete(runtimeDirectory, recursive: true);

                Directory.Move(stagingDirectory, runtimeDirectory);
                TryDeleteFile(archivePath);
            }
            catch (InvalidDataException)
            {
                TryDeleteFile(archivePath);
                throw;
            }
            finally
            {
                TryDeleteDirectory(stagingDirectory);
            }

            progress?.Report(new ArtifactTransferProgress(
                package.Archive.SizeBytes,
                package.Archive.SizeBytes));
        }
        finally
        {
            _gate.Release();
        }
    }

    internal IEnumerable<string> PartialDownloadPaths()
    {
        foreach (var model in CohereModelCatalog.All)
            yield return GetModelPaths(model.Id).ModelPath + ".download";
        var auxiliary = GetModelPaths(CohereModelCatalog.AuxiliaryModelFolderId);
        yield return auxiliary.VadModelPath + ".download";
        yield return auxiliary.LanguageIdModelPath + ".download";
        foreach (var package in AllRuntimePackages)
            yield return Path.Join(Path.GetDirectoryName(GetRuntimeDirectory(package))!, "." + package.Archive.FileName + ".download");
    }

    private IEnumerable<string> RuntimeStagingDirectories()
    {
        var parents = AllRuntimePackages
            .Select(package => Path.GetDirectoryName(GetRuntimeDirectory(package))!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var parent in parents)
        {
            EnsurePathWithinAssetRoot(parent);
            if (!Directory.Exists(parent)) continue;
            foreach (var path in Directory.EnumerateDirectories(parent, ".*.staging", SearchOption.TopDirectoryOnly))
            {
                var parts = Path.GetFileName(path).Split('.');
                if (parts.Length == 4 && parts[0].Length == 0 && parts[3] == "staging"
                    && (parts[1] is "cpu" or "cuda" or "vulkan") && Guid.TryParseExact(parts[2], "N", out _)
                    && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    yield return path;
            }
        }
    }

    public bool HasPartialDownloads
    {
        get
        {
            try { return PartialDownloadPaths().Any(File.Exists) || RuntimeStagingDirectories().Any(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    public async Task DiscardPartialDownloadsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var path in PartialDownloadPaths())
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsurePathWithinAssetRoot(path);
                if (File.Exists(path)) File.Delete(path);
            }
            foreach (var path in RuntimeStagingDirectories())
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsurePathWithinAssetRoot(path);
                Directory.Delete(path, recursive: true);
            }
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    // An unverified full-size file may still be rejected and downloaded again, so only verified artifacts count as present.
    private static long RemainingTransferBytes(RemoteArtifact artifact, string destinationPath) =>
        IsArtifactReady(artifact, destinationPath)
            ? 0
            : RemainingPartialBytes(artifact, $"{destinationPath}.download");

    private static long RemainingPartialBytes(RemoteArtifact artifact, string partialPath)
    {
        var partial = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0;
        return partial <= artifact.SizeBytes ? artifact.SizeBytes - partial : artifact.SizeBytes;
    }

    private static string GetRuntimeDisplayName(CrispAsrBackend backend) =>
        backend switch
        {
            CrispAsrBackend.Cuda => "CUDA",
            CrispAsrBackend.Vulkan => "Vulkan",
            _ => "CPU"
        };

    internal static RuntimePackage GetRuntimePackage(CohereModelFamily family, CrispAsrBackend backend) =>
        (family, backend) switch
        {
            (CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu) => CpuRuntime,
            (CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cuda) => CudaRuntime,
            (CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Vulkan) => VulkanRuntime,
            (CohereModelFamily.Transcribe2, CrispAsrBackend.Cpu) => Transcribe2CpuRuntime,
            (CohereModelFamily.Transcribe2, CrispAsrBackend.Cuda) => Transcribe2CudaRuntime,
            (CohereModelFamily.Transcribe2, CrispAsrBackend.Vulkan) => Transcribe2VulkanRuntime,
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, null)
        };

    internal static async Task ExtractArchiveAsync(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        var destinationRoot = Path.GetFullPath(destinationDirectory);
        var destinationPrefix = destinationRoot.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var normalizedEntryPath = entry.FullName.Replace(
                Path.AltDirectorySeparatorChar,
                Path.DirectorySeparatorChar);
            var targetPath = Path.GetFullPath(Path.Join(destinationRoot, normalizedEntryPath));

            if (!targetPath.StartsWith(destinationPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Archive entry escapes the destination directory: {entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await using var input = entry.Open();
            await using var output = new FileStream(
                targetPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81_920,
                useAsync: true);
            await input.CopyToAsync(output, cancellationToken);
        }
    }

    internal async Task EnsureArtifactAsync(
        RemoteArtifact artifact,
        string destinationPath,
        IProgress<ArtifactTransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (await TryAdoptExistingArtifactAsync(artifact, destinationPath, _downloadRefusal, cancellationToken))
        {
            progress?.Report(new ArtifactTransferProgress(artifact.SizeBytes, artifact.SizeBytes));
            return;
        }

        ThrowIfDownloadRefused();
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var temporaryPath = $"{destinationPath}.download";
        EnsurePathWithinAssetRoot(destinationPath);
        EnsurePathWithinAssetRoot(temporaryPath);

        try
        {
            await DownloadVerifiedAsync(
                artifact,
                temporaryPath,
                progress,
                cancellationToken);
            File.Move(temporaryPath, destinationPath, overwrite: true);
            WriteArtifactMarker(artifact, destinationPath);
        }
        catch (InvalidDataException)
        {
            TryDeleteFile(temporaryPath);
            throw;
        }
    }

    internal async Task DownloadVerifiedAsync(
        RemoteArtifact artifact,
        string destinationPath,
        IProgress<ArtifactTransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        // Every pinned download has a known size and SHA-256; anything else is never fetched.
        if (artifact.SizeBytes <= 0 || artifact.Sha256.Length != 64 || !artifact.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"No verified download is defined for {artifact.FileName}.");

        ThrowIfDownloadRefused();
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

        var existingLength = File.Exists(destinationPath)
            ? new FileInfo(destinationPath).Length
            : 0;
        if (existingLength > artifact.SizeBytes)
        {
            TryDeleteFile(destinationPath);
            existingLength = 0;
        }

        progress?.Report(new ArtifactTransferProgress(existingLength, artifact.SizeBytes));

        while (existingLength < artifact.SizeBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var rangeEnd = Math.Min(
                artifact.SizeBytes - 1,
                existingLength + _downloadChunkSizeBytes - 1);
            Exception? lastError = null;

            for (var attempt = 1; attempt <= _maxDownloadAttempts; attempt++)
            {
                var rangeStart = File.Exists(destinationPath)
                    ? new FileInfo(destinationPath).Length
                    : 0;
                if (rangeStart > rangeEnd)
                {
                    lastError = null;
                    break;
                }

                try
                {
                    await DownloadRangeAsync(
                        artifact,
                        destinationPath,
                        rangeStart,
                        rangeEnd,
                        progress,
                        cancellationToken);
                    lastError = null;
                    break;
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    lastError = new TimeoutException(
                        $"Download of {artifact.FileName} made no progress for {_downloadInactivityTimeout.TotalSeconds:0} seconds.",
                        ex);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException && !ModelStorageSpace.IsDiskFull(ex))
                {
                    lastError = ex;
                }

                if (attempt < _maxDownloadAttempts && _downloadRetryDelay > TimeSpan.Zero)
                    await Task.Delay(_downloadRetryDelay, cancellationToken);
            }

            if (lastError is not null)
            {
                throw new IOException(
                    $"Failed to download {artifact.FileName} after {_maxDownloadAttempts} attempts. "
                    + "The partial download was kept and will resume on the next attempt.",
                    lastError);
            }

            existingLength = new FileInfo(destinationPath).Length;
        }

        var actualHash = await ComputeSha256Async(destinationPath, cancellationToken);
        if (!string.Equals(actualHash, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteFile(destinationPath);
            throw new InvalidDataException(
                $"SHA-256 verification failed for {artifact.FileName}.");
        }

        progress?.Report(new ArtifactTransferProgress(artifact.SizeBytes, artifact.SizeBytes));
    }

    private async Task DownloadRangeAsync(
        RemoteArtifact artifact,
        string destinationPath,
        long rangeStart,
        long rangeEnd,
        IProgress<ArtifactTransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDownloadRefused();
        var useRange = rangeStart > 0 || artifact.SizeBytes > _downloadChunkSizeBytes;
        var expectedBytes = rangeEnd - rangeStart + 1;

        using var request = new HttpRequestMessage(HttpMethod.Get, artifact.DownloadUrl);
        if (IsHuggingFaceDownload(artifact.DownloadUrl)
            && Volatile.Read(ref _huggingFaceToken) is { Length: > 0 } huggingFaceToken)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                huggingFaceToken);
        }

        if (useRange)
            request.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);

        using var inactivityCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        inactivityCts.CancelAfter(_downloadInactivityTimeout);

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            inactivityCts.Token);
        response.EnsureSuccessStatusCode();

        if (useRange)
        {
            if (response.StatusCode != HttpStatusCode.PartialContent)
            {
                throw new InvalidDataException(
                    $"Server did not honor the byte range for {artifact.FileName}.");
            }

            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange?.From != rangeStart
                || contentRange.To != rangeEnd
                || (contentRange.Length is { } totalLength && totalLength != artifact.SizeBytes))
            {
                throw new InvalidDataException(
                    $"Server returned an unexpected byte range for {artifact.FileName}.");
            }
        }

        if (response.Content.Headers.ContentLength is { } contentLength
            && contentLength != expectedBytes)
        {
            throw new InvalidDataException(
                $"Unexpected range size for {artifact.FileName}: expected {expectedBytes} bytes, received {contentLength}.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(inactivityCts.Token);
        await using var target = new FileStream(
            destinationPath,
            FileMode.OpenOrCreate,
            FileAccess.Write,
            FileShare.None,
            81_920,
            useAsync: true);

        if (target.Length != rangeStart)
        {
            throw new IOException(
                $"Partial download length changed unexpectedly for {artifact.FileName}.");
        }

        target.Position = rangeStart;
        var buffer = new byte[81_920];
        long written = 0;

        while (written < expectedBytes)
        {
            // Ends a running download too; what has arrived stays for a later one.
            ThrowIfDownloadRefused();
            var bytesToRead = (int)Math.Min(buffer.Length, expectedBytes - written);
            var read = await source.ReadAsync(
                buffer.AsMemory(0, bytesToRead),
                inactivityCts.Token);
            if (read == 0)
            {
                throw new IOException(
                    $"Incomplete byte range for {artifact.FileName}: expected {expectedBytes} bytes, received {written}.");
            }

            inactivityCts.CancelAfter(_downloadInactivityTimeout);
            await target.WriteAsync(buffer.AsMemory(0, read), inactivityCts.Token);
            written += read;
            inactivityCts.CancelAfter(_downloadInactivityTimeout);
            progress?.Report(new ArtifactTransferProgress(
                rangeStart + written,
                artifact.SizeBytes));
        }

        await target.FlushAsync(inactivityCts.Token);
    }

    private const string RuntimeFilesName = ".typewhisper-runtime.files.json";
    internal sealed record RuntimeFile(string RelativePath, long Size, long ModifiedTicks, string Sha256);

    internal static async Task WriteRuntimeFilesAsync(string directory, CancellationToken ct)
    {
        var files = new List<RuntimeFile>();
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(path) is RuntimeFilesName or ".typewhisper-runtime.sha256") continue;
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            files.Add(new(Path.GetRelativePath(directory, path), file.Length, file.LastWriteTimeUtc.Ticks,
                await ComputeSha256Async(path, ct)));
        }
        await File.WriteAllTextAsync(Path.Join(directory, RuntimeFilesName), JsonSerializer.Serialize(files), ct);
    }

    private static RuntimeFile[] ReadRuntimeFiles(string directory)
    {
        var path = Path.Join(directory, RuntimeFilesName);
        if (new FileInfo(path).Length > 1_048_576) throw new InvalidDataException("Runtime manifest is too large.");
        var files = JsonSerializer.Deserialize<RuntimeFile[]>(File.ReadAllText(path));
        if (files is not { Length: > 0 } || files.Any(file => file is null || file.Size < 0 || file.Sha256 is not { Length: 64 }))
            throw new InvalidDataException("Runtime manifest is incomplete.");
        return files;
    }

    private static string RuntimeFilePath(string directory, RuntimeFile file)
    {
        var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Join(root, file.RelativePath));
        if (string.IsNullOrEmpty(file.RelativePath) || Path.IsPathRooted(file.RelativePath)
            || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Runtime manifest path escapes its directory.");
        return path;
    }

    internal static bool RuntimeFilesMatchMetadata(string directory, bool checkTimestamps = true)
    {
        try
        {
            return ReadRuntimeFiles(directory).All(expected =>
            {
                var file = new FileInfo(RuntimeFilePath(directory, expected));
                return file.Exists && file.Length == expected.Size && (!checkTimestamps || file.LastWriteTimeUtc.Ticks == expected.ModifiedTicks);
            });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException) { return false; }
    }

    internal static async Task<bool> VerifyRuntimeFilesAsync(
        string directory,
        CancellationToken ct,
        Func<string, bool>? skip = null)
    {
        try
        {
            foreach (var expected in ReadRuntimeFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                var path = RuntimeFilePath(directory, expected);
                if (skip?.Invoke(path) == true)
                    continue;
                if (!File.Exists(path) || new FileInfo(path).Length != expected.Size
                    || !string.Equals(await ComputeSha256Async(path, ct), expected.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException) { return false; }
    }

    private static bool IsArtifactReady(RemoteArtifact artifact, string destinationPath)
    {
        try
        {
            var file = new FileInfo(destinationPath);
            if (!file.Exists || file.Length != artifact.SizeBytes) return false;
            var markerPath = GetArtifactMarkerPath(destinationPath);
            if (new FileInfo(markerPath).Length > 256) return false;
            var marker = File.ReadAllLines(markerPath);
            return marker.Length == 2 && string.Equals(marker[0], artifact.Sha256, StringComparison.OrdinalIgnoreCase)
                && long.TryParse(marker[1], out var modified) && modified == file.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool MarkerMatches(string markerPath, string expectedHash)
    {
        try { return string.Equals(File.ReadAllText(markerPath).Trim(), expectedHash, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<bool> TryAdoptExistingArtifactAsync(
        RemoteArtifact artifact,
        string destinationPath,
        Func<string?>? downloadRefusal,
        CancellationToken cancellationToken)
    {
        var file = new FileInfo(destinationPath);
        if (!file.Exists || file.Length != artifact.SizeBytes)
            return false;

        var modified = file.LastWriteTimeUtc;
        var actualHash = await ComputeSha256Async(destinationPath, cancellationToken);
        if (!string.Equals(actualHash, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            // Asked after the check, which reads a large file: nothing is deleted once the host refuses downloads.
            if (downloadRefusal?.Invoke() is null)
                TryDeleteFile(GetArtifactMarkerPath(destinationPath));
            return false;
        }

        if (File.GetLastWriteTimeUtc(destinationPath) != modified)
            throw new IOException("The cached model changed during verification. Retry the download.");
        WriteArtifactMarker(artifact, destinationPath);
        return true;
    }

    internal static void WriteArtifactMarker(RemoteArtifact artifact, string path) =>
        File.WriteAllLines(GetArtifactMarkerPath(path), [artifact.Sha256,
            File.GetLastWriteTimeUtc(path).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)]);

    private static async Task<string> ComputeSha256Async(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1_048_576,
            useAsync: true);
        using var sha256 = SHA256.Create();
        var hash = await sha256.ComputeHashAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    // The release version is part of the path, so a newer CrispASR release never lands in an older release's folder.
    internal string GetRuntimeDirectory(RuntimePackage package) =>
        Path.Join(_assetRoot, "Runtimes", "CrispASR", package.Version, package.Id);

    private static string GetArtifactMarkerPath(string destinationPath) =>
        destinationPath + ".sha256";

    private static string GetRuntimeMarkerPath(string runtimeDirectory) =>
        Path.Join(runtimeDirectory, ".typewhisper-runtime.sha256");

    private static string? FindRuntimeExecutable(string runtimeDirectory) =>
        Directory.Exists(runtimeDirectory)
            ? Directory.EnumerateFiles(
                runtimeDirectory,
                "crispasr.exe",
                SearchOption.AllDirectories).FirstOrDefault()
            : null;

    // crispasr.exe imports these from the Visual C++ runtime, but the CrispASR archives do not ship them.
    internal static readonly string[] VcRuntimeFileNames =
        ["msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll", "vcomp140.dll"];

    private static string DefaultVcRuntimeDirectory =>
        Path.Join(
            Path.GetDirectoryName(typeof(CohereLocalAssetManager).Assembly.Location) ?? AppContext.BaseDirectory,
            "runtimes",
            "win-x64");

    /// <summary>
    /// Copies the Visual C++ runtime that ships with the plugin next to crispasr.exe, so it also starts
    /// on PCs without the redistributable (exit code 0xC0000135 otherwise). Windows searches the
    /// executable's folder first. An existing file is replaced when it is older, or when it has the
    /// same version but different content (damaged). A newer file is kept.
    /// </summary>
    /// <returns>Whether a file was added or replaced.</returns>
    internal bool InstallVcRuntime(string runtimeDirectory)
    {
        var executable = FindRuntimeExecutable(runtimeDirectory);
        if (executable is null || !Directory.Exists(_vcRuntimeDirectory))
            return false;

        var targetDirectory = Path.GetDirectoryName(executable)!;
        var changed = false;
        foreach (var fileName in VcRuntimeFileNames)
        {
            var source = Path.Join(_vcRuntimeDirectory, fileName);
            if (!File.Exists(source))
                continue;

            var destination = Path.Join(targetDirectory, fileName);
            var olderCopy = false;
            if (File.Exists(destination))
            {
                var comparison = GetFileVersion(destination).CompareTo(GetFileVersion(source));
                if (comparison > 0 || (comparison == 0 && HasSameContent(destination, source)))
                    continue;
                olderCopy = comparison < 0;
            }

            // Copy next to the target and swap it in with a rename, so a failure never leaves a partial file.
            var incoming = destination + ".incoming";
            try
            {
                File.Copy(source, incoming, overwrite: true);
                File.Move(incoming, destination, overwrite: true);
                changed = true;
            }
            catch (Exception exception) when (
                olderCopy && exception is IOException or UnauthorizedAccessException)
            {
                // The older copy is untouched, typically because a running CrispASR process has it loaded.
                // It still works; replace it on the next load. Missing or damaged files propagate the failure.
            }
            finally
            {
                TryDeleteFile(incoming);
            }
        }

        return changed;
    }

    /// <summary>
    /// Whether the path is a Visual C++ file next to crispasr.exe that the plugin can restore itself.
    /// </summary>
    private bool IsBundledVcRuntimeFile(string path)
    {
        var fileName = Path.GetFileName(path);
        var directory = Path.GetDirectoryName(path);
        return directory is not null
            && VcRuntimeFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase)
            && File.Exists(Path.Join(_vcRuntimeDirectory, fileName))
            && File.Exists(Path.Join(directory, "crispasr.exe"));
    }

    private static bool HasSameContent(string first, string second)
    {
        var firstInfo = new FileInfo(first);
        var secondInfo = new FileInfo(second);
        if (firstInfo.Length != secondInfo.Length)
            return false;

        using var firstStream = firstInfo.OpenRead();
        using var secondStream = secondInfo.OpenRead();
        return SHA256.HashData(firstStream).AsSpan().SequenceEqual(SHA256.HashData(secondStream));
    }

    private static Version GetFileVersion(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
    }

    private static bool IsHuggingFaceDownload(string downloadUrl) =>
        Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri)
        && string.Equals(uri.Host, "huggingface.co", StringComparison.OrdinalIgnoreCase);

    private void EnsurePathWithinAssetRoot(string path)
    {
        var rootPrefix = _assetRoot.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);

        if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Asset path escapes plugin storage: {fullPath}");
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

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception exception) when (IsExpectedCleanupFailure(exception))
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (IsExpectedCleanupFailure(exception))
        {
        }
    }

    private static bool IsExpectedCleanupFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or System.Security.SecurityException;
}
