using System.IO;
using System.Net;
using System.Net.Http;
using TypeWhisper.Plugin.CohereTranscribe;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public sealed partial class CohereTranscribePluginTests
{
    private static readonly string[] Transcribe2ModelIds =
    [
        CohereModelCatalog.Transcribe2Q5KModelId,
        CohereModelCatalog.Transcribe2Q8ModelId,
        CohereModelCatalog.Transcribe2NanoQ8ModelId
    ];

    [Fact]
    public void Transcribe2Models_ArePinnedBySizeAndSha256AndDownloadFromTheirRepositories()
    {
        var expected = new (string Id, string Repository, string Revision, string FileName, long Size, string Sha256)[]
        {
            (
                "cohere-transcribe-2-q5_k",
                "cstr/cohere-transcribe-2.0-GGUF",
                "2965d8452a2b9f951439f66bc287ec469a4118af",
                "cohere-transcribe-2-q5_k.gguf",
                1_517_371_360,
                "f13ebce25f139a2cff7055b185a54238bc63f47f849ca41cedc5592a9761bb41"),
            (
                "cohere-transcribe-2-q8_0",
                "cstr/cohere-transcribe-2.0-GGUF",
                "2965d8452a2b9f951439f66bc287ec469a4118af",
                "cohere-transcribe-2-q8_0.gguf",
                2_313_732_064,
                "4f9e7fa9b5af1f4f993d6984f2218ffa38502a8578dc821f99aecefbea561820"),
            (
                "cohere-transcribe-2-nano-q8_0",
                "cstr/cohere-transcribe-2.0-nano-GGUF",
                "9a191d6b52e9f34aeb69411cb801c0ec4931f857",
                "cohere-transcribe-2-nano-q8_0.gguf",
                504_498_240,
                "190d17c4cc5eb57cea55d4b8dae41ec1c033c6f7e8a7bd1efcd526d0cc4e9037")
        };

        foreach (var (id, repository, revision, fileName, size, sha256) in expected)
        {
            var model = CohereModelCatalog.Resolve(id);
            Assert.Equal(CohereModelFamily.Transcribe2, model.Family);
            Assert.False(model.UsesAuxiliaryModels);
            Assert.Equal(
                new RemoteArtifact(
                    fileName,
                    $"https://huggingface.co/{repository}/resolve/{revision}/{fileName}",
                    size,
                    sha256),
                model.Artifact);
        }

        Assert.All(
            CohereModelCatalog.All.Where(model => model.Family == CohereModelFamily.Transcribe03_2026),
            model => Assert.True(model.UsesAuxiliaryModels));
        // Q5_0 and Q4_K of Transcribe 2 measured less accurate and are not offered.
        Assert.DoesNotContain(CohereModelCatalog.All, model => model.Id is "cohere-transcribe-2-q5_0" or "cohere-transcribe-2-q4_k");
    }

    [Fact]
    public void NewInstallationsDefaultToTranscribe2Q5KWhileTheAuxiliaryFolderStays()
    {
        using var temp = new TempDirectory();
        using var assets = new CohereLocalAssetManager(temp.Path);
        var plugin = new CohereTranscribePlugin();

        Assert.Equal("cohere-transcribe-2-q5_k", CohereModelCatalog.DefaultModelId);
        Assert.Equal(CohereModelCatalog.DefaultModelId, Assert.Single(plugin.TranscriptionModels, model => model.IsRecommended).Id);
        Assert.False(plugin.TranscriptionModels.Single(model => model.Id == CohereModelCatalog.Q5ModelId).IsRecommended);
        Assert.Equal("Cohere Transcribe 03-2026 (Q5_0)", plugin.TranscriptionModels.Single(model => model.Id == CohereModelCatalog.Q5ModelId).DisplayName);

        // Existing installations keep their verified VAD and language-ID files where 1.2.x stored them.
        var paths = assets.GetModelPaths(CohereModelCatalog.DefaultModelId);
        var auxiliary = Path.Join(temp.Path, "Models", "cohere-transcribe-03-2026-q5_0", "Auxiliary");
        Assert.Equal(Path.Join(auxiliary, "ggml-silero-v6.2.0.bin"), paths.VadModelPath);
        Assert.Equal(Path.Join(auxiliary, "ecapa-lid-107-f16.gguf"), paths.LanguageIdModelPath);
        Assert.Equal(
            Path.Join(temp.Path, "Models", "cohere-transcribe-2-q5_k", "cohere-transcribe-2-q5_k.gguf"),
            paths.ModelPath);
    }

    [Fact]
    public async Task Transcribe2DownloadsOnlyItsWeightsWithoutVadAndLanguageIdFiles()
    {
        using var temp = new TempDirectory();
        var handler = new RangeDownloadHandler([]);
        using var http = new HttpClient(handler);
        using var sut = new CohereLocalAssetManager(temp.Path, http, availableBytes: _ => 1024);

        foreach (var id in Transcribe2ModelIds)
        {
            var model = CohereModelCatalog.Resolve(id);
            Assert.Equal(model.Artifact.SizeBytes, sut.GetModelTransferSize(id));
            var error = await Assert.ThrowsAsync<TypeWhisper.PluginSDK.Helpers.InsufficientModelStorageException>(
                () => sut.EnsureModelAsync(id, progress: null, CancellationToken.None));
            Assert.Equal(model.Artifact.SizeBytes + TypeWhisper.PluginSDK.Helpers.ModelStorageSpace.ReserveBytes, error.RequiredBytes);
            Assert.False(sut.IsModelInstalled(id));
        }

        Assert.Equal(
            CohereModelCatalog.Resolve(CohereModelCatalog.Q5ModelId).Artifact.SizeBytes
                + CohereLocalAssetManager.VadModel.SizeBytes
                + CohereLocalAssetManager.LanguageIdModel.SizeBytes,
            sut.GetModelTransferSize(CohereModelCatalog.Q5ModelId));
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public void RuntimePackages_UseOneVersionPerModelFamily()
    {
        using var temp = new TempDirectory();
        using var sut = new CohereLocalAssetManager(temp.Path);
        var backends = new[] { CrispAsrBackend.Cpu, CrispAsrBackend.Cuda, CrispAsrBackend.Vulkan };

        Assert.NotEqual(CohereLocalAssetManager.CrispAsrVersion, CohereLocalAssetManager.Transcribe2CrispAsrVersion);
        foreach (var backend in backends)
        {
            var legacy = CohereLocalAssetManager.GetRuntimePackage(CohereModelFamily.Transcribe03_2026, backend);
            var current = CohereLocalAssetManager.GetRuntimePackage(CohereModelFamily.Transcribe2, backend);
            Assert.Equal(backend, legacy.Backend);
            Assert.Equal(backend, current.Backend);
            Assert.Equal(legacy.Id, current.Id);
            Assert.Equal("0.8.24", legacy.Version);
            Assert.Equal("0.8.57", current.Version);
            Assert.Equal(
                $"https://github.com/CrispStrobe/CrispASR/releases/download/v{current.Version}/{current.Archive.FileName}",
                current.Archive.DownloadUrl);

            // 03-2026 keeps the folder 1.2.x installed into; Transcribe 2 gets a folder of its own release.
            Assert.Equal(
                Path.Join(temp.Path, "Runtimes", "CrispASR", "0.8.24", legacy.Id),
                sut.GetRuntimeDirectory(legacy));
            Assert.Equal(
                Path.Join(temp.Path, "Runtimes", "CrispASR", CohereLocalAssetManager.Transcribe2CrispAsrVersion, current.Id),
                sut.GetRuntimeDirectory(current));
        }

        Assert.Same(CohereLocalAssetManager.CpuRuntime, CohereLocalAssetManager.GetRuntimePackage(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        Assert.Equal(6, CohereLocalAssetManager.AllRuntimePackages.Distinct().Count());
    }

    [Fact]
    public void Transcribe2RuntimePackages_ArePinnedBySizeAndSha256()
    {
        var expected = new (CrispAsrBackend Backend, string Id, string FileName, long Size, string Sha256)[]
        {
            (
                CrispAsrBackend.Cpu,
                "cpu",
                "crispasr-windows-x86_64-cpu.zip",
                9_898_428,
                "08beddf6eb2fed9e4c099211945e0ddb591c16b8825edee46b664a2b2d04807e"),
            (
                CrispAsrBackend.Cuda,
                "cuda",
                "crispasr-windows-x86_64-cuda.zip",
                838_953_975,
                "4b05f79318c5938f476ff850b4493b21ea30dd1200d9fc4ff2c0a857d004df6a"),
            (
                CrispAsrBackend.Vulkan,
                "vulkan",
                "crispasr-windows-x86_64-vulkan.zip",
                38_090_665,
                "71170db79c9d0e42f1d652a98eabca19198e5eaceb517201437c9d28a38db568")
        };

        foreach (var (backend, id, fileName, size, sha256) in expected)
        {
            Assert.Equal(
                new RuntimePackage(
                    backend,
                    id,
                    "0.8.57",
                    new RemoteArtifact(
                        fileName,
                        $"https://github.com/CrispStrobe/CrispASR/releases/download/v0.8.57/{fileName}",
                        size,
                        sha256)),
                CohereLocalAssetManager.GetRuntimePackage(CohereModelFamily.Transcribe2, backend));
        }
    }

    [WindowsFact]
    public async Task InstalledLegacyRuntimeDoesNotCountForTranscribe2()
    {
        using var temp = new TempDirectory();
        using var http = new HttpClient(new StaticResponseHandler(HttpStatusCode.BadRequest, "Network must not be used"));
        using var assets = new CohereLocalAssetManager(temp.Path, http, maxDownloadAttempts: 1);
        var directory = assets.GetRuntimeDirectory(CohereLocalAssetManager.CpuRuntime);
        Directory.CreateDirectory(directory);
        await File.WriteAllBytesAsync(Path.Join(directory, "crispasr.exe"), [1, 2]);
        await CohereLocalAssetManager.WriteRuntimeFilesAsync(directory, default);
        await File.WriteAllTextAsync(Path.Join(directory, ".typewhisper-runtime.sha256"), CohereLocalAssetManager.CpuRuntime.Archive.Sha256);

        Assert.True(assets.IsRuntimeInstalled(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        Assert.False(assets.IsRuntimeInstalled(CohereModelFamily.Transcribe2, CrispAsrBackend.Cpu));
        Assert.False(assets.CanVerifyRuntimeCache(CohereModelFamily.Transcribe2, CrispAsrBackend.Cpu));
        Assert.Equal(Path.Join(directory, "crispasr.exe"), assets.GetRuntimeExecutablePath(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu));
        Assert.Throws<FileNotFoundException>(() => assets.GetRuntimeExecutablePath(CohereModelFamily.Transcribe2, CrispAsrBackend.Cpu));

        // Installing for 03-2026 again leaves the existing runtime alone.
        await assets.EnsureRuntimeAsync(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu, null, default);
        Assert.Equal(new byte[] { 1, 2 }, await File.ReadAllBytesAsync(Path.Join(directory, "crispasr.exe")));
    }

    [Fact]
    public async Task DownloadsWithoutAPinnedSizeAndSha256AreRefusedBeforeAnyRequest()
    {
        using var temp = new TempDirectory();
        var handler = new RangeDownloadHandler([1, 2, 3]);
        using var http = new HttpClient(handler);
        using var sut = new CohereLocalAssetManager(temp.Path, http, maxDownloadAttempts: 1);
        var destination = Path.Join(temp.Path, "archive.zip");

        foreach (var artifact in new[]
        {
            new RemoteArtifact("archive.zip", "https://github.com/example/archive.zip", 0, new string('a', 64)),
            new RemoteArtifact("archive.zip", "https://github.com/example/archive.zip", 3, "not-a-sha256"),
            new RemoteArtifact("archive.zip", "https://github.com/example/archive.zip", 3, new string('g', 64))
        })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => sut.DownloadVerifiedAsync(artifact, destination, null, default));
        }

        Assert.Equal(0, handler.RequestCount);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task AbandonedTranscribe2RuntimeDownloadsAreDiscardedToo()
    {
        using var temp = new TempDirectory();
        using var assets = new CohereLocalAssetManager(temp.Path);
        var parent = Path.Join(temp.Path, "Runtimes", "CrispASR", CohereLocalAssetManager.Transcribe2CrispAsrVersion);
        var staging = Path.Join(parent, $".vulkan.{Guid.NewGuid():N}.staging");
        Directory.CreateDirectory(staging);
        var archive = Path.Join(parent, "." + CohereLocalAssetManager.Transcribe2CpuRuntime.Archive.FileName + ".download");
        await File.WriteAllBytesAsync(archive, [1]);

        Assert.Contains(archive, assets.PartialDownloadPaths());
        Assert.True(assets.HasPartialDownloads);
        await assets.DiscardPartialDownloadsAsync(default);
        Assert.False(Directory.Exists(staging));
        Assert.False(File.Exists(archive));
        Assert.False(assets.HasPartialDownloads);
    }

    [WindowsFact]
    public void BuildStartInfo_Transcribe2UsesCohereV2CleanModeWithoutVadOrLanguageIdModel()
    {
        var paths = new CohereModelPaths(@"C:\models\cohere-2.gguf", @"C:\models\vad.bin", @"C:\models\lid.gguf", @"C:\models\cache");
        foreach (var modelId in Transcribe2ModelIds)
        {
            var configuration = new CrispAsrServerConfiguration(modelId, @"C:\runtime\crispasr.exe", paths, CrispAsrBackend.Cpu, 4);
            var startInfo = CrispAsrServer.BuildStartInfo(configuration, 43124, "key");
            var arguments = startInfo.Arguments;

            Assert.Equal(CohereModelFamily.Transcribe2, configuration.Family);
            Assert.Contains(" --backend cohere_v2 ", arguments);
            Assert.Contains(" --transcript-mode clean ", arguments);
            Assert.Contains(" --language auto ", arguments);
            Assert.Contains("--model \"%TYPEWHISPER_CRISPASR_MODEL%\"", arguments);
            Assert.Contains("--host 127.0.0.1", arguments);
            Assert.Contains("--port 43124", arguments);
            Assert.Contains("--threads 4", arguments);
            Assert.Contains("--gpu-backend cpu --no-gpu", arguments);
            Assert.DoesNotContain("--vad", arguments);
            Assert.DoesNotContain("--strict-pipeline", arguments);
            Assert.DoesNotContain("--require-vad", arguments);
            Assert.DoesNotContain("--lid-", arguments);
            Assert.False(startInfo.Environment.ContainsKey("TYPEWHISPER_CRISPASR_VAD_MODEL"));
            Assert.False(startInfo.Environment.ContainsKey("TYPEWHISPER_CRISPASR_LID_MODEL"));
            Assert.Equal(paths.ModelPath, startInfo.Environment["TYPEWHISPER_CRISPASR_MODEL"]);
            Assert.Equal("key", startInfo.Environment["CRISPASR_API_KEYS"]);
        }
    }

    [WindowsFact]
    public void BuildStartInfo_03_2026KeepsItsVadAndLanguageIdArguments()
    {
        var paths = new CohereModelPaths(@"C:\models\cohere.gguf", @"C:\models\vad.bin", @"C:\models\lid.gguf", @"C:\models\cache");
        foreach (var model in CohereModelCatalog.All.Where(model => model.Family == CohereModelFamily.Transcribe03_2026))
        {
            var configuration = new CrispAsrServerConfiguration(model.Id, @"C:\runtime\crispasr.exe", paths, CrispAsrBackend.Vulkan, 6);
            var arguments = CrispAsrServer.BuildStartInfo(configuration, 43125, "key").Arguments;

            Assert.Contains(
                " --server --backend cohere --model \"%TYPEWHISPER_CRISPASR_MODEL%\" --host 127.0.0.1 --port 43125"
                + " --language auto --lid-backend ecapa --lid-model \"%TYPEWHISPER_CRISPASR_LID_MODEL%\""
                + " --vad --vad-model \"%TYPEWHISPER_CRISPASR_VAD_MODEL%\" --strict-pipeline --require-vad"
                + " --threads 6 --gpu-backend vulkan\"",
                arguments);
            Assert.DoesNotContain("cohere_v2", arguments);
            Assert.DoesNotContain("--transcript-mode", arguments);
        }
    }

    [Theory]
    [InlineData(null, "auto")]
    [InlineData("de", "de")]
    [InlineData("pt", "pt")]
    public async Task Transcribe2Request_AlwaysNamesTheLanguageAndAsksForWordTimes(string? language, string expectedLanguage)
    {
        using var request = CrispAsrServer.CreateTranscribe2Request(
            "http://127.0.0.1:43126", "secret", CohereModelCatalog.Transcribe2Q5KModelId, [1, 2, 3], language);
        var fields = await ReadFormFieldsAsync(request);

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://127.0.0.1:43126/v1/audio/transcriptions", request.RequestUri!.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal("secret", request.Headers.Authorization?.Parameter);
        Assert.Equal(CohereModelCatalog.Transcribe2Q5KModelId, fields["model"]);
        Assert.Equal("verbose_json", fields["response_format"]);
        Assert.Equal(expectedLanguage, fields["language"]);
        Assert.Equal("word", fields["timestamp_granularities[]"]);
        Assert.Equal("<file>", fields["file"]);
        Assert.False(fields.ContainsKey("prompt"));
    }

    [WindowsTheory]
    [InlineData(CohereModelCatalog.Transcribe2Q5KModelId, true)]
    [InlineData(CohereModelCatalog.Transcribe2NanoQ8ModelId, true)]
    [InlineData(CohereModelCatalog.Q5ModelId, false)]
    public async Task AutomaticLanguageReachesTheServerAsNoLanguageForEveryFamily(string modelId, bool transcribe2)
    {
        var family = transcribe2 ? CohereModelFamily.Transcribe2 : CohereModelFamily.Transcribe03_2026;
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using var sut = new CohereTranscribePlugin(assets, server, resolveBackends: _ => [CrispAsrBackend.Cpu]);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        await sut.DownloadModelAsync(modelId, null, default);
        sut.SelectModel(modelId);

        await sut.TranscribeAsync([1], "auto", false, null, default);
        Assert.Null(server.LastLanguage);
        await sut.TranscribeAsync([1], null, false, null, default);
        Assert.Null(server.LastLanguage);
        await sut.TranscribeAsync([1], "de-DE", false, null, default);
        Assert.Equal("de", server.LastLanguage);
        await Assert.ThrowsAsync<NotSupportedException>(() => sut.TranscribeAsync([1], "ru", false, null, default));

        Assert.Equal(family, server.LastConfiguration!.Family);
        Assert.Equal([(family, CrispAsrBackend.Cpu)], assets.EnsuredFamilyRuntimes);
        Assert.Equal(
            $@"C:\runtime\{CohereLocalAssetManager.GetRuntimeVersion(family)}\crispasr.exe",
            server.LastConfiguration.ExecutablePath);
        Assert.Equal(
            $"CrispASR {CohereLocalAssetManager.GetRuntimeVersion(family)}, local loopback process.",
            sut.AccelerationStatus.Detail);
    }

    [WindowsFact]
    public async Task Saved03_2026SelectionIsKeptAndNeverDownloadsTranscribe2()
    {
        using var temp = new TempDirectory();
        var host = new FakePluginHostServices(temp.Path);
        host.SetSetting("selectedModel", CohereModelCatalog.Q5ModelId);
        var assets = new FakeAssetManager();
        var server = new FakeCrispAsrServer();
        using (var previous = new CohereTranscribePlugin(assets, new FakeCrispAsrServer(), resolveBackends: _ => [CrispAsrBackend.Cpu]))
        {
            await previous.ActivateAsync(host);
            await previous.DownloadModelAsync(CohereModelCatalog.Q5ModelId, null, default);
        }

        using var sut = new CohereTranscribePlugin(assets, server, resolveBackends: _ => [CrispAsrBackend.Cpu]);
        await sut.ActivateAsync(host);

        Assert.Equal(CohereModelCatalog.Q5ModelId, sut.SelectedModelId);
        Assert.Equal(CohereModelCatalog.Q5ModelId, host.GetSetting<string>("selectedModel"));
        Assert.True(sut.IsConfigured);
        Assert.True(sut.IsModelDownloaded(CohereModelCatalog.Q5ModelId));
        Assert.False(sut.IsModelDownloaded(CohereModelCatalog.DefaultModelId));

        var result = await sut.TranscribeAsync([1], "de", false, null, default);

        Assert.Equal("lokal", result.Text);
        Assert.Equal(CohereModelCatalog.Q5ModelId, server.LastConfiguration?.ModelId);
        Assert.Equal(CohereModelFamily.Transcribe03_2026, server.LastConfiguration?.Family);
        Assert.Equal([(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu)], assets.EnsuredFamilyRuntimes);
        Assert.False(assets.IsModelInstalled(CohereModelCatalog.DefaultModelId));
    }

    [WindowsFact]
    public async Task Transcribe2NeedsItsOwnRuntimeEvenWhenThe03_2026RuntimeIsInstalled()
    {
        using var temp = new TempDirectory();
        var assets = new FakeAssetManager();
        using var sut = new CohereTranscribePlugin(assets, new FakeCrispAsrServer(), resolveBackends: _ => [CrispAsrBackend.Cpu]);
        await sut.ActivateAsync(new FakePluginHostServices(temp.Path));
        await sut.DownloadModelAsync(CohereModelCatalog.Q8ModelId, null, default);
        await assets.EnsureModelAsync(CohereModelCatalog.Transcribe2Q5KModelId, null, default);

        Assert.True(sut.IsModelDownloaded(CohereModelCatalog.Q8ModelId));
        Assert.False(sut.IsModelDownloaded(CohereModelCatalog.Transcribe2Q5KModelId));

        await sut.DownloadModelAsync(CohereModelCatalog.Transcribe2Q5KModelId, null, default);

        Assert.True(sut.IsModelDownloaded(CohereModelCatalog.Transcribe2Q5KModelId));
        Assert.Equal(
            [(CohereModelFamily.Transcribe03_2026, CrispAsrBackend.Cpu), (CohereModelFamily.Transcribe2, CrispAsrBackend.Cpu)],
            assets.EnsuredFamilyRuntimes);
    }

    [Fact]
    public void Transcribe2Response_ReadsWordTimesFromSegmentsAndReportsNoLanguageForAuto()
    {
        const string json = """
            {
              "text": " Hallo Welt, wie geht's? ",
              "language": "auto",
              "duration": 3.5,
              "segments": [
                {
                  "text": "Hallo Welt,", "start": 0.0, "end": 1.4,
                  "words": [
                    { "word": " Hallo", "start": 0.12, "end": 0.48 },
                    { "word": "Welt,", "start": 0.52, "end": 1.4 }
                  ]
                },
                {
                  "text": "wie geht's?", "start": 1.6, "end": 3.1,
                  "words": [
                    { "word": "wie", "start": "1.6", "end": "1.9" },
                    { "word": "geht's?", "start": 2.0, "end": 3.1 }
                  ]
                }
              ]
            }
            """;

        var result = CrispAsrServer.ParseTranscribe2Response(json);

        Assert.Equal("Hallo Welt, wie geht's?", result.Text);
        Assert.Null(result.DetectedLanguage);
        Assert.Equal(3.5, result.DurationSeconds);
        Assert.Equal(2, result.Segments.Count);
        Assert.Equal(
            [
                new VocabularyTokenTiming("Hallo", 0.12, 0.48),
                new VocabularyTokenTiming("Welt,", 0.52, 1.4),
                new VocabularyTokenTiming("wie", 1.6, 1.9),
                new VocabularyTokenTiming("geht's?", 2.0, 3.1)
            ],
            result.TokenTimings);
    }

    [Theory]
    [InlineData("\"de\"", "de")]
    [InlineData("\"AUTO\"", null)]
    [InlineData("\"\"", null)]
    [InlineData("null", null)]
    public void Transcribe2Response_KeepsAnExplicitLanguage(string languageJson, string? expected)
    {
        var result = CrispAsrServer.ParseTranscribe2Response(
            "{\"text\":\"Hallo\",\"language\":" + languageJson + ",\"duration\":1,\"segments\":[]}");

        Assert.Equal(expected, result.DetectedLanguage);
        Assert.Empty(result.TokenTimings);
    }

    [Fact]
    public void Transcribe2Response_SkipsMalformedWordsAndKeepsTheText()
    {
        const string json = """
            {
              "text": "eins zwei drei",
              "segments": [
                {
                  "text": "eins zwei drei", "start": 0, "end": 3,
                  "words": [
                    { "word": "eins", "start": 0.1, "end": 0.5 },
                    { "word": "zwei", "start": 0.6 },
                    { "word": "   ", "start": 0.7, "end": 0.8 },
                    { "word": 3, "start": 0.9, "end": 1.0 },
                    { "word": "rückwärts", "start": 2.0, "end": 1.0 },
                    { "word": "negativ", "start": -1, "end": 1.0 },
                    { "word": "text", "start": "bald", "end": 1.0 },
                    "drei",
                    { "word": "drei", "start": 2.1, "end": 2.9 }
                  ]
                },
                { "text": "ohne Wörter", "start": 3, "end": 4, "words": "keine" }
              ]
            }
            """;

        var result = CrispAsrServer.ParseTranscribe2Response(json);

        Assert.Equal("eins zwei drei", result.Text);
        Assert.Equal(
            [new VocabularyTokenTiming("eins", 0.1, 0.5), new VocabularyTokenTiming("drei", 2.1, 2.9)],
            result.TokenTimings);
    }

    [Fact]
    public void Transcribe2Response_AcceptsTopLevelWordsAndAnswersWithoutWords()
    {
        var topLevel = CrispAsrServer.ParseTranscribe2Response(
            "{\"text\":\"Hallo\",\"segments\":[{\"text\":\"Hallo\",\"start\":0,\"end\":1}],"
            + "\"words\":[{\"word\":\"Hallo\",\"start\":0.1,\"end\":0.9}]}");
        var plain = CrispAsrServer.ParseTranscribe2Response("{\"text\":\"Hallo\"}");

        Assert.Equal([new VocabularyTokenTiming("Hallo", 0.1, 0.9)], topLevel.TokenTimings);
        Assert.Equal("Hallo", plain.Text);
        Assert.Empty(plain.TokenTimings);
        Assert.Empty(plain.Segments);
    }

    private static async Task<Dictionary<string, string>> ReadFormFieldsAsync(HttpRequestMessage request)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (MultipartFormDataContent)request.Content!)
        {
            var disposition = part.Headers.ContentDisposition!;
            var name = disposition.Name!.Trim('"');
            fields[name] = disposition.FileName is null ? await part.ReadAsStringAsync() : "<file>";
        }

        return fields;
    }
}
