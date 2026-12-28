using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.CohereTranscribe;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed partial class CohereTranscribePluginTests
{
    [WindowsFact]
    public async Task SavedProcessingDeviceAndModelLoadOnFirstPcmRequestAfterRestart()
    {
        using var temp = new TempDirectory(); var host = new FakePluginHostServices(temp.Path);
        var assets = new FakeAssetManager(); var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        await sut.ActivateAsync(host);
        await sut.SaveTextSettingAsync("acceleration", "Cpu", default);
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        sut.SelectModel(CohereTranscribePlugin.ModelId); await sut.DeactivateAsync(); await sut.ActivateAsync(host);
        Assert.True(sut.IsConfigured); Assert.Equal(TranscriptionAccelerationPreference.Cpu, sut.AccelerationPreference);
        var result = await sut.TranscribePcmAsync(new float[] { -1f, 0f, 1f }, "de", false, default);
        Assert.Equal("lokal", result.Text); Assert.Equal(1, server.StartCount);
        Assert.Equal("de", server.LastLanguage); Assert.Equal(50, server.LastAudio!.Length);
        Assert.Equal(short.MinValue, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(server.LastAudio.AsSpan(44)));
        Assert.Equal(short.MaxValue, System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(server.LastAudio.AsSpan(48)));
        await sut.TranscribeAsync(server.LastAudio, "de", false, null, default); Assert.Equal(1, server.StartCount);
        host.FailSettings = true;
        await Assert.ThrowsAsync<IOException>(() => sut.SaveTextSettingAsync("acceleration", "NvidiaCuda", default));
        Assert.Equal(TranscriptionAccelerationPreference.Cpu, sut.AccelerationPreference);
    }

    [Fact]
    public async Task PcmRejectsNonFiniteInputAndCanceledRequestsBeforeStartingSidecar()
    {
        using var temp = new TempDirectory(); var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(new FakeAssetManager(), server);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        await Assert.ThrowsAsync<ArgumentException>(() => sut.TranscribePcmAsync(new float[] { float.NaN }, "de", false, default));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.TranscribePcmAsync(new float[10], "de", false, cts.Token));
        Assert.Equal(0, server.StartCount);
    }

    [Fact]
    public void ManifestAndPluginMetadata_AreLocalAndVersionMatched()
    {
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            TestFile.ReadProjectFile(
                "plugins",
                "TypeWhisper.Plugin.CohereTranscribe",
                "manifest.json"),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        var sut = new CohereTranscribePlugin();

        Assert.NotNull(manifest);
        Assert.Equal("com.typewhisper.cohere-transcribe", manifest.Id);
        Assert.Contains("transcription", manifest.Categories!);
        Assert.True(manifest.IsLocal);
        // The masked Hugging Face token field needs plugin API 1.3.2.
        Assert.Equal("1.3.2", manifest.MinHostVersion);
        Assert.Equal(manifest.Version, sut.PluginVersion);
        Assert.Equal(manifest.Id, sut.PluginId);
        Assert.Equal("cohere-transcribe", sut.ProviderId);
        Assert.True(sut.SupportsModelDownload);
        Assert.True(sut.SupportsLocalLivePreview);
        Assert.IsAssignableFrom<IPcmTranscriptionEnginePlugin>(sut);
        Assert.False(sut.SupportsTranslation);
    }

    [Fact]
    public void ModelMetadata_ExposesTranscribe2And03_2026QuantizationsAndFourteenLanguages()
    {
        var sut = new CohereTranscribePlugin();
        var models = sut.TranscriptionModels;

        Assert.Equal(
            [
                "cohere-transcribe-2-q5_k",
                "cohere-transcribe-2-q8_0",
                "cohere-transcribe-2-nano-q8_0",
                "cohere-transcribe-03-2026-q4_k",
                "cohere-transcribe-03-2026-q5_0",
                "cohere-transcribe-03-2026-q6_k",
                "cohere-transcribe-03-2026-q8_0"
            ],
            models.Select(model => model.Id));
        Assert.Equal(
            [
                "Cohere Transcribe 2 (Q5_K)",
                "Cohere Transcribe 2 (Q8_0)",
                "Cohere Transcribe 2 Nano (Q8_0)",
                "Cohere Transcribe 03-2026 (Q4_K)",
                "Cohere Transcribe 03-2026 (Q5_0)",
                "Cohere Transcribe 03-2026 (Q6_K)",
                "Cohere Transcribe 03-2026 (Q8_0)"
            ],
            models.Select(model => model.DisplayName));
        Assert.Equal(
            "cohere-transcribe-2-q5_k",
            Assert.Single(models, model => model.IsRecommended).Id);
        Assert.All(models, model => Assert.Equal(14, model.LanguageCount));
        Assert.Equal(14, sut.SupportedLanguages.Count);
        Assert.Contains("de", sut.SupportedLanguages);
        Assert.Contains("ja", sut.SupportedLanguages);
        Assert.DoesNotContain("ru", sut.SupportedLanguages);
    }

    [Fact]
    public void DownloadDefinitions_AreRevisionPinnedAndSha256Pinned()
    {
        const string modelRoot =
            "https://huggingface.co/cstr/cohere-transcribe-03-2026-GGUF/resolve/"
            + "2242638d5dfecc6f1dbe6c3a8713b97deb2e150f/";
        var expectedModels = new (string Id, RemoteArtifact Artifact)[]
        {
            (
                "cohere-transcribe-03-2026-q4_k",
                new RemoteArtifact(
                    "cohere-transcribe-q4_k.gguf",
                    modelRoot + "cohere-transcribe-q4_k.gguf",
                    1_510_362_752,
                    "2931fc0ac6d6708eef5389aadf1ebd5eec7b8e764bac385be585e910c0e7b410")),
            (
                "cohere-transcribe-03-2026-q5_0",
                new RemoteArtifact(
                    "cohere-transcribe-q5_0.gguf",
                    modelRoot + "cohere-transcribe-q5_0.gguf",
                    1_738_722_944,
                    "a09696c5cc2ed5052bf290c4f2beb35abc69c0d6986842042d92bebb22c9184e")),
            (
                "cohere-transcribe-03-2026-q6_k",
                new RemoteArtifact(
                    "cohere-transcribe-q6_k.gguf",
                    modelRoot + "cohere-transcribe-q6_k.gguf",
                    1_981_355_648,
                    "0ad2634e0ba34efa38a47d4fd4cf34d7a2d738d8486d83b8d5a178f823109c52")),
            (
                "cohere-transcribe-03-2026-q8_0",
                new RemoteArtifact(
                    "cohere-transcribe-q8_0.gguf",
                    modelRoot + "cohere-transcribe-q8_0.gguf",
                    2_423_803_520,
                    "c8620cb182a7c04e311e6c24e478b94f7ecd7f1b5230bf39fffa8daf94644f51"))
        };
        var actualModels = CohereModelCatalog.All
            .Where(model => model.Family == CohereModelFamily.Transcribe03_2026)
            .Select(model => (model.Id, model.Artifact))
            .ToArray();

        Assert.Equal(expectedModels, actualModels);
        Assert.Equal(
            new RemoteArtifact(
                "ggml-silero-v6.2.0.bin",
                "https://huggingface.co/ggml-org/whisper-vad/resolve/"
                + "9ffd54a1e1ee413ddf265af9913beaf518d1639b/"
                + "ggml-silero-v6.2.0.bin",
                885_098,
                "2aa269b785eeb53a82983a20501ddf7c1d9c48e33ab63a41391ac6c9f7fb6987"),
            CohereLocalAssetManager.VadModel);
        Assert.Equal(
            new RemoteArtifact(
                "ecapa-lid-107-f16.gguf",
                "https://huggingface.co/cstr/ecapa-lid-107-GGUF/resolve/"
                + "95fb0613bf78c6e48305fccd9ce023ac15f0b5a6/"
                + "ecapa-lid-107-f16.gguf",
                42_838_944,
                "59db30ba67cec2f36304f794420779c181124332246f75fc66c349f184110340"),
            CohereLocalAssetManager.LanguageIdModel);
        Assert.Equal(
            new RuntimePackage(
                CrispAsrBackend.Cpu,
                "cpu",
                "0.8.24",
                new RemoteArtifact(
                    "crispasr-windows-x86_64-cpu.zip",
                    "https://github.com/CrispStrobe/CrispASR/releases/download/"
                    + "v0.8.24/crispasr-windows-x86_64-cpu.zip",
                    7_635_428,
                    "a05456c9adac276289060ae83bd77ed7b4d87ccfd447aed804e497d76e73f8f8")),
            CohereLocalAssetManager.CpuRuntime);
        Assert.Equal(
            new RuntimePackage(
                CrispAsrBackend.Cuda,
                "cuda",
                "0.8.24",
                new RemoteArtifact(
                    "crispasr-windows-x86_64-cuda.zip",
                    "https://github.com/CrispStrobe/CrispASR/releases/download/"
                    + "v0.8.24/crispasr-windows-x86_64-cuda.zip",
                    729_126_487,
                    "832af6218508ac52fc71ac5653c433786bdfae81f775e2c77bfefd05df6f255b")),
            CohereLocalAssetManager.CudaRuntime);
        Assert.Equal(
            new RuntimePackage(
                CrispAsrBackend.Vulkan,
                "vulkan",
                "0.8.24",
                new RemoteArtifact(
                    "crispasr-windows-x86_64-vulkan.zip",
                    "https://github.com/CrispStrobe/CrispASR/releases/download/"
                    + "v0.8.24/crispasr-windows-x86_64-vulkan.zip",
                    35_580_185,
                    "70956638045042b49f61f9f04ee9ceae9fc8b450f6f56a10fc98c2088207628a")),
            CohereLocalAssetManager.VulkanRuntime);
    }

    [Fact]
    public void ModelPaths_KeepQuantizationsSeparateAndReuseAuxiliaryModels()
    {
        using var temp = new TempDirectory();
        using var sut = new CohereLocalAssetManager(temp.Path);

        var paths = CohereModelCatalog.All
            .ToDictionary(model => model.Id, model => sut.GetModelPaths(model.Id));
        var defaultPaths = paths[CohereModelCatalog.DefaultModelId];

        Assert.Equal(
            CohereModelCatalog.All.Select(model => model.Artifact.FileName),
            CohereModelCatalog.All.Select(model => Path.GetFileName(paths[model.Id].ModelPath)));
        Assert.Equal(
            CohereModelCatalog.All.Count,
            paths.Values.Select(path => path.ModelPath).Distinct(StringComparer.Ordinal).Count());
        Assert.All(
            paths.Values,
            path =>
            {
                Assert.Equal(defaultPaths.VadModelPath, path.VadModelPath);
                Assert.Equal(defaultPaths.LanguageIdModelPath, path.LanguageIdModelPath);
                Assert.Equal(defaultPaths.CacheDirectory, path.CacheDirectory);
            });
    }

    [Fact]
    public void SelectModel_AcceptsPublishedQuantizationsAndRejectsUnknownIds()
    {
        using var sut = new CohereTranscribePlugin();

        foreach (var model in CohereModelCatalog.All)
        {
            sut.SelectModel(model.Id);
            Assert.Equal(model.Id, sut.SelectedModelId);
        }

        Assert.Throws<ArgumentException>(() => sut.SelectModel("cohere-unknown"));
    }

    [Fact]
    public async Task DownloadVerifiedAsync_ResumesWithVerifiedRangeChunks()
    {
        using var temp = new TempDirectory();
        var payload = Encoding.UTF8.GetBytes("cohere-local");
        var destination = Path.Join(temp.Path, "model.gguf.download");
        await File.WriteAllBytesAsync(destination, payload[..3]);

        var handler = new RangeDownloadHandler(payload);
        using var httpClient = new HttpClient(handler);
        using var sut = new CohereLocalAssetManager(
            temp.Path,
            httpClient,
            downloadChunkSizeBytes: 4,
            downloadInactivityTimeout: TimeSpan.FromSeconds(5),
            maxDownloadAttempts: 2,
            downloadRetryDelay: TimeSpan.Zero);
        var artifact = new RemoteArtifact(
            "model.gguf",
            "https://downloads.example/model.gguf",
            payload.Length,
            Convert.ToHexStringLower(SHA256.HashData(payload)));

        await sut.DownloadVerifiedAsync(
            artifact,
            destination,
            progress: null,
            CancellationToken.None);

        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
        Assert.Equal(["bytes=3-6", "bytes=7-10", "bytes=11-11"], handler.RequestedRanges);
    }

    [Fact]
    public async Task EnsureModelAsync_ChecksOnlyMissingBytesAndKeepsPartialDownload()
    {
        using var temp = new TempDirectory();
        var handler = new RangeDownloadHandler([]);
        using var httpClient = new HttpClient(handler);
        string? probed = null;
        using var sut = new CohereLocalAssetManager(
            temp.Path,
            httpClient,
            availableBytes: directory => { probed = directory; return 512L * 1024 * 1024; });
        var model = CohereModelCatalog.Resolve(CohereModelCatalog.Q5ModelId);
        var paths = sut.GetModelPaths(model.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.ModelPath)!);
        const int partialBytes = 1_000_000;
        await File.WriteAllBytesAsync(paths.ModelPath + ".download", new byte[partialBytes]);
        // A full-size VAD file without a verification marker may still be replaced, so it counts in full.
        Directory.CreateDirectory(Path.GetDirectoryName(paths.VadModelPath)!);
        await using (var unverified = File.Create(paths.VadModelPath))
            unverified.SetLength(CohereLocalAssetManager.VadModel.SizeBytes);

        var error = await Assert.ThrowsAsync<TypeWhisper.PluginSDK.Helpers.InsufficientModelStorageException>(
            () => sut.EnsureModelAsync(model.Id, progress: null, CancellationToken.None));

        Assert.Equal(Path.GetDirectoryName(paths.ModelPath), probed);
        Assert.Equal(
            sut.GetModelTransferSize(model.Id) - partialBytes + TypeWhisper.PluginSDK.Helpers.ModelStorageSpace.ReserveBytes,
            error.RequiredBytes);
        Assert.StartsWith("Not enough free disk space to download Cohere Transcribe 03-2026 (Q5_0).", error.Message);
        Assert.Equal(partialBytes, new FileInfo(paths.ModelPath + ".download").Length);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_DoesNotRetryWhenTheDiskIsFull()
    {
        using var temp = new TempDirectory();
        var handler = new DiskFullDownloadHandler();
        using var httpClient = new HttpClient(handler);
        using var sut = new CohereLocalAssetManager(
            temp.Path,
            httpClient,
            downloadChunkSizeBytes: 64,
            downloadInactivityTimeout: TimeSpan.FromSeconds(5),
            maxDownloadAttempts: 3,
            downloadRetryDelay: TimeSpan.Zero);
        var artifact = new RemoteArtifact("model.gguf", "https://downloads.example/model.gguf", 32, new string('0', 64));

        var error = await Assert.ThrowsAsync<IOException>(() => sut.DownloadVerifiedAsync(
            artifact,
            Path.Join(temp.Path, "model.gguf.download"),
            progress: null,
            CancellationToken.None));

        Assert.True(TypeWhisper.PluginSDK.Helpers.ModelStorageSpace.IsDiskFull(error));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_RetriesTransientRangeFailure()
    {
        using var temp = new TempDirectory();
        var payload = Encoding.UTF8.GetBytes("retry-local");
        var destination = Path.Join(temp.Path, "model.gguf.download");
        var handler = new RangeDownloadHandler(payload, failuresRemaining: 1);
        using var httpClient = new HttpClient(handler);
        using var sut = new CohereLocalAssetManager(
            temp.Path,
            httpClient,
            downloadChunkSizeBytes: 64,
            downloadInactivityTimeout: TimeSpan.FromSeconds(5),
            maxDownloadAttempts: 2,
            downloadRetryDelay: TimeSpan.Zero);
        var artifact = new RemoteArtifact(
            "model.gguf",
            "https://downloads.example/model.gguf",
            payload.Length,
            Convert.ToHexStringLower(SHA256.HashData(payload)));

        await sut.DownloadVerifiedAsync(
            artifact,
            destination,
            progress: null,
            CancellationToken.None);

        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_AcceptsCompletedRangeAfterLateStreamFailure()
    {
        using var temp = new TempDirectory();
        var payload = Encoding.UTF8.GetBytes("completed-before-dispose");
        var destination = Path.Join(temp.Path, "model.gguf.download");
        var handler = new RangeDownloadHandler(payload, disposeFailuresRemaining: 1);
        using var httpClient = new HttpClient(handler);
        using var sut = new CohereLocalAssetManager(
            temp.Path,
            httpClient,
            downloadChunkSizeBytes: 64,
            downloadInactivityTimeout: TimeSpan.FromSeconds(5),
            maxDownloadAttempts: 2,
            downloadRetryDelay: TimeSpan.Zero);
        var artifact = new RemoteArtifact(
            "model.gguf",
            "https://downloads.example/model.gguf",
            payload.Length,
            Convert.ToHexStringLower(SHA256.HashData(payload)));

        await sut.DownloadVerifiedAsync(
            artifact,
            destination,
            progress: null,
            CancellationToken.None);

        Assert.Equal(payload, await File.ReadAllBytesAsync(destination));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_SendsTokenOnlyToHuggingFace()
    {
        using var temp = new TempDirectory();
        var payload = Encoding.UTF8.GetBytes("authenticated-local");
        var handler = new RangeDownloadHandler(payload);
        using var httpClient = new HttpClient(handler);
        using var sut = new CohereLocalAssetManager(
            temp.Path,
            httpClient,
            downloadChunkSizeBytes: 64,
            downloadInactivityTimeout: TimeSpan.FromSeconds(5),
            maxDownloadAttempts: 2,
            downloadRetryDelay: TimeSpan.Zero);
        sut.SetHuggingFaceToken("hf_read_only_test");

        var hash = Convert.ToHexStringLower(SHA256.HashData(payload));
        await sut.DownloadVerifiedAsync(
            new RemoteArtifact(
                "model.gguf",
                "https://huggingface.co/example/model/resolve/revision/model.gguf",
                payload.Length,
                hash),
            Path.Join(temp.Path, "model.gguf.download"),
            progress: null,
            CancellationToken.None);
        await sut.DownloadVerifiedAsync(
            new RemoteArtifact(
                "runtime.zip",
                "https://github.com/example/runtime/releases/download/v1/runtime.zip",
                payload.Length,
                hash),
            Path.Join(temp.Path, "runtime.zip.download"),
            progress: null,
            CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("huggingface.co", handler.Requests[0].Host);
        Assert.Equal("Bearer", handler.Requests[0].AuthorizationScheme);
        Assert.Equal("hf_read_only_test", handler.Requests[0].AuthorizationParameter);
        Assert.Equal("github.com", handler.Requests[1].Host);
        Assert.Null(handler.Requests[1].AuthorizationScheme);
        Assert.Null(handler.Requests[1].AuthorizationParameter);
    }

    [Theory]
    [InlineData(TranscriptionAccelerationPreference.Auto, true, true, "Cuda,Vulkan,Cpu")]
    [InlineData(TranscriptionAccelerationPreference.Auto, false, true, "Vulkan,Cpu")]
    [InlineData(TranscriptionAccelerationPreference.Auto, false, false, "Cpu")]
    [InlineData(TranscriptionAccelerationPreference.Cpu, false, false, "Cpu")]
    [InlineData(TranscriptionAccelerationPreference.NvidiaCuda, false, false, "Cuda")]
    [InlineData(TranscriptionAccelerationPreference.AmdVulkan, false, false, "Vulkan")]
    public void ResolveBackendCandidates_MapsPreferencesAndAutomaticFallbackOrder(
        TranscriptionAccelerationPreference preference,
        bool cudaAvailable,
        bool vulkanAvailable,
        string expected)
    {
        var actual = CohereTranscribePlugin.ResolveBackendCandidates(
            preference,
            cudaAvailable,
            vulkanAvailable);

        Assert.Equal(expected, string.Join(",", actual));
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("de-DE", "de")]
    [InlineData("PT_br", "pt")]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData("ru", null)]
    public void NormalizeLanguageOrNull_UsesOnlySupportedPrimaryLanguageCodes(
        string input,
        string? expected)
    {
        Assert.Equal(expected, CohereTranscribePlugin.NormalizeLanguageOrNull(input));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(8, 4)]
    [InlineData(16, 8)]
    [InlineData(64, 12)]
    public void GetRecommendedThreadCount_UsesPhysicalCoreApproximationWithCap(
        int logicalProcessors,
        int expected)
    {
        Assert.Equal(
            expected,
            CohereTranscribePlugin.GetRecommendedThreadCount(logicalProcessors));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  hf_example  ", "hf_example")]
    public void NormalizeHuggingFaceToken_TrimsAndKeepsOptionalValues(
        string? token,
        string? expected)
    {
        Assert.Equal(expected, CohereTranscribePlugin.NormalizeHuggingFaceToken(token));
    }

    [Theory]
    [InlineData("hf_bad token")]
    [InlineData("hf_bad\ntoken")]
    public void NormalizeHuggingFaceToken_RejectsWhitespaceInsideToken(string token)
    {
        Assert.Throws<ArgumentException>(() =>
            CohereTranscribePlugin.NormalizeHuggingFaceToken(token));
    }

    [WindowsFact]
    public void BuildStartInfo_IsLoopbackOnlyAuthenticatedAndUsesManagedAuxiliaryModels()
    {
        var paths = new CohereModelPaths(
            @"C:\models\cohere.gguf",
            @"C:\models\vad.bin",
            @"C:\models\lid.gguf",
            @"C:\models\cache");
        var configuration = new CrispAsrServerConfiguration(
            CohereModelCatalog.Q5ModelId,
            @"C:\runtime\crispasr.exe",
            paths,
            CrispAsrBackend.Cuda,
            8);
        const string apiKey = "not-on-the-command-line";

        var startInfo = CrispAsrServer.BuildStartInfo(configuration, 43123, apiKey);
        var arguments = startInfo.Arguments;

        Assert.Equal(Path.Join(Environment.SystemDirectory, "cmd.exe"), startInfo.FileName);
        Assert.StartsWith("/d /s /v:off /c ", arguments, StringComparison.Ordinal);
        Assert.Contains("\"%TYPEWHISPER_CRISPASR_EXECUTABLE%\"", arguments);
        Assert.Contains("--host 127.0.0.1", arguments);
        Assert.Contains("--port 43123", arguments);
        Assert.Contains("--backend cohere", arguments);
        Assert.Contains("--model \"%TYPEWHISPER_CRISPASR_MODEL%\"", arguments);
        Assert.Contains("--lid-backend ecapa", arguments);
        Assert.Contains("--lid-model \"%TYPEWHISPER_CRISPASR_LID_MODEL%\"", arguments);
        Assert.Contains("--vad-model \"%TYPEWHISPER_CRISPASR_VAD_MODEL%\"", arguments);
        Assert.Contains("--gpu-backend cuda", arguments);
        Assert.Contains("--strict-pipeline", arguments);
        Assert.Contains("--require-vad", arguments);
        Assert.DoesNotContain("--api-keys", arguments);
        Assert.DoesNotContain(apiKey, arguments);
        Assert.Equal(@"C:\runtime", startInfo.WorkingDirectory);
        Assert.Equal(apiKey, startInfo.Environment["CRISPASR_API_KEYS"]);
        Assert.Equal(paths.CacheDirectory, startInfo.Environment["CRISPASR_CACHE_DIR"]);
        Assert.Equal(
            configuration.ExecutablePath,
            startInfo.Environment["TYPEWHISPER_CRISPASR_EXECUTABLE"]);
        Assert.Equal(paths.ModelPath, startInfo.Environment["TYPEWHISPER_CRISPASR_MODEL"]);
        Assert.Equal(paths.LanguageIdModelPath, startInfo.Environment["TYPEWHISPER_CRISPASR_LID_MODEL"]);
        Assert.Equal(paths.VadModelPath, startInfo.Environment["TYPEWHISPER_CRISPASR_VAD_MODEL"]);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, startInfo.WindowStyle);
    }

    [WindowsFact]
    public void ResolveUnpackagedChildPath_MapsMsixRedirectedLocalAppDataOnlyOnce()
    {
        const string localAppData = @"C:\Users\tester\AppData\Local";
        const string packageFamilyName = "TypeWhisper.TypeWhisper_51tqb5623pxja";
        var physicalLocalAppData = Path.Join(
            localAppData,
            "Packages",
            packageFamilyName,
            "LocalCache",
            "Local");
        var logicalPath = Path.Join(
            localAppData,
            "TypeWhisper-UserData",
            "PluginData",
            "com.typewhisper.cohere-transcribe",
            "runtime",
            "crispasr.exe");
        var physicalPath = Path.Join(
            physicalLocalAppData,
            Path.GetRelativePath(localAppData, logicalPath));

        Assert.Equal(
            physicalPath,
            CrispAsrServer.ResolveUnpackagedChildPath(
                logicalPath,
                localAppData,
                physicalLocalAppData));
        Assert.Equal(
            physicalPath,
            CrispAsrServer.ResolveUnpackagedChildPath(
                physicalPath,
                localAppData,
                physicalLocalAppData));
        Assert.Equal(
            @"D:\Models\cohere.gguf",
            CrispAsrServer.ResolveUnpackagedChildPath(
                @"D:\Models\cohere.gguf",
                localAppData,
                physicalLocalAppData));
    }

    [WindowsFact]
    public void TryGetPhysicalLocalAppData_ReturnsTheFolderThatHoldsARedirectedFile()
    {
        var root = Path.Join(Path.GetTempPath(), "tw-cohere-physical-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        // CI temp paths can contain 8.3 short names; the final path spells them out, so compare against that spelling.
        var marker = Path.Join(root, "marker");
        File.WriteAllText(marker, string.Empty);
        root = Path.GetDirectoryName(CrispAsrServer.GetFinalPath(marker))!;
        var physicalLocalAppData = Path.Join(root, "Packages", "TypeWhisper.TypeWhisper_51tqb5623pxja", "LocalCache", "Local");
        var localAppData = Path.Join(root, "Local");
        var relativeExecutable = Path.Join("TypeWhisper-UserData", "Runtimes", "crispasr.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Join(physicalLocalAppData, relativeExecutable))!);
        File.WriteAllText(Path.Join(physicalLocalAppData, relativeExecutable), "runtime");
        var plainFile = Path.Join(root, "Plain", "crispasr.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(plainFile)!);
        File.WriteAllText(plainFile, "runtime");
        try
        {
            // A junction stands in for the Store's redirection: the file is reachable below localAppData but stored elsewhere.
            using (var mklink = Process.Start(new ProcessStartInfo(
                Path.Join(Environment.SystemDirectory, "cmd.exe"),
                $"/d /c mklink /J \"{localAppData}\" \"{physicalLocalAppData}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            })!)
            {
                mklink.StandardOutput.ReadToEnd();
                mklink.WaitForExit();
                Assert.Equal(0, mklink.ExitCode);
            }

            var executable = Path.Join(localAppData, relativeExecutable);
            Assert.Equal(
                Path.GetFullPath(physicalLocalAppData),
                CrispAsrServer.TryGetPhysicalLocalAppData(executable, localAppData),
                ignoreCase: true);
            Assert.Null(CrispAsrServer.TryGetPhysicalLocalAppData(plainFile, Path.Join(root, "Plain")));
            Assert.Null(CrispAsrServer.TryGetPhysicalLocalAppData(plainFile, localAppData));
            Assert.Null(CrispAsrServer.TryGetPhysicalLocalAppData(
                Path.Join(localAppData, "missing.exe"),
                localAppData));
        }
        finally
        {
            if (Directory.Exists(localAppData))
                Directory.Delete(localAppData);
            Directory.Delete(root, recursive: true);
        }
    }

    [WindowsFact]
    public async Task WindowsProcessJob_DisposeTerminatesAssignedProcess()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Join(Environment.SystemDirectory, "ping.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("127.0.0.1");
        startInfo.ArgumentList.Add("-n");
        startInfo.ArgumentList.Add("30");
        startInfo.ArgumentList.Add("-w");
        startInfo.ArgumentList.Add("1000");

        using var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            started = process.Start();
            Assert.True(started);
            using (WindowsProcessJob.CreateAndAssign(process))
            {
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.HasExited);
        }
        finally
        {
            if (started && !process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task ExtractArchiveAsync_RejectsPathTraversal()
    {
        using var temp = new TempDirectory();
        var archivePath = Path.Join(temp.Path, "malicious.zip");
        var destination = Path.Join(temp.Path, "runtime");
        var escapedPath = Path.Join(temp.Path, "escaped.txt");

        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../escaped.txt");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("must not escape");
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            CohereLocalAssetManager.ExtractArchiveAsync(
                archivePath,
                destination,
                CancellationToken.None));
        Assert.False(File.Exists(escapedPath));
    }

    [Fact]
    public async Task RemoveModelAsync_DeletesModelArtifactsAndKeepsSharedAssets()
    {
        using var temp = new TempDirectory();
        using var sut = new CohereLocalAssetManager(temp.Path);
        var paths = sut.GetModelPaths(CohereModelCatalog.DefaultModelId);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.ModelPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.VadModelPath)!);
        await File.WriteAllTextAsync(paths.ModelPath, "model");
        await File.WriteAllTextAsync(paths.ModelPath + ".sha256", "hash");
        await File.WriteAllTextAsync(paths.ModelPath + ".download", "partial");
        await File.WriteAllTextAsync(paths.VadModelPath, "vad");
        await File.WriteAllTextAsync(paths.LanguageIdModelPath, "language-id");

        await sut.RemoveModelAsync(CohereModelCatalog.DefaultModelId, CancellationToken.None);

        Assert.False(File.Exists(paths.ModelPath));
        Assert.False(File.Exists(paths.ModelPath + ".sha256"));
        Assert.False(File.Exists(paths.ModelPath + ".download"));
        Assert.True(File.Exists(paths.VadModelPath));
        Assert.True(File.Exists(paths.LanguageIdModelPath));
    }

    [WindowsTheory]
    [InlineData(CohereModelCatalog.Q4KModelId)]
    [InlineData(CohereModelCatalog.DefaultModelId)]
    [InlineData(CohereModelCatalog.Q6KModelId)]
    [InlineData(CohereModelCatalog.Q8ModelId)]
    public async Task PluginLifecycle_UsesSelectedQuantizationAndManagedCpuRuntime(string modelId)
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        var host = new FakePluginHostServices(temp.Path);
        var downloadProgress = new List<double>();
        var expectedModelPath = assets.GetModelPaths(modelId).ModelPath;

        await sut.ActivateAsync(host);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(
            modelId,
            new InlineProgress<double>(downloadProgress.Add),
            CancellationToken.None);
        await sut.LoadModelAsync(modelId, CancellationToken.None);
        sut.SelectModel(modelId);
        var result = await sut.TranscribeAsync(
            [1, 2, 3],
            "de-DE",
            translate: false,
            prompt: "ignored",
            CancellationToken.None);

        Assert.True(assets.ModelInstalled);
        Assert.Equal(modelId, assets.LastEnsuredModelId);
        Assert.Equal([CrispAsrBackend.Cpu], assets.EnsuredRuntimes);
        Assert.Equal(modelId, server.LastConfiguration?.ModelId);
        Assert.Equal(expectedModelPath, server.LastConfiguration?.ModelPaths.ModelPath);
        Assert.Equal(CrispAsrBackend.Cpu, server.LastConfiguration?.Backend);
        Assert.Equal("de", server.LastLanguage);
        Assert.Equal("lokal", result.Text);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, sut.AccelerationStatus.ActiveBackend);
        Assert.Equal("Using CPU", sut.AccelerationStatus.DisplayText);
        Assert.Contains(downloadProgress, value => value >= 1);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            sut.TranscribeAsync(
                [1],
                "de",
                translate: true,
                prompt: null,
                CancellationToken.None));

        await sut.UnloadModelAsync();
        Assert.False(server.IsRunning);
    }

    [WindowsFact]
    public async Task PluginRemoveModelAsync_StopsActiveSidecarAndRemovesSelectedQuantization()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(
            CohereModelCatalog.DefaultModelId,
            progress: null,
            CancellationToken.None);
        await sut.LoadModelAsync(CohereModelCatalog.DefaultModelId, CancellationToken.None);

        await sut.RemoveModelAsync(CohereModelCatalog.DefaultModelId, CancellationToken.None);

        Assert.True(sut.SupportsModelRemoval);
        Assert.False(server.IsRunning);
        Assert.False(assets.IsModelInstalled(CohereModelCatalog.DefaultModelId));
        Assert.Contains(CrispAsrBackend.Cpu, assets.EnsuredRuntimes);
    }

    [WindowsFact]
    public async Task RuntimeVerificationDetectsMissingAndSameSizeChangedDependencies()
    {
        using var temp = new TempDirectory();
        var executable = Path.Join(temp.Path, "crispasr.exe");
        var dependency = Path.Join(temp.Path, "backend.dll");
        await File.WriteAllBytesAsync(executable, [1, 2]);
        await File.WriteAllBytesAsync(dependency, [3, 4]);
        await CohereLocalAssetManager.WriteRuntimeFilesAsync(temp.Path, default);
        Assert.True(CohereLocalAssetManager.RuntimeFilesMatchMetadata(temp.Path));
        Assert.True(await CohereLocalAssetManager.VerifyRuntimeFilesAsync(temp.Path, default));
        var stamp = File.GetLastWriteTimeUtc(dependency);
        await File.WriteAllBytesAsync(dependency, [4, 3]);
        File.SetLastWriteTimeUtc(dependency, stamp);
        Assert.False(await CohereLocalAssetManager.VerifyRuntimeFilesAsync(temp.Path, default));
        File.Delete(dependency);
        Assert.False(CohereLocalAssetManager.RuntimeFilesMatchMetadata(temp.Path));
        Assert.False(await CohereLocalAssetManager.VerifyRuntimeFilesAsync(temp.Path, default));
    }

    [WindowsFact]
    public async Task MalformedRuntimeManifestDoesNotDisableTheProvider()
    {
        using var temp = new TempDirectory();
        await File.WriteAllTextAsync(Path.Join(temp.Path, ".typewhisper-runtime.files.json"), "[null]");
        Assert.False(CohereLocalAssetManager.RuntimeFilesMatchMetadata(temp.Path));
        Assert.False(await CohereLocalAssetManager.VerifyRuntimeFilesAsync(temp.Path, default));
    }

    [WindowsFact]
    public async Task RuntimeVerificationRejectsPathsOutsideTheRuntimeDirectory()
    {
        using var temp = new TempDirectory();
        var entries = new[] { new CohereLocalAssetManager.RuntimeFile("../outside.dll", 2, 0, new string('a', 64)) };
        await File.WriteAllTextAsync(Path.Join(temp.Path, ".typewhisper-runtime.files.json"), System.Text.Json.JsonSerializer.Serialize(entries));
        Assert.False(CohereLocalAssetManager.RuntimeFilesMatchMetadata(temp.Path));
        Assert.False(await CohereLocalAssetManager.VerifyRuntimeFilesAsync(temp.Path, default));
    }

    [WindowsFact]
    public async Task RemovalUnloadsTheOnlySelectedModelWithoutAnotherDownload()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        var host = new FakePluginHostServices(temp.Path);
        await sut.ActivateAsync(host);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        await sut.LoadModelAsync(CohereTranscribePlugin.ModelId, default);
        sut.SelectModel(CohereTranscribePlugin.ModelId);
        Assert.Empty(sut.SettingsActions);
        await sut.RemoveModelAsync(CohereTranscribePlugin.ModelId, default);
        Assert.Null(sut.SelectedModelId);
        Assert.False(server.IsRunning);
        Assert.False(assets.IsModelInstalled(CohereTranscribePlugin.ModelId));
        await sut.DeactivateAsync();
        await sut.ActivateAsync(host);
        Assert.Null(sut.SelectedModelId);
    }

    [WindowsFact]
    public async Task CachedArtifactWithStaleMarkerIsRehashedAndInvalidated()
    {
        using var temp = new TempDirectory();
        var path = Path.Join(temp.Path, "model.bin");
        byte[] expected = [1, 2, 3];
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(expected));
        await File.WriteAllBytesAsync(path, [3, 2, 1]);
        await File.WriteAllTextAsync(path + ".sha256", hash);
        var artifact = new RemoteArtifact("model.bin", "https://fixture.invalid/model", 3, hash);
        var method = typeof(CohereLocalAssetManager).GetMethod("TryAdoptExistingArtifactAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Func<string?> refused = () => "Downloads are turned off.";
        Assert.False(await (Task<bool>)method.Invoke(null, [artifact, path, refused, CancellationToken.None])!);
        Assert.True(File.Exists(path + ".sha256"));
        Assert.False(await (Task<bool>)method.Invoke(null, [artifact, path, null, CancellationToken.None])!);
        Assert.False(File.Exists(path + ".sha256"));
    }

    [WindowsFact]
    public void WildcardListenerIsNotAcceptedAsLoopbackOnly()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        Assert.Null(LoopbackListenerOwner.FindProcess(port));
    }

    [WindowsFact]
    public async Task ModelWithoutRuntimeStillOffersDownloadAfterCancellation()
    {
        using var temp = new TempDirectory();
        using var cancellation = new CancellationTokenSource();
        var assets = new FakeAssetManager { BeforeEnsureRuntime = () => cancellation.Cancel() };
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, cancellation.Token));
        Assert.True(assets.IsModelInstalled(CohereTranscribePlugin.ModelId));
        Assert.False(sut.IsModelDownloaded(CohereTranscribePlugin.ModelId));
        sut.SelectModel(CohereTranscribePlugin.ModelId);
        Assert.False(sut.IsConfigured);
        assets.BeforeEnsureRuntime = null;
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        Assert.True(sut.IsModelDownloaded(CohereTranscribePlugin.ModelId));
        Assert.True(sut.IsConfigured);
    }

    [WindowsFact]
    public async Task RemovingAnotherModelPreservesActiveBackendStatus()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        var active = sut.TranscriptionModels[0].Id;
        var other = sut.TranscriptionModels[1].Id;
        await sut.DownloadModelAsync(active, null, default);
        await sut.DownloadModelAsync(other, null, default);
        await sut.LoadModelAsync(active, default);
        var before = sut.AccelerationStatus;
        await sut.RemoveModelAsync(other, default);
        Assert.True(server.IsRunning);
        Assert.Equal(before, sut.AccelerationStatus);
        Assert.True(assets.IsModelInstalled(active));
        Assert.False(assets.IsModelInstalled(other));
    }

    [WindowsFact]
    public async Task TranscribeAsync_RestartsUnexpectedlyStoppedSidecar()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        var host = new FakePluginHostServices(temp.Path);

        await sut.ActivateAsync(host);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(
            CohereModelCatalog.DefaultModelId,
            progress: null,
            CancellationToken.None);
        sut.SelectModel(CohereTranscribePlugin.ModelId);
        await sut.LoadModelAsync(CohereModelCatalog.DefaultModelId, CancellationToken.None);
        Assert.Equal(1, server.StartCount);

        await server.StopAsync();
        Assert.Equal("Not loaded", sut.AccelerationStatus.DisplayText);

        var result = await sut.TranscribeAsync(
            [1, 2, 3],
            "de",
            translate: false,
            prompt: null,
            CancellationToken.None);

        Assert.Equal("lokal", result.Text);
        Assert.True(server.IsRunning);
        Assert.Equal(2, server.StartCount);
        Assert.Equal(CohereModelCatalog.DefaultModelId, server.LastConfiguration?.ModelId);
        Assert.Equal("Using CPU", sut.AccelerationStatus.DisplayText);
    }

    [WindowsFact]
    public async Task TranscribeAsync_RestartsSidecarThatExitsDuringRequest()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);

        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(
            CohereModelCatalog.DefaultModelId,
            progress: null,
            CancellationToken.None);
        sut.SelectModel(CohereTranscribePlugin.ModelId);
        await sut.LoadModelAsync(CohereModelCatalog.DefaultModelId, CancellationToken.None);
        server.FailNextTranscriptionAndStop = true;

        var result = await sut.TranscribeAsync(
            [1, 2, 3],
            "de",
            translate: false,
            prompt: null,
            CancellationToken.None);

        Assert.Equal("lokal", result.Text);
        Assert.True(server.IsRunning);
        Assert.Equal(2, server.StartCount);
        Assert.Equal("Using CPU", sut.AccelerationStatus.DisplayText);
    }

    [Fact]
    public async Task PluginLifecycle_LoadsStoresAndRemovesOptionalHuggingFaceToken()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        var host = new FakePluginHostServices(
            temp.Path,
            new Dictionary<string, string>
            {
                [CohereTranscribePlugin.HuggingFaceTokenSecretName] = "  hf_saved  "
            });

        await sut.ActivateAsync(host);

        Assert.Equal("hf_saved", sut.HuggingFaceToken);
        Assert.Equal("hf_saved", assets.HuggingFaceToken);
        Assert.False(sut.IsConfigured); // A download token does not make an absent model ready.

        await sut.SetHuggingFaceTokenAsync("  hf_replaced  ");

        Assert.Equal("hf_replaced", sut.HuggingFaceToken);
        Assert.Equal("hf_replaced", assets.HuggingFaceToken);
        Assert.Equal(
            "hf_replaced",
            host.Secrets[CohereTranscribePlugin.HuggingFaceTokenSecretName]);

        await sut.SetHuggingFaceTokenAsync("");

        Assert.Null(sut.HuggingFaceToken);
        Assert.Null(assets.HuggingFaceToken);
        Assert.DoesNotContain(
            CohereTranscribePlugin.HuggingFaceTokenSecretName,
            host.Secrets);
    }

    [Fact]
    public async Task ActivateAsync_IgnoresAndRemovesMalformedStoredHuggingFaceToken()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        var host = new FakePluginHostServices(
            temp.Path,
            new Dictionary<string, string>
            {
                [CohereTranscribePlugin.HuggingFaceTokenSecretName] = "hf_bad token"
            });

        await sut.ActivateAsync(host);

        Assert.Null(sut.HuggingFaceToken);
        Assert.Null(assets.HuggingFaceToken);
        Assert.DoesNotContain(
            CohereTranscribePlugin.HuggingFaceTokenSecretName,
            host.Secrets);
        Assert.Contains(
            host.Logs,
            entry => entry.Level == PluginLogLevel.Warning
                && entry.Message.Contains("malformed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HuggingFaceTokenSetting_IsOneMaskedFieldThatSavesKeepsAndRemovesTheToken()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var validationClient = new HttpClient(new StaticResponseHandler(
            HttpStatusCode.OK,
            "{\"name\":\"typewhisper\"}"));
        using var sut = new CohereTranscribePlugin(
            assets,
            new FakeCrispAsrServer(),
            validationClient);
        var host = new FakePluginHostServices(temp.Path);
        await sut.ActivateAsync(host);

        Assert.IsNotAssignableFrom<IModelDownloadRequirementsProvider>(sut);
        Assert.DoesNotContain(sut.GetType().GetMethods(), m => m.Name == "CreateSettingsView");
        var field = Assert.Single(sut.TextSettings, setting => setting.Id == CohereTranscribePlugin.HuggingFaceTokenSettingId);
        Assert.Equal(PluginTextSettingKind.Secret, field.Kind);
        Assert.Equal(PluginSettingsSection.Transcription, field.Section);
        Assert.Equal("", field.Value);
        Assert.Null(field.Placeholder);
        Assert.DoesNotContain(sut.SettingsActions, action => action.Id == CohereTranscribePlugin.RemoveHuggingFaceTokenActionId);

        await sut.SaveTextSettingAsync(CohereTranscribePlugin.HuggingFaceTokenSettingId, "  hf_valid  ", CancellationToken.None);

        Assert.Equal("hf_valid", assets.HuggingFaceToken);
        Assert.Equal("hf_valid", host.Secrets[CohereTranscribePlugin.HuggingFaceTokenSecretName]);
        field = Assert.Single(sut.TextSettings, setting => setting.Id == CohereTranscribePlugin.HuggingFaceTokenSettingId);
        Assert.Equal("", field.Value);
        Assert.NotNull(field.Placeholder);
        Assert.Contains(sut.SettingsActions, action => action.Id == CohereTranscribePlugin.RemoveHuggingFaceTokenActionId);

        // An empty field means nothing was typed, so the saved token stays.
        await sut.SaveTextSettingAsync(CohereTranscribePlugin.HuggingFaceTokenSettingId, "", CancellationToken.None);
        Assert.Equal("hf_valid", assets.HuggingFaceToken);
        Assert.Equal("hf_valid", host.Secrets[CohereTranscribePlugin.HuggingFaceTokenSecretName]);

        var message = await sut.ExecuteSettingsActionAsync(
            CohereTranscribePlugin.RemoveHuggingFaceTokenActionId,
            CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.Null(assets.HuggingFaceToken);
        Assert.DoesNotContain(CohereTranscribePlugin.HuggingFaceTokenSecretName, host.Secrets);
        Assert.Null(Assert.Single(sut.TextSettings, setting => setting.Id == CohereTranscribePlugin.HuggingFaceTokenSettingId).Placeholder);
        Assert.DoesNotContain(sut.SettingsActions, action => action.Id == CohereTranscribePlugin.RemoveHuggingFaceTokenActionId);
        Assert.True(host.CapabilitiesChangedCount >= 2);
    }

    [Fact]
    public async Task HuggingFaceTokenSetting_RejectsInvalidTokenWithoutPersistingIt()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var validationClient = new HttpClient(new StaticResponseHandler(
            HttpStatusCode.Unauthorized,
            "{\"error\":\"invalid token\"}"));
        using var sut = new CohereTranscribePlugin(
            assets,
            new FakeCrispAsrServer(),
            validationClient);
        var host = new FakePluginHostServices(temp.Path);
        await sut.ActivateAsync(host);

        await Assert.ThrowsAsync<ArgumentException>(() => sut.SaveTextSettingAsync(
            CohereTranscribePlugin.HuggingFaceTokenSettingId,
            "hf_invalid",
            CancellationToken.None));

        Assert.Null(assets.HuggingFaceToken);
        Assert.Empty(host.Secrets);
        Assert.DoesNotContain(sut.SettingsActions, action => action.Id == CohereTranscribePlugin.RemoveHuggingFaceTokenActionId);
    }

    [Fact]
    public async Task SetHuggingFaceTokenAsync_DoesNotApplyTokenWhenSecureStoreFails()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        var host = new FakePluginHostServices(temp.Path)
        {
            StoreSecretException = new InvalidOperationException("secure store failed")
        };
        await sut.ActivateAsync(host);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.SetHuggingFaceTokenAsync("hf_new"));

        Assert.Null(sut.HuggingFaceToken);
        Assert.Null(assets.HuggingFaceToken);
        Assert.DoesNotContain(
            CohereTranscribePlugin.HuggingFaceTokenSecretName,
            host.Secrets);
    }

    [Fact]
    public async Task SetHuggingFaceTokenAsync_KeepsExistingTokenWhenSecureDeleteFails()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        var host = new FakePluginHostServices(
            temp.Path,
            new Dictionary<string, string>
            {
                [CohereTranscribePlugin.HuggingFaceTokenSecretName] = "hf_existing"
            })
        {
            DeleteSecretException = new InvalidOperationException("secure delete failed")
        };
        await sut.ActivateAsync(host);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.SetHuggingFaceTokenAsync(null));

        Assert.Equal("hf_existing", sut.HuggingFaceToken);
        Assert.Equal("hf_existing", assets.HuggingFaceToken);
        Assert.Equal(
            "hf_existing",
            host.Secrets[CohereTranscribePlugin.HuggingFaceTokenSecretName]);
    }

    [WindowsFact]
    public async Task LoadingDoesNotPersistSelectionBeforeHostCommitsIt()
    {
        using var temp = new TempDirectory();
        var host = new FakePluginHostServices(temp.Path);
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        await sut.ActivateAsync(host);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        var first = CohereModelCatalog.All[0].Id;
        var next = CohereModelCatalog.All[1].Id;
        sut.SelectModel(first);
        await sut.DownloadModelAsync(next, null, default);
        await sut.LoadModelAsync(next, default);
        Assert.Equal(first, sut.SelectedModelId);
        Assert.Equal(first, host.GetSetting<string>("selectedModel"));
        await sut.LoadModelAsync(next, default); // Already-loaded fast path.
        Assert.Equal(first, sut.SelectedModelId);
        sut.SelectModel(next);
        Assert.Equal(next, host.GetSetting<string>("selectedModel"));
    }

    [WindowsFact]
    public async Task ListenerOwnershipDistinguishesUnrelatedProcessFromAssignedLauncher()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.Equal(Environment.ProcessId, LoopbackListenerOwner.FindProcess(port));
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        using var accepted = await listener.AcceptTcpClientAsync();
        var clientPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;
        Assert.Equal(Environment.ProcessId, LoopbackListenerOwner.FindProcess(port, clientPort));
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Join(Environment.SystemDirectory, "cmd.exe"),
            Arguments = CrispAsrServer.GateLaunchCommand("echo released"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        })!;
        try
        {
            using var job = WindowsProcessJob.CreateAndAssign(child);
            Assert.True(job.ContainsProcess(child.Id));
            Assert.False(job.ContainsProcess(LoopbackListenerOwner.FindProcess(port)!.Value));
            using (var server = new CrispAsrServer((_, _) => { }))
            {
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                typeof(CrispAsrServer).GetField("_processJob", flags)!.SetValue(server, job);
                var http = (HttpClient)typeof(CrispAsrServer).GetField("_httpClient", flags)!.GetValue(server)!;
                Assert.Equal(Timeout.InfiniteTimeSpan, http.Timeout);
                var request = http.GetAsync($"http://127.0.0.1:{port}/health");
                using var unrelatedConnection = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await Assert.ThrowsAsync<HttpRequestException>(() => request);
                var bytes = new byte[1];
                Assert.Equal(0, await unrelatedConnection.GetStream().ReadAsync(bytes).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
                typeof(CrispAsrServer).GetField("_processJob", flags)!.SetValue(server, null);
            }
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { if (!child.HasExited) { child.Kill(true); child.WaitForExit(5000); } }
    }

    [WindowsFact]
    public async Task LauncherCannotRunChildBeforeJobAssignmentAndEofAbortsIt()
    {
        foreach (var release in new[] { false, true })
        {
            using var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Path.Join(Environment.SystemDirectory, "cmd.exe"),
                    Arguments = CrispAsrServer.GateLaunchCommand("echo child-started"),
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                }
            };
            Assert.True(process.Start());
            try
            {
                var output = process.StandardOutput.ReadToEndAsync();
                Assert.False(process.WaitForExit(150));
                using var job = WindowsProcessJob.CreateAndAssign(process);
                if (release) await process.StandardInput.WriteLineAsync("start");
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(release ? "child-started" : "", (await output).Trim());
            }
            finally { if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); } }
        }
    }

    [WindowsFact]
    public async Task UncommittedLoadDoesNotChangeTheNextTranscriptionModel()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager(); var server = new FakeCrispAsrServer();
        var host = new FakePluginHostServices(temp.Path);
        using var sut = new CohereTranscribePlugin(assets, server);
        await sut.ActivateAsync(host);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        var selected = CohereModelCatalog.All[0].Id; var rejected = CohereModelCatalog.All[1].Id;
        await sut.DownloadModelAsync(selected, null, default);
        await sut.DownloadModelAsync(rejected, null, default);
        sut.SelectModel(selected);
        await sut.LoadModelAsync(rejected, default);
        host.FailSettings = true;
        Assert.Throws<IOException>(() => sut.SelectModel(rejected));
        Assert.Equal(selected, sut.SelectedModelId);
        await sut.TranscribeAsync([1,2,3], "de", false, null, default);
        Assert.Equal(selected, server.LastConfiguration?.ModelId);
    }

    [WindowsFact]
    public async Task MissingBackendReportsUnavailableInsteadOfPending()
    {
        using var temp = new TempDirectory();
        var failResolution = false;
        using var sut = new CohereTranscribePlugin(new FakeAssetManager(), new FakeCrispAsrServer(),
            resolveBackends: _ => failResolution ? throw new InvalidOperationException("fixture backend unavailable") : [CrispAsrBackend.Cpu]);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        failResolution = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.LoadModelAsync(CohereTranscribePlugin.ModelId, default));
        Assert.Contains("fixture backend unavailable", sut.AccelerationStatus.Detail);
    }

    [WindowsFact]
    public async Task FreshInstallationDoesNotSelectDownloadedDefaultModel()
    {
        using var temp = new TempDirectory();
        using var sut = new CohereTranscribePlugin(new FakeAssetManager(), new FakeCrispAsrServer());
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        Assert.Null(sut.SelectedModelId);
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        Assert.Null(sut.SelectedModelId);
        Assert.False(sut.IsConfigured);
        await sut.RemoveModelAsync(CohereTranscribePlugin.ModelId, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivationToleratesUnreadableOptionalSecret(bool denied)
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path) { LoadSecretException = denied ? new UnauthorizedAccessException() : new IOException() });
        Assert.Null(assets.HuggingFaceToken);
    }

    [WindowsFact]
    public async Task CanceledLoadRestoresPendingStatus()
    {
        using var temp = new TempDirectory();
        using var cancellation = new CancellationTokenSource();
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        var before = sut.AccelerationStatus;
        assets.BeforeEnsureRuntime = () => cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.LoadModelAsync(CohereTranscribePlugin.ModelId, cancellation.Token));
        Assert.Equal(before, sut.AccelerationStatus);
    }

    [WindowsFact]
    public async Task CanceledDownloadRestoresPendingStatus()
    {
        using var temp = new TempDirectory();
        using var cancellation = new CancellationTokenSource();
        var assets = new FakeAssetManager { BeforeEnsureModel = () => cancellation.Cancel() };
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        var before = sut.AccelerationStatus;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, cancellation.Token));
        Assert.Equal(before, sut.AccelerationStatus);
    }

    [WindowsFact]
    public void LockedChecksumMarkerReportsUnavailableWithoutThrowing()
    {
        using var temp = new TempDirectory();
        var path = Path.Join(temp.Path, "model.bin");
        File.WriteAllBytes(path, [1,2,3]); File.WriteAllText(path + ".sha256", "hash");
        var artifact = new RemoteArtifact("model.bin", "https://example.invalid/model", 3, "hash");
        CohereLocalAssetManager.WriteArtifactMarker(artifact, path);
        var method = typeof(CohereLocalAssetManager).GetMethod("IsArtifactReady", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        using (var locked = new FileStream(path + ".sha256", FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False((bool)method.Invoke(null, [artifact, path])!);
        Assert.True((bool)method.Invoke(null, [artifact, path])!);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
        Assert.False((bool)method.Invoke(null, [artifact, path])!);
    }

    [WindowsTheory]
    [InlineData("success")]
    [InlineData("cancel")]
    [InlineData("failure")]
    public async Task DownloadingAnotherModelPreservesActiveBackend(string outcome)
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager(); var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        var first = CohereModelCatalog.All[0].Id; var second = CohereModelCatalog.All[1].Id;
        await sut.DownloadModelAsync(first, null, default);
        await sut.LoadModelAsync(first, default);
        var before = sut.AccelerationStatus;
        assets.BeforeEnsureModel = () =>
        {
            if (outcome == "cancel") throw new OperationCanceledException();
            if (outcome == "failure") throw new IOException("fixture download failure");
        };
        if (outcome == "success") await sut.DownloadModelAsync(second, null, default);
        else if (outcome == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => sut.DownloadModelAsync(second, null, default));
        else await Assert.ThrowsAsync<IOException>(() => sut.DownloadModelAsync(second, null, default));
        Assert.True(server.IsRunning);
        Assert.Equal(before, sut.AccelerationStatus);
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoReusesInstalledCpuWithoutDownloadingGpuRuntime(bool metadataDrift)
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager(); var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server, resolveBackends: preference =>
            preference == TranscriptionAccelerationPreference.Cpu ? [CrispAsrBackend.Cpu] : [CrispAsrBackend.Cuda, CrispAsrBackend.Cpu]);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Auto);
        Assert.True(sut.IsModelDownloaded(CohereTranscribePlugin.ModelId));
        Assert.Contains("installed compatible runtime", sut.AccelerationStatus.Detail);
        Assert.DoesNotContain("CUDA", sut.AccelerationStatus.Detail);
        assets.RuntimeMetadataDrift = metadataDrift;
        await sut.DownloadModelAsync(CohereModelCatalog.All.First(model => model.Id != CohereTranscribePlugin.ModelId).Id, null, default);
        Assert.DoesNotContain(CrispAsrBackend.Cuda, assets.EnsuredRuntimes);
        await sut.LoadModelAsync(CohereTranscribePlugin.ModelId, default);
        Assert.Equal(CrispAsrBackend.Cpu, server.ActiveBackend);
        Assert.DoesNotContain(CrispAsrBackend.Cuda, assets.EnsuredRuntimes);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Auto);
        Assert.Equal("Using CPU", sut.AccelerationStatus.DisplayText);
        Assert.DoesNotContain("CUDA", sut.AccelerationStatus.Detail);
    }

    [WindowsFact]
    public async Task RemovingSelectionAlsoUnloadsUncommittedReplacement()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager(); var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        var first = CohereModelCatalog.All[0].Id; var second = CohereModelCatalog.All[1].Id;
        await sut.DownloadModelAsync(first, null, default);
        await sut.DownloadModelAsync(second, null, default);
        sut.SelectModel(first);
        await sut.LoadModelAsync(second, default);
        // The host unloads before removing the selected model.
        await sut.UnloadModelAsync();
        await sut.RemoveModelAsync(first, default);
        Assert.Null(sut.SelectedModelId);
        Assert.False(server.IsRunning);
        Assert.True(assets.IsModelInstalled(second));
    }

    [WindowsFact]
    public async Task MissingListenerInvalidatesRunningLauncher()
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe", "-NoProfile -Command Start-Sleep -Seconds 30")
        { UseShellExecute = false, CreateNoWindow = true })!;
        using var sut = new CrispAsrServer((_, _) => { });
        void Field(string name, object value) => typeof(CrispAsrServer).GetField(name,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(sut, value);
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        Field("_process", process); Field("_baseUrl", "http://127.0.0.1:" + port);
        Field("_apiKey", "fixture"); Field("_modelId", "fixture");
        Assert.True(sut.IsRunning);
        await Assert.ThrowsAnyAsync<IOException>(() => sut.TranscribeAsync([1, 2], null, default));
        Assert.False(sut.IsRunning);
        Assert.Null(sut.ActiveBackend);
    }

    [WindowsFact]
    public async Task FailedSelectionClearKeepsDownloadedWeightsAndPreviousSelection()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager(); var host = new FakePluginHostServices(temp.Path);
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        await sut.ActivateAsync(host);
        sut.SetAccelerationPreference(TranscriptionAccelerationPreference.Cpu);
        await sut.DownloadModelAsync(CohereTranscribePlugin.ModelId, null, default);
        sut.SelectModel(CohereTranscribePlugin.ModelId);
        host.FailSettings = true;
        await Assert.ThrowsAsync<IOException>(() => sut.RemoveModelAsync(CohereTranscribePlugin.ModelId, default));
        Assert.True(assets.IsModelInstalled(CohereTranscribePlugin.ModelId));
        Assert.Equal(CohereTranscribePlugin.ModelId, sut.SelectedModelId);
        Assert.True(sut.IsConfigured);
    }

    [Fact]
    public async Task IncompleteDownloadsCanBeDiscardedWithoutRemovingCompletedAssets()
    {
        using var temp = new TempDirectory();
        using var assets = new CohereLocalAssetManager(temp.Path);
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer());
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        foreach (var path in assets.PartialDownloadPaths())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [1, 2]);
        }
        var completed = assets.GetModelPaths(CohereTranscribePlugin.ModelId).ModelPath;
        await File.WriteAllBytesAsync(completed, [3, 4]);
        Assert.True(assets.HasPartialDownloads);
        Assert.Contains(sut.SettingsActions, action => action.Id == "discard-partial-downloads");
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ExecuteSettingsActionAsync("discard-partial-downloads", cancelled.Token));
        Assert.True(assets.HasPartialDownloads);
        await sut.ExecuteSettingsActionAsync("discard-partial-downloads", default);
        Assert.False(assets.HasPartialDownloads);
        Assert.True(File.Exists(completed));
        Assert.DoesNotContain(sut.SettingsActions, action => action.Id == "discard-partial-downloads");
    }

    [Fact]
    public async Task DiscardRemovesOnlyRecognizedAbandonedRuntimeStagingDirectories()
    {
        using var temp = new TempDirectory();
        using var assets = new CohereLocalAssetManager(temp.Path);
        var parent = Path.Join(temp.Path, "Runtimes", "CrispASR", CohereLocalAssetManager.CrispAsrVersion);
        var abandoned = new[] { "cpu", "cuda", "vulkan" }
            .Select(backend => Path.Join(parent, $".{backend}.{Guid.NewGuid():N}.staging")).ToArray();
        var retained = new[] { "cpu", ".cpu.not-a-guid.staging", $".other.{Guid.NewGuid():N}.staging" }
            .Select(name => Path.Join(parent, name)).ToArray();
        foreach (var directory in abandoned.Concat(retained))
        {
            Directory.CreateDirectory(Path.Join(directory, "nested"));
            await File.WriteAllBytesAsync(Path.Join(directory, "nested", "runtime.dll"), [1, 2]);
        }
        Assert.True(assets.HasPartialDownloads);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => assets.DiscardPartialDownloadsAsync(cancelled.Token));
        Assert.All(abandoned, path => Assert.True(Directory.Exists(path)));
        await assets.DiscardPartialDownloadsAsync(default);
        Assert.All(abandoned, path => Assert.False(Directory.Exists(path)));
        Assert.All(retained, path => Assert.True(File.Exists(Path.Join(path, "nested", "runtime.dll"))));
        Assert.False(assets.HasPartialDownloads);
    }

    [WindowsFact]
    public async Task RuntimeDownloadStopsWhenArchiveAndExtractionDoNotFitAfterRemovingAbandonedStaging()
    {
        using var temp = new TempDirectory();
        var handler = new RangeDownloadHandler([]);
        using var http = new HttpClient(handler);
        using var assets = new CohereLocalAssetManager(temp.Path, http, maxDownloadAttempts: 1, availableBytes: _ => 100L * 1024 * 1024);
        var parent = Path.Join(temp.Path, "Runtimes", "CrispASR", CohereLocalAssetManager.CrispAsrVersion);
        var abandoned = Path.Join(parent, $".cuda.{Guid.NewGuid():N}.staging");
        Directory.CreateDirectory(Path.Join(abandoned, "nested"));
        await File.WriteAllBytesAsync(Path.Join(abandoned, "nested", "runtime.dll"), new byte[16]);

        var error = await Assert.ThrowsAsync<TypeWhisper.PluginSDK.Helpers.InsufficientModelStorageException>(
            () => assets.EnsureRuntimeAsync(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cuda, null, default));

        Assert.Equal(
            2 * CohereLocalAssetManager.CudaRuntime.Archive.SizeBytes + TypeWhisper.PluginSDK.Helpers.ModelStorageSpace.ReserveBytes,
            error.RequiredBytes);
        Assert.StartsWith("Not enough free disk space to download the CrispASR CUDA runtime.", error.Message);
        Assert.False(Directory.Exists(abandoned));
        Assert.Equal(0, handler.RequestCount);
    }

    [WindowsFact]
    public async Task RuntimeTimestampDriftIsReverifiedWithoutDownloading()
    {
        using var temp = new TempDirectory();
        using var http = new HttpClient(new StaticResponseHandler(HttpStatusCode.BadRequest, "Network must not be used"));
        using var assets = new CohereLocalAssetManager(temp.Path, http, maxDownloadAttempts: 1);
        var directory = Path.Join(temp.Path, "Runtimes", "CrispASR", CohereLocalAssetManager.CrispAsrVersion, "cpu");
        Directory.CreateDirectory(directory);
        var executable = Path.Join(directory, "crispasr.exe");
        await File.WriteAllBytesAsync(executable, [1, 2]);
        await CohereLocalAssetManager.WriteRuntimeFilesAsync(directory, default);
        await File.WriteAllTextAsync(Path.Join(directory, ".typewhisper-runtime.sha256"), CohereLocalAssetManager.CpuRuntime.Archive.Sha256);
        File.SetLastWriteTimeUtc(executable, File.GetLastWriteTimeUtc(executable).AddMinutes(1));
        Assert.False(assets.IsRuntimeInstalled(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        Assert.True(assets.CanVerifyRuntimeCache(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        Assert.False(assets.CanVerifyRuntimeCache(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cuda));
        await assets.EnsureRuntimeAsync(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu, null, default);
        Assert.True(assets.IsRuntimeInstalled(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(executable));
    }

    [WindowsFact]
    public async Task ExistingRuntimeGetsBundledVcRuntimeNextToExecutableWithoutDownloading()
    {
        using var temp = new TempDirectory();
        var vcRuntime = Path.Join(temp.Path, "bundled-vc");
        Directory.CreateDirectory(vcRuntime);
        foreach (var name in CohereLocalAssetManager.VcRuntimeFileNames)
            await File.WriteAllTextAsync(Path.Join(vcRuntime, name), name);
        using var http = new HttpClient(new StaticResponseHandler(HttpStatusCode.BadRequest, "Network must not be used"));
        using var assets = new CohereLocalAssetManager(temp.Path, http, maxDownloadAttempts: 1, vcRuntimeDirectory: vcRuntime);
        var directory = Path.Join(temp.Path, "Runtimes", "CrispASR", CohereLocalAssetManager.CrispAsrVersion, "cpu");
        var executableDirectory = Path.Join(directory, "crispasr-windows-x86_64-cpu");
        Directory.CreateDirectory(executableDirectory);
        await File.WriteAllBytesAsync(Path.Join(executableDirectory, "crispasr.exe"), [1, 2]);
        await CohereLocalAssetManager.WriteRuntimeFilesAsync(directory, default);
        await File.WriteAllTextAsync(Path.Join(directory, ".typewhisper-runtime.sha256"), CohereLocalAssetManager.CpuRuntime.Archive.Sha256);

        await assets.EnsureRuntimeAsync(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu, null, default);

        foreach (var name in CohereLocalAssetManager.VcRuntimeFileNames)
            Assert.Equal(name, await File.ReadAllTextAsync(Path.Join(executableDirectory, name)));
        Assert.True(assets.IsRuntimeInstalled(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        var manifest = await File.ReadAllTextAsync(Path.Join(directory, ".typewhisper-runtime.files.json"));
        Assert.Contains("vcruntime140_1.dll", manifest);

        // A second load finds everything in place and leaves the files alone.
        var stamp = File.GetLastWriteTimeUtc(Path.Join(directory, ".typewhisper-runtime.files.json"));
        await assets.EnsureRuntimeAsync(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu, null, default);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Join(directory, ".typewhisper-runtime.files.json")));

        // Damaged or missing bundled files are restored from the plugin, still without a download.
        await File.WriteAllTextAsync(Path.Join(executableDirectory, "vcruntime140.dll"), "damaged");
        File.Delete(Path.Join(executableDirectory, "msvcp140.dll"));
        Assert.False(assets.IsRuntimeInstalled(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        await assets.EnsureRuntimeAsync(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu, null, default);
        Assert.Equal("vcruntime140.dll", await File.ReadAllTextAsync(Path.Join(executableDirectory, "vcruntime140.dll")));
        Assert.Equal("msvcp140.dll", await File.ReadAllTextAsync(Path.Join(executableDirectory, "msvcp140.dll")));
        Assert.True(assets.IsRuntimeInstalled(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        Assert.True(await CohereLocalAssetManager.VerifyRuntimeFilesAsync(directory, default));
    }

    [WindowsFact]
    public async Task VcRuntimeKeepsIdenticalAndNewerCopiesAndReplacesOlderOrDamagedOnes()
    {
        using var temp = new TempDirectory();
        var vcRuntime = Path.Join(temp.Path, "bundled-vc");
        var runtime = Path.Join(temp.Path, "runtime");
        Directory.CreateDirectory(vcRuntime);
        Directory.CreateDirectory(runtime);
        await File.WriteAllBytesAsync(Path.Join(runtime, "crispasr.exe"), [1]);
        await File.WriteAllTextAsync(Path.Join(vcRuntime, "msvcp140.dll"), "bundled");
        await File.WriteAllTextAsync(Path.Join(runtime, "msvcp140.dll"), "bundled");
        using var assets = new CohereLocalAssetManager(temp.Path, vcRuntimeDirectory: vcRuntime);

        Assert.False(assets.InstallVcRuntime(runtime));

        // Same (missing) version resource but different bytes counts as damaged.
        await File.WriteAllTextAsync(Path.Join(runtime, "msvcp140.dll"), "damaged");
        Assert.True(assets.InstallVcRuntime(runtime));
        Assert.Equal("bundled", await File.ReadAllTextAsync(Path.Join(runtime, "msvcp140.dll")));

        // A damaged copy that cannot be replaced is an error, not a working runtime.
        var damaged = Path.Join(runtime, "msvcp140.dll");
        await File.WriteAllTextAsync(damaged, "damaged");
        using (new FileStream(damaged, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Assert.ThrowsAny<Exception>(() => assets.InstallVcRuntime(runtime));
            Assert.True(error is IOException or UnauthorizedAccessException, error.ToString());
        }
        Assert.Equal("damaged", await File.ReadAllTextAsync(damaged));
        Assert.True(assets.InstallVcRuntime(runtime));

        var systemRuntime = Path.Join(Environment.SystemDirectory, "vcruntime140.dll");
        if (File.Exists(systemRuntime))
        {
            File.Copy(systemRuntime, Path.Join(vcRuntime, "vcruntime140.dll"));
            await File.WriteAllTextAsync(Path.Join(runtime, "vcruntime140.dll"), "unversioned");
            Assert.True(assets.InstallVcRuntime(runtime));
            Assert.Equal(await File.ReadAllBytesAsync(systemRuntime), await File.ReadAllBytesAsync(Path.Join(runtime, "vcruntime140.dll")));

            // An older copy in use stays intact until the next load; no partial or temporary file remains.
            var inUse = Path.Join(runtime, "vcruntime140.dll");
            await File.WriteAllTextAsync(inUse, "older");
            using (new FileStream(inUse, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.False(assets.InstallVcRuntime(runtime));
            Assert.Equal("older", await File.ReadAllTextAsync(inUse));
            Assert.DoesNotContain(Directory.EnumerateFiles(runtime), path => path.EndsWith(".incoming", StringComparison.Ordinal));
            Assert.True(assets.InstallVcRuntime(runtime));

            // A newer copy next to the executable is kept.
            File.Copy(systemRuntime, Path.Join(runtime, "vcruntime140_1.dll"), overwrite: true);
            await File.WriteAllTextAsync(Path.Join(vcRuntime, "vcruntime140_1.dll"), "unversioned");
            Assert.False(assets.InstallVcRuntime(runtime));
            Assert.Equal(await File.ReadAllBytesAsync(systemRuntime), await File.ReadAllBytesAsync(Path.Join(runtime, "vcruntime140_1.dll")));
        }

        using var withoutBundle = new CohereLocalAssetManager(temp.Path, vcRuntimeDirectory: Path.Join(temp.Path, "missing"));
        Assert.False(withoutBundle.InstallVcRuntime(runtime));
    }

    [Fact]
    public void StartupExitCodeNamesMissingDll()
    {
        var missingDll = CrispAsrServer.DescribeExitCode(-1073741515);
        Assert.StartsWith("0xC0000135.", missingDll);
        Assert.Contains("Visual C++ Redistributable", missingDll);
        Assert.Equal("0x00000001.", CrispAsrServer.DescribeExitCode(1));
    }

    [WindowsFact]
    public async Task ExitedSidecarOnOccupiedPortIsClassifiedAsRetryableCollision()
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c exit 1")
        { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        using var sut = new CrispAsrServer((_, _) => { });
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var wait = typeof(CrispAsrServer).GetMethod("WaitUntilReadyAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Task Startup() => (Task)wait.Invoke(sut, [process, "http://127.0.0.1:" + port, CancellationToken.None])!;
        await Assert.ThrowsAnyAsync<IOException>(Startup);
        listener.Stop();
        await Assert.ThrowsAsync<InvalidOperationException>(Startup);
    }

    private sealed class FakeAssetManager : ICohereLocalAssetManager
    {
        private readonly HashSet<string> _installedModelIds = [];

        public Action? BeforeEnsureRuntime { get; set; }
        public bool HasPartialDownloads => false;
        public Task DiscardPartialDownloadsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Action? BeforeEnsureModel { get; set; }
        public bool ModelInstalled => _installedModelIds.Count > 0;
        public string? LastEnsuredModelId { get; private set; }
        public string? HuggingFaceToken { get; private set; }
        public List<CrispAsrBackend> EnsuredRuntimes { get; } = [];
        public List<(CohereModelFamily Family, CrispAsrBackend Backend)> EnsuredFamilyRuntimes { get; } = [];

        public void SetHuggingFaceToken(string? token)
        {
            HuggingFaceToken = token;
        }

        public long GetModelTransferSize(string modelId) => 100;
        public bool IsModelInstalled(string modelId) => _installedModelIds.Contains(modelId);
        public bool RuntimeMetadataDrift { get; set; }
        public bool IsRuntimeInstalled(CohereModelFamily family, CrispAsrBackend backend) =>
            !RuntimeMetadataDrift && EnsuredFamilyRuntimes.Contains((family, backend));
        public bool CanVerifyRuntimeCache(CohereModelFamily family, CrispAsrBackend backend) =>
            EnsuredFamilyRuntimes.Contains((family, backend));
        public long GetRuntimeTransferSize(CohereModelFamily family, CrispAsrBackend backend) => 20;
        public CohereModelPaths GetModelPaths(string modelId) => new(
            $@"C:\models\{modelId}.gguf",
            @"C:\models\vad.bin",
            @"C:\models\lid.gguf",
            @"C:\models\cache");
        public string GetRuntimeExecutablePath(CohereModelFamily family, CrispAsrBackend backend) =>
            $@"C:\runtime\{CohereLocalAssetManager.GetRuntimeVersion(family)}\crispasr.exe";

        public Task EnsureModelAsync(
            string modelId,
            IProgress<ArtifactTransferProgress>? progress,
            CancellationToken cancellationToken)
        {
            BeforeEnsureModel?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            LastEnsuredModelId = modelId;
            _installedModelIds.Add(modelId);
            progress?.Report(new ArtifactTransferProgress(100, 100));
            return Task.CompletedTask;
        }

        public Task RemoveModelAsync(string modelId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _installedModelIds.Remove(modelId);
            return Task.CompletedTask;
        }

        public Task EnsureRuntimeAsync(
            CohereModelFamily family,
            CrispAsrBackend backend,
            IProgress<ArtifactTransferProgress>? progress,
            CancellationToken cancellationToken)
        {
            BeforeEnsureRuntime?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (!EnsuredRuntimes.Contains(backend))
                EnsuredRuntimes.Add(backend);
            if (!EnsuredFamilyRuntimes.Contains((family, backend)))
                EnsuredFamilyRuntimes.Add((family, backend));
            progress?.Report(new ArtifactTransferProgress(20, 20));
            return Task.CompletedTask;
        }
    }

    private sealed class DiskFullDownloadHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            var content = new StreamContent(new DiskFullStream());
            content.Headers.ContentLength = 32;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private sealed class DiskFullStream : MemoryStream
        {
            public override int Read(byte[] buffer, int offset, int count) =>
                throw new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.FromException<int>(new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)));

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                Task.FromException<int>(new IOException("There is not enough space on the disk.", unchecked((int)0x80070070)));
        }
    }

    private sealed class RangeDownloadHandler(
        byte[] payload,
        int failuresRemaining = 0,
        int disposeFailuresRemaining = 0) : HttpMessageHandler
    {
        private int _failuresRemaining = failuresRemaining;
        private int _disposeFailuresRemaining = disposeFailuresRemaining;

        public int RequestCount { get; private set; }
        public List<string> RequestedRanges { get; } = [];
        public List<CapturedDownloadRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            Requests.Add(new CapturedDownloadRequest(
                request.RequestUri?.Host,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter));

            if (_failuresRemaining > 0)
            {
                _failuresRemaining--;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            var requestedRange = request.Headers.Range?.Ranges.SingleOrDefault();
            var start = requestedRange?.From ?? 0;
            var end = requestedRange?.To ?? payload.LongLength - 1;
            if (requestedRange is not null)
                RequestedRanges.Add($"bytes={start}-{end}");

            var segment = payload[(int)start..((int)end + 1)];
            HttpContent content;
            if (_disposeFailuresRemaining > 0)
            {
                _disposeFailuresRemaining--;
                content = new StreamContent(new DisposeFailingMemoryStream(segment));
                content.Headers.ContentLength = segment.Length;
            }
            else
            {
                content = new ByteArrayContent(segment);
            }

            var response = new HttpResponseMessage(
                requestedRange is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = content
            };
            if (requestedRange is not null)
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(
                    start,
                    end,
                    payload.LongLength);
            }

            return Task.FromResult(response);
        }
    }

    private sealed class DisposeFailingMemoryStream(byte[] buffer)
        : MemoryStream(buffer, writable: false)
    {
        private bool _shouldFail = true;

        public override async ValueTask DisposeAsync()
        {
            if (_shouldFail)
            {
                _shouldFail = false;
                throw new IOException("Simulated failure after the completed transfer.");
            }

            await base.DisposeAsync();
        }
    }

    private sealed record CapturedDownloadRequest(
        string? Host,
        string? AuthorizationScheme,
        string? AuthorizationParameter);

    private sealed class FakeCrispAsrServer : ICrispAsrServer
    {
        public bool IsRunning { get; private set; }
        public CrispAsrBackend? ActiveBackend { get; private set; }
        public CrispAsrServerConfiguration? LastConfiguration { get; private set; }
        public string? LastLanguage { get; private set; }
        public byte[]? LastAudio { get; private set; }
        public int StartCount { get; private set; }
        public bool FailNextTranscriptionAndStop { get; set; }

        public Task StartAsync(
            CrispAsrServerConfiguration configuration,
            CancellationToken cancellationToken)
        {
            StartCount++;
            LastConfiguration = configuration;
            ActiveBackend = configuration.Backend;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task<PluginTranscriptionResult> TranscribeAsync(
            byte[] wavAudio,
            string? language,
            CancellationToken cancellationToken)
        {
            LastAudio = wavAudio;
            LastLanguage = language;
            if (FailNextTranscriptionAndStop)
            {
                FailNextTranscriptionAndStop = false;
                IsRunning = false;
                ActiveBackend = null;
                throw new HttpRequestException("CrispASR stopped during transcription.");
            }

            return Task.FromResult(new PluginTranscriptionResult("lokal", language, 1, null));
        }

        public Task StopAsync()
        {
            IsRunning = false;
            ActiveBackend = null;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            IsRunning = false;
            ActiveBackend = null;
        }
    }

    private sealed class FakePluginHostServices : IPluginHostServices
    {
        public FakePluginHostServices(
            string pluginAssetDirectory,
            Dictionary<string, string>? secrets = null)
        {
            PluginDataDirectory = pluginAssetDirectory;
            Secrets = secrets ?? [];
        }

        public Dictionary<string, string> Secrets { get; }
        public List<(PluginLogLevel Level, string Message)> Logs { get; } = [];
        public Exception? LoadSecretException { get; init; }
        public Exception? StoreSecretException { get; init; }
        public Exception? DeleteSecretException { get; init; }
        public string PluginDataDirectory { get; }
        public string PluginAssetDirectory => PluginDataDirectory;
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new NoOpPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public IPluginLocalization Localization { get; } = new NoOpPluginLocalization();

        public Task StoreSecretAsync(string key, string value)
        {
            if (StoreSecretException is not null)
                throw StoreSecretException;

            Secrets[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> LoadSecretAsync(string key) =>
            LoadSecretException is { } error ? Task.FromException<string?>(error) : Task.FromResult(Secrets.GetValueOrDefault(key));

        public Task DeleteSecretAsync(string key)
        {
            if (DeleteSecretException is not null)
                throw DeleteSecretException;

            Secrets.Remove(key);
            return Task.CompletedTask;
        }
        private readonly Dictionary<string, JsonElement> _settings = [];
        public bool FailSettings { get; set; }
        public T? GetSetting<T>(string key) => _settings.TryGetValue(key, out var value) ? value.Deserialize<T>() : default;
        public void SetSetting<T>(string key, T value)
        {
            if (FailSettings) throw new IOException("Fixture write failure");
            _settings[key] = JsonSerializer.SerializeToElement(value);
        }
        public void Log(PluginLogLevel level, string message) =>
            Logs.Add((level, message));
        public int CapabilitiesChangedCount { get; private set; }

        public void NotifyCapabilitiesChanged() => CapabilitiesChangedCount++;
    }

    private sealed class StaticResponseHandler(HttpStatusCode statusCode, string content)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            });
    }

    private sealed class NoOpPluginEventBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent) where T : PluginEvent { }
        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : PluginEvent =>
            new NoOpDisposable();
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class NoOpPluginLocalization : IPluginLocalization
    {
        public string CurrentLanguage => "en";
        public IReadOnlyList<string> AvailableLanguages => ["en"];
        public string GetString(string key) => key;
        public string GetString(string key, params object[] args) =>
            string.Format(key, args);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Join(
                System.IO.Path.GetTempPath(),
                $"tw-cohere-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
