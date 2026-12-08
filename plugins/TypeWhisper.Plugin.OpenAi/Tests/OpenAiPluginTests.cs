using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using TypeWhisper.Core.Audio;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSystem.Tests;

public partial class OpenAiPluginTests
{
    [Fact]
    public void PluginVersionAndManifest_TargetTypeWhisper10AndAdvertiseTts()
    {
        var manifestPath = Path.Combine(AppContext.BaseDirectory, "manifest.json");
        var manifestJson = File.ReadAllText(manifestPath);
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            manifestJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        using var manifestDocument = JsonDocument.Parse(manifestJson);

        var sut = CreateOfflinePlugin();

        Assert.NotNull(manifest);
        Assert.Equal(manifest.Version, sut.PluginVersion);
        Assert.Equal("1.3.0", manifest.MinHostVersion);
        Assert.Contains("text-to-speech", manifest.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("API key", manifest.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["transcription", "llm", "tts"], manifest.Categories);
        Assert.True(manifestDocument.RootElement.GetProperty("requiresApiKey").GetBoolean());
    }

    [Fact]
    public async Task ActivateAsync_DefaultsToGPT55AndGPTTranscribe()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";

        var sut = CreateOfflinePlugin();
        await sut.ActivateAsync(host);

        Assert.IsAssignableFrom<ITtsProviderPlugin>(sut);
        Assert.Equal("gpt-5.5", sut.SupportedModels.First().Id);
        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        Assert.Equal("gpt-transcribe", sut.TranscriptionModels.First().Id);
        Assert.True(sut.SupportsDictionaryTerms);
        Assert.Equal(new DictionaryTermsBudget(MaxTotalChars: 600), sut.DictionaryTermsBudget);
        Assert.Contains(sut.TranscriptionModels, model => model.Id == OpenAiRealtimeStreamingSession.LiveModelId);
        Assert.Contains(sut.TranscriptionModels, model => model.Id == OpenAiRealtimeStreamingSession.LegacyModelId);

        sut.SelectModel(OpenAiRealtimeStreamingSession.LiveModelId);

        Assert.True(sut.SupportsStreaming);
        Assert.True(sut.SupportsDictionaryTerms);
        Assert.False(sut.SupportsTranslation);
    }

    [Fact]
    public async Task ActivateAsync_PreservesPersistedLegacyTranscriptionModel()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting("selectedModel", "whisper-1");

        var sut = CreateOfflinePlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.True(sut.SupportsTranslation);
    }

    [Fact]
    public async Task BuiltInFallbacks_LeaveOutShutDownModels()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting("selectedModel", "whisper-1");

        var before = CreateOfflinePlugin(new TestClock(new(2027, 2, 25, 23, 59, 0, TimeSpan.Zero)));
        await before.ActivateAsync(host);
        var after = CreateOfflinePlugin(new TestClock(new(2027, 2, 26, 0, 0, 0, TimeSpan.Zero)));
        await after.ActivateAsync(host);

        string[] retired = ["whisper-1", "gpt-4o-transcribe", "gpt-4o-mini-transcribe"];
        Assert.All(retired, id => Assert.Contains(before.TranscriptionModels, model => model.Id == id));
        Assert.Equal("whisper-1", before.SelectedModelId);
        Assert.All(retired, id => Assert.DoesNotContain(after.TranscriptionModels, model => model.Id == id));
        Assert.Equal("gpt-transcribe", after.SelectedModelId);
        Assert.Equal("whisper-1", host.GetSetting<string>("selectedModel"));
        Assert.DoesNotContain(after.SupportedModels, model => model.Id is "gpt-4.1-nano" or "o4-mini");
        Assert.Equal("gpt-5.5", after.SupportedModels.First().Id);
    }

    [Fact]
    public async Task RunningPluginDropsBuiltInModelsWhenTheShutdownDatePasses()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting("selectedModel", "whisper-1");
        var clock = new MovingClock(new(2027, 2, 25, 23, 59, 0, TimeSpan.Zero));

        var sut = CreateOfflinePlugin(clock);
        await sut.ActivateAsync(host);
        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.True(sut.SupportsTranslation);

        clock.Now = new(2027, 2, 26, 0, 1, 0, TimeSpan.Zero);

        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
        Assert.False(sut.SupportsTranslation);
        Assert.DoesNotContain(sut.TranscriptionModels, model => model.Id == "whisper-1");
        Assert.Equal("whisper-1", host.GetSetting<string>("selectedModel"));
    }

    private sealed class MovingClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task FetchedCatalogKeepsListedModelsAfterTheirShutdownDate()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting("fetchedTranscriptionModels", new List<OpenAiFetchedModel> { new("whisper-1", "openai"), new("gpt-transcribe", "openai") });

        var sut = CreateOfflinePlugin(new TestClock(new(2027, 3, 1, 0, 0, 0, TimeSpan.Zero)));
        await sut.ActivateAsync(host);

        Assert.Contains(sut.TranscriptionModels, model => model.Id == "whisper-1");
    }

    [Fact]
    public async Task ActivateAsync_InvalidTranscriptionModelFallsBackToGPTTranscribe()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting("selectedModel", "retired-model");

        var sut = CreateOfflinePlugin();
        await sut.ActivateAsync(host);

        Assert.Equal("gpt-transcribe", sut.SelectedModelId);
    }

    [Fact]
    public async Task ActivateAsync_UsesCachedAvailableTranscriptionModelsAndPreservesSelection()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting(
            "fetchedTranscriptionModels",
            new List<OpenAiFetchedModel>
            {
                new("gpt-live-transcribe-2026-07-28", "openai"),
                new("whisper-1", "openai"),
            });
        host.SetSetting("selectedModel", "gpt-live-transcribe-2026-07-28");

        var sut = CreateOfflinePlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(
            ["whisper-1", "gpt-live-transcribe-2026-07-28"],
            sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.Equal("gpt-live-transcribe-2026-07-28", sut.SelectedModelId);
        Assert.True(sut.SupportsStreaming);
        Assert.True(sut.SupportsDictionaryTerms);
    }

    [Fact]
    public async Task ActivateAsync_UsesCachedAccountSpecificChatGptModels()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting(
            "fetchedChatGPTModels",
            new List<OpenAiChatGptModel>
            {
                new("gpt-5.6-sol", "GPT-5.6-Sol", "list", 1, ["plus"]),
                new("gpt-5.5", "GPT-5.5", "list", 7, ["plus"]),
            });
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        var sut = CreateOfflinePlugin();
        await sut.ActivateAsync(host);

        Assert.Equal(
            ["gpt-5.6-sol", "gpt-5.5"],
            sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal("gpt-5.6-sol", sut.SelectedLlmModelId);
    }

    [Fact]
    public async Task LocalSelectionChanges_PersistWithoutRebuildingCapabilities()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        var sut = CreateOfflinePlugin();
        await sut.ActivateAsync(host);

        sut.SelectVoice("coral");
        sut.SelectLlmModel("gpt-4o");

        Assert.Equal("coral", host.GetSetting<string>("selectedVoice"));
        Assert.Equal("gpt-4o", host.GetSetting<OpenAiPlugin.LlmSelectionSnapshot>("llmSelection")?.ModelId);
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public void UsesResponsesApi_OnlyForGPT5AndGPT6Models()
    {
        Assert.True(OpenAiPlugin.UsesResponsesApi("gpt-5.5"));
        Assert.True(OpenAiPlugin.UsesResponsesApi("gpt-5.4-mini"));
        Assert.True(OpenAiPlugin.UsesResponsesApi("gpt-6-luna"));
        Assert.True(OpenAiPlugin.UsesResponsesApi("GPT-6.1-Terra"));
        Assert.True(OpenAiPlugin.UsesResponsesApi("gpt-6.2-sol"));
        Assert.False(OpenAiPlugin.UsesResponsesApi("gpt-60"));
        Assert.False(OpenAiPlugin.UsesResponsesApi("gpt-4o"));
    }

    [Theory]
    [InlineData("gpt-6-luna", "max_completion_tokens")]
    [InlineData("gpt-6.1-terra", "max_completion_tokens")]
    [InlineData("gpt-5.5", "max_completion_tokens")]
    [InlineData("o4-mini", "max_completion_tokens")]
    [InlineData("gpt-7-nova", "max_completion_tokens")]
    [InlineData("gpt-4o", "max_tokens")]
    [InlineData("gpt-4.1-mini", "max_tokens")]
    [InlineData("gpt-3.5-turbo", "max_tokens")]
    [InlineData("chatgpt-4o-latest", "max_tokens")]
    [InlineData("ft:gpt-4o-mini-2024-07-18:acme::abc123", "max_tokens")]
    public void OutputTokenParameter_KeepsMaxTokensOnlyForLegacyChatModels(string model, string expected) =>
        Assert.Equal(expected, OpenAiPlugin.OutputTokenParameter(model));

    [Fact]
    public void ResponsesRequestBody_UsesStoreFalseAndReasoning()
    {
        var body = OpenAiResponsesClient.CreateRequestBody(
            model: "gpt-5.5",
            systemPrompt: "Fix grammar",
            userText: "hello world",
            reasoningEffort: "medium");

        Assert.Equal("gpt-5.5", body["model"].GetString());
        Assert.False(body["store"].GetBoolean());
        Assert.Equal("Fix grammar", body["instructions"].GetString());
        Assert.Equal("medium", body["reasoning"].GetProperty("effort").GetString());
        Assert.Equal("user", body["input"][0].GetProperty("role").GetString());
        Assert.Equal(
            LlmOutputTokenBudget.CalculateWithReasoningReserve("Fix grammar", "hello world"),
            body["max_output_tokens"].GetInt32());
    }

    [Fact]
    public void ResponsesParser_ExtractsOutputTextFromOutputArray()
    {
        var json = """
        {
          "id": "resp_123",
          "output": [
            {
              "type": "message",
              "content": [
                { "type": "output_text", "text": "Cleaned transcript" }
              ]
            }
          ]
        }
        """;

        Assert.Equal("Cleaned transcript", OpenAiResponsesClient.ParseResponse(json));
    }

    [Fact]
    public void ResponsesParser_RejectsIncompleteTokenLimitedOutput()
    {
        var json = """
        {
          "id": "resp_123",
          "status": "incomplete",
          "incomplete_details": { "reason": "max_output_tokens" },
          "output_text": "Partial workflow result"
        }
        """;

        var error = Assert.Throws<PluginRequestException>(() => OpenAiResponsesClient.ParseResponse(json));

        Assert.Equal(PluginRequestFailureKind.OutputTruncated, error.FailureKind);
    }

    [Fact]
    public void ResponsesParser_ClassifiesNonTokenIncompleteOutputSeparately()
    {
        var json = """
        {
          "id": "resp_123",
          "status": "incomplete",
          "incomplete_details": { "reason": "content_filter" },
          "output_text": "Partial workflow result"
        }
        """;

        var error = Assert.Throws<PluginRequestException>(() => OpenAiResponsesClient.ParseResponse(json));

        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, error.FailureKind);
    }

    [Fact]
    public void RealtimeUri_UsesGAEndpointWithoutBetaHeader()
    {
        var headers = OpenAiRealtimeStreamingSession.CreateRealtimeHeaders("sk-test");
        var uri = OpenAiRealtimeStreamingSession.BuildRealtimeUri();

        Assert.Equal("wss://api.openai.com/v1/realtime?intent=transcription", uri.AbsoluteUri);
        Assert.Equal("Bearer sk-test", headers["Authorization"]);
        Assert.DoesNotContain(
            headers.Keys,
            header => header.Equals("OpenAI-Beta", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RealtimeLegacySessionUpdatePayload_PreservesSingularLanguageShape()
    {
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LegacyModelId,
            ["de", "en"],
            "TypeWhisper, OpenAI");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var session = root.GetProperty("session");
        var input = session.GetProperty("audio").GetProperty("input");
        var transcription = input.GetProperty("transcription");

        Assert.Equal("session.update", root.GetProperty("type").GetString());
        Assert.Equal("transcription", session.GetProperty("type").GetString());
        Assert.Equal("audio/pcm", input.GetProperty("format").GetProperty("type").GetString());
        Assert.Equal(24000, input.GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal(OpenAiRealtimeStreamingSession.LegacyModelId, transcription.GetProperty("model").GetString());
        Assert.Equal("de", transcription.GetProperty("language").GetString());
        Assert.False(transcription.TryGetProperty("languages", out _));
        Assert.False(transcription.TryGetProperty("prompt", out _));
        Assert.False(transcription.TryGetProperty("delay", out _));
        Assert.Equal(JsonValueKind.Null, input.GetProperty("turn_detection").ValueKind);
    }

    [Fact]
    public void RealtimeLiveSessionUpdatePayload_UsesLanguagesAndLowDelay()
    {
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            OpenAiRealtimeStreamingSession.LiveModelId,
            ["de", "en"],
            prompt: null);

        using var doc = JsonDocument.Parse(json);
        var transcription = doc.RootElement
            .GetProperty("session")
            .GetProperty("audio")
            .GetProperty("input")
            .GetProperty("transcription");

        Assert.Equal(OpenAiRealtimeStreamingSession.LiveModelId, transcription.GetProperty("model").GetString());
        Assert.Equal(["de", "en"], transcription.GetProperty("languages")
            .EnumerateArray()
            .Select(language => language.GetString()!)
            .ToArray());
        Assert.Equal(OpenAiRealtimeStreamingSession.LiveDelay, transcription.GetProperty("delay").GetString());
        Assert.False(transcription.TryGetProperty("language", out _));
        Assert.False(transcription.TryGetProperty("prompt", out _));
    }

    [Fact]
    public void RealtimeLiveSnapshotSessionUpdatePayload_UsesLiveModelShape()
    {
        const string snapshotModel = "gpt-live-transcribe-2026-07-28";
        var json = OpenAiRealtimeStreamingSession.CreateSessionUpdatePayload(
            snapshotModel,
            ["de", "en"],
            prompt: null);

        using var doc = JsonDocument.Parse(json);
        var transcription = doc.RootElement
            .GetProperty("session")
            .GetProperty("audio")
            .GetProperty("input")
            .GetProperty("transcription");

        Assert.Equal(snapshotModel, transcription.GetProperty("model").GetString());
        Assert.Equal(["de", "en"], transcription.GetProperty("languages")
            .EnumerateArray()
            .Select(language => language.GetString()!)
            .ToArray());
        Assert.Equal(OpenAiRealtimeStreamingSession.LiveDelay, transcription.GetProperty("delay").GetString());
        Assert.False(transcription.TryGetProperty("language", out _));
    }

    [Fact]
    public async Task GPTTranscribeRequest_UsesOrderedPluralLanguagesAndDictionaryPrompt()
    {
        var fields = new List<(string Name, string Value)>();
        var handler = new CapturingHandler(async (request, _) =>
        {
            Assert.Equal("https://api.openai.com/v1/audio/transcriptions", request.RequestUri?.ToString());
            Assert.Equal("Bearer sk-test", request.Headers.Authorization?.ToString());

            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? "";
                fields.Add((name, await part.ReadAsStringAsync()));
            }

            return JsonResponse("""
            {
              "text": "  Hallo world  ",
              "languages": [{ "code": "de" }],
              "duration": 2.5
            }
            """);
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeWithLanguageHintsAsync(
            [0, 1, 2, 3],
            [" de ", "auto", "en", "DE"],
            translate: false,
            "TypeWhisper, OpenAI",
            CancellationToken.None);

        Assert.Equal("Hallo world", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(2.5, result.DurationSeconds);
        Assert.Equal("gpt-transcribe", fields.Single(field => field.Name == "model").Value);
        Assert.DoesNotContain(fields, field => field.Name == "response_format");
        Assert.Equal(
            ["de", "en"],
            fields.Where(field => field.Name == "languages[]").Select(field => field.Value).ToArray());
        Assert.DoesNotContain(fields, field => field.Name == "language");
        Assert.Equal(["TypeWhisper", "OpenAI"], fields.Where(field => field.Name == "keywords[]").Select(field => field.Value));
        Assert.DoesNotContain(fields, field => field.Name == "prompt");
    }

    [Fact]
    public async Task DiscoveredGPTTranscribeSnapshot_UsesPluralRequestShape()
    {
        const string snapshotModel = "gpt-transcribe-2026-07-28";
        var fields = new List<(string Name, string Value)>();
        var handler = new CapturingHandler(async (request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return JsonResponse($$"""
                {
                  "data": [
                    { "id": "{{snapshotModel}}", "owned_by": "openai" }
                  ]
                }
                """);
            }

            var multipart = Assert.IsType<MultipartFormDataContent>(request.Content);
            foreach (var part in multipart)
            {
                var name = part.Headers.ContentDisposition?.Name?.Trim('"') ?? "";
                fields.Add((name, await part.ReadAsStringAsync()));
            }

            return JsonResponse("""{"text":"Hallo","languages":[{"code":"de"}]}""");
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        await sut.RefreshAvailableLlmModelsAsync();
        var result = await sut.TranscribeWithLanguageHintsAsync(
            [0, 1, 2, 3],
            ["de", "en"],
            translate: false,
            prompt: "TypeWhisper",
            CancellationToken.None);

        Assert.Equal([snapshotModel], sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.Equal(snapshotModel, sut.SelectedModelId);
        Assert.Equal("Hallo", result.Text);
        Assert.Equal(snapshotModel, fields.Single(field => field.Name == "model").Value);
        Assert.Equal(
            ["de", "en"],
            fields.Where(field => field.Name == "languages[]").Select(field => field.Value).ToArray());
        Assert.DoesNotContain(fields, field => field.Name == "language");
    }

    [Fact]
    public void GPTTranscribeResponseParser_AcceptsNewAndLegacyLanguageShapes()
    {
        var current = OpenAiTranscriptionClient.ParseTranscriptionResponse(
            """{"text":"Bonjour","languages":[{"code":"fr"}]}""");
        var legacy = OpenAiTranscriptionClient.ParseTranscriptionResponse(
            """{"text":"Hello","language":"en"}""");

        Assert.Equal("fr", current.DetectedLanguage);
        Assert.Equal("en", legacy.DetectedLanguage);
    }

    [Fact]
    public void CreateCompressedUpload_UsesWindowsEncoderOrReportsUnsupportedPlatform()
    {
        var samples = Enumerable.Range(0, 32_000)
            .Select(index => (float)(Math.Sin(index * 2.0 * Math.PI * 440 / 16_000) * 0.25))
            .ToArray();
        var wavAudio = WavEncoder.Encode(samples);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => OpenAiPlugin.CreateCompressedUpload(wavAudio));
            return;
        }

        var upload = OpenAiPlugin.CreateCompressedUpload(wavAudio);

        Assert.Equal("audio.m4a", upload.FileName);
        Assert.Equal("audio/mp4", upload.ContentType);
        Assert.True(upload.Data.AsSpan().IndexOf("ftyp"u8) >= 0);
        Assert.True(upload.Data.Length < wavAudio.Length);
    }

    [Fact]
    public async Task GPTTranscribe_UsesCompressedUploadAndPreservesContextFields()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((request, body) =>
        {
            Assert.Equal("https://api.openai.com/v1/audio/transcriptions", request.RequestUri?.ToString());
            capturedBody = body;
            Assert.NotNull(body);
            AssertMultipartToken(body, "filename", "audio.m4a");
            Assert.Contains("Content-Type: audio/mp4", body);
            AssertMultipartToken(body, "name", "model");
            Assert.Contains("gpt-transcribe", body);
            AssertMultipartToken(body, "name", "languages[]");
            Assert.Contains("de", body);
            AssertMultipartToken(body, "name", "keywords[]");
            Assert.Contains("TypeWhisper", body);
            return Task.FromResult(JsonResponse("""{"text":"compressed ok"}"""));
        });
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(
            httpClient,
            _ => new FakeTtsPlaybackSession(),
            _ => new OpenAiTranscriptionUpload([1, 2, 3], "audio.m4a", "audio/mp4"));
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeWithLanguageHintsAsync(
            [4, 5, 6],
            ["de"],
            translate: false,
            prompt: "TypeWhisper",
            CancellationToken.None);

        Assert.NotNull(capturedBody);
        Assert.Equal("compressed ok", result.Text);
    }

    [Fact]
    public async Task GPTTranscribe_EncoderFailureFallsBackToWavUpload()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"text":"wav ok"}"""));
        });
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(
            httpClient,
            _ => new FakeTtsPlaybackSession(),
            _ => throw new COMException("AAC encoder unavailable"));
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(
            [4, 5, 6],
            "de",
            translate: false,
            prompt: null,
            CancellationToken.None);

        Assert.NotNull(capturedBody);
        AssertMultipartToken(capturedBody, "filename", "audio.wav");
        Assert.Contains("Content-Type: audio/wav", capturedBody);
        Assert.Equal("wav ok", result.Text);
    }

    [Theory]
    [InlineData(415, "Unsupported audio format")]
    [InlineData(500, "ffprobe failed for private-provider-detail")]
    public async Task GPTTranscribe_FormatRejectionRetriesWithWavAndPreservesFields(int status, string message)
    {
        var bodies = new List<string>();
        var handler = new CapturingHandler((_, body) =>
        {
            bodies.Add(body ?? "");
            if (bodies.Count == 1)
            {
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { error = new { message } }),
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(JsonResponse("""{"text":"fallback ok","language":"de"}"""));
        });
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(
            httpClient,
            _ => new FakeTtsPlaybackSession(),
            _ => new OpenAiTranscriptionUpload([1, 2, 3], "audio.m4a", "audio/mp4"));
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeWithLanguageHintsAsync(
            [4, 5, 6],
            ["de", "en"],
            translate: false,
            prompt: "TypeWhisper",
            CancellationToken.None);

        Assert.Equal("fallback ok", result.Text);
        Assert.Equal(2, bodies.Count);
        AssertMultipartToken(bodies[0], "filename", "audio.m4a");
        Assert.Contains("Content-Type: audio/mp4", bodies[0]);
        AssertMultipartToken(bodies[1], "filename", "audio.wav");
        Assert.Contains("Content-Type: audio/wav", bodies[1]);
        foreach (var body in bodies)
        {
            Assert.Contains("gpt-transcribe", body);
            Assert.Contains("languages[]", body);
            Assert.Contains("de", body);
            Assert.Contains("en", body);
            Assert.Contains("TypeWhisper", body);
        }
    }

    [Fact]
    public async Task WhisperTranslation_OmitsSourceLanguageAndPreservesPrompt()
    {
        string? body = null;
        var handler = new CapturingHandler((request, content) =>
        {
            Assert.Equal("/v1/audio/translations", request.RequestUri!.AbsolutePath);
            body = content;
            return Task.FromResult(JsonResponse("""{"text":"Tomorrow we discuss the changes.","language":"english"}"""));
        });
        using var client = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting("selectedModel", "whisper-1");
        var sut = new OpenAiPlugin(client, _ => new FakeTtsPlaybackSession(),
            _ => new OpenAiTranscriptionUpload([1, 2, 3], "audio.m4a", "audio/mp4"), clock: BeforeTranscriptionShutdown);
        await sut.ActivateAsync(host);
        var result = await sut.TranscribeAsync([4, 5, 6], "de", true, "Meeting planning", default);
        Assert.Equal("Tomorrow we discuss the changes.", result.Text);
        Assert.NotNull(body);
        Assert.DoesNotContain("name=language", body);
        Assert.DoesNotContain("name=\"language\"", body);
        Assert.Contains("Meeting planning", body);
        AssertMultipartToken(body, "filename", "audio.m4a");
    }

    [Theory]
    [InlineData("o1")]
    [InlineData("o3")]
    [InlineData("o1-2024-12-17")]
    [InlineData("o3-mini")]
    public void ModelDiscovery_IncludesReasoningModelsWithAndWithoutSuffix(string model) => Assert.True(OpenAiPlugin.IsChatModel(model));

    [Theory]
    [InlineData("o10")]
    [InlineData("o30")]
    [InlineData("gpt-live-1")]
    [InlineData("gpt-3.5-turbo-instruct")]
    [InlineData("gpt-3.5-turbo-instruct-0914")]
    public void ModelDiscovery_ExcludesNonChatEndpoints(string model) => Assert.False(OpenAiPlugin.IsChatModel(model));

    [Fact]
    public async Task WhisperTranscribe_UsesCompressedUpload()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"text":"legacy ok"}"""));
        });
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        host.SetSetting("selectedModel", "whisper-1");
        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(
            httpClient,
            _ => new FakeTtsPlaybackSession(),
            _ => new OpenAiTranscriptionUpload([1, 2, 3], "audio.m4a", "audio/mp4"),
            clock: BeforeTranscriptionShutdown);
        await sut.ActivateAsync(host);

        var result = await sut.TranscribeAsync(
            [4, 5, 6],
            "de",
            translate: false,
            prompt: "TypeWhisper",
            CancellationToken.None);

        Assert.NotNull(capturedBody);
        AssertMultipartToken(capturedBody, "filename", "audio.m4a");
        Assert.Contains("Content-Type: audio/mp4", capturedBody);
        Assert.Contains("verbose_json", capturedBody);
        Assert.Equal("legacy ok", result.Text);
    }

    [Fact]
    public async Task GPTTranscribe_RejectsTranslationBeforeSendingRequest()
    {
        var requests = 0;
        var handler = new CapturingHandler((_, _) =>
        {
            requests++;
            return Task.FromResult(JsonResponse("{}"));
        });
        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-test";
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync(
                [0, 1, 2, 3],
                "de",
                translate: true,
                prompt: null,
                CancellationToken.None));

        Assert.Contains("does not support translation", exception.Message);
        Assert.Equal(0, requests);
    }

    [Fact]
    public void RealtimeAudioPayload_Resamples16kPcmTo24kPcm()
    {
        var oneSecond16kPcm = new byte[16_000 * sizeof(short)];

        var payload = OpenAiRealtimeStreamingSession.CreateAudioAppendPayload(oneSecond16kPcm);

        using var doc = JsonDocument.Parse(payload);
        var bytes = Convert.FromBase64String(doc.RootElement.GetProperty("audio").GetString()!);
        Assert.Equal("input_audio_buffer.append", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(24_000 * sizeof(short), bytes.Length);
    }

    [Fact]
    public void RealtimeTranscriptCollector_PublishesDeltaAndCompletedText()
    {
        var collector = new OpenAiRealtimeTranscriptCollector();

        var delta = collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.delta","item_id":"item_1","delta":"Hello"}""",
            out var deltaEvent);
        var completed = collector.ApplyEvent(
            """{"type":"conversation.item.input_audio_transcription.completed","item_id":"item_1","transcript":"Hello world"}""",
            out var completedEvent);

        Assert.True(delta);
        Assert.Equal(new StreamingTranscriptEvent("Hello", false), deltaEvent);
        Assert.True(completed);
        Assert.Equal(new StreamingTranscriptEvent("Hello world", true), completedEvent);
        Assert.Equal("Hello world", collector.CurrentText);
    }

    [Fact]
    public void TtsConfiguration_UsesRealtimeMiniPcmAndDefaultVoice()
    {
        Assert.Equal("gpt-realtime-2.1-mini", OpenAiTtsConfiguration.ModelId);
        Assert.Equal("wss://api.openai.com/v1/realtime?model=gpt-realtime-2.1-mini", OpenAiTtsConfiguration.RealtimeUri.ToString());
        Assert.Equal("marin", OpenAiTtsConfiguration.DefaultVoiceId);
        Assert.Equal(10, OpenAiTtsConfiguration.AvailableVoices.Count);
        Assert.Contains(OpenAiTtsConfiguration.AvailableVoices, voice => voice.Id == "cedar");
        Assert.DoesNotContain(OpenAiTtsConfiguration.AvailableVoices, voice => OpenAiTtsConfiguration.RetiredVoices.ContainsKey(voice.Id));

        using var session = JsonDocument.Parse(OpenAiTtsConfiguration.CreateSessionUpdatePayload(voice: null, instructions: "Speak calmly."));
        var settings = session.RootElement.GetProperty("session");
        Assert.Equal("session.update", session.RootElement.GetProperty("type").GetString());
        Assert.Equal("realtime", settings.GetProperty("type").GetString());
        Assert.Equal("audio", settings.GetProperty("output_modalities")[0].GetString());
        var instructions = settings.GetProperty("instructions").GetString()!;
        Assert.StartsWith(OpenAiTtsConfiguration.ReadAloudInstructions, instructions);
        Assert.EndsWith("Speak calmly.", instructions);
        var output = settings.GetProperty("audio").GetProperty("output");
        Assert.Equal("marin", output.GetProperty("voice").GetString());
        Assert.Equal("audio/pcm", output.GetProperty("format").GetProperty("type").GetString());
        Assert.Equal(24_000, output.GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("audio").GetProperty("input").GetProperty("turn_detection").ValueKind);

        using var withoutStyle = JsonDocument.Parse(OpenAiTtsConfiguration.CreateSessionUpdatePayload("cedar", "  "));
        Assert.Equal(OpenAiTtsConfiguration.ReadAloudInstructions, withoutStyle.RootElement.GetProperty("session").GetProperty("instructions").GetString());

        using var item = JsonDocument.Parse(OpenAiTtsConfiguration.CreateTextItemPayload("Hallo Welt"));
        var content = item.RootElement.GetProperty("item").GetProperty("content")[0];
        Assert.Equal("user", item.RootElement.GetProperty("item").GetProperty("role").GetString());
        Assert.Equal("input_text", content.GetProperty("type").GetString());
        Assert.Equal("Hallo Welt", content.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData("gpt-5.5")]
    [InlineData("gpt-6-astra")]
    [InlineData("gpt-6-astra-2026-09-10")]
    [InlineData("gpt-6-luna")]
    [InlineData("gpt-6-sol")]
    [InlineData("gpt-6.1-sol")]
    [InlineData("gpt-6.1-terra")]
    [InlineData("gpt-6.2-astra")]
    public async Task ProcessAsync_UsesResponsesApiForModernReasoningModels(string model)
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new CapturingHandler(async (request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            await Task.Yield();
            return JsonResponse("""{"output_text":"Cleaned transcript"}""");
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-live";
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("Fix grammar", "hello world", model, CancellationToken.None);

        Assert.Equal("Cleaned transcript", result);
        Assert.Equal(HttpMethod.Post, capturedRequest?.Method);
        Assert.Equal("https://api.openai.com/v1/responses", capturedRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer", capturedRequest?.Headers.Authorization?.Scheme);
        Assert.Equal("sk-live", capturedRequest?.Headers.Authorization?.Parameter);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.False(doc.RootElement.GetProperty("store").GetBoolean());
        Assert.Equal("medium", doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Theory]
    [InlineData("gpt-6-luna", "none", "none")]
    [InlineData("gpt-6-luna", "max", "max")]
    [InlineData("gpt-6-sol", "none", "none")]
    [InlineData("gpt-6.1-terra", "none", "none")]
    [InlineData("gpt-6-astra", "none", "medium")]
    [InlineData("gpt-6-astra", "max", "max")]
    [InlineData("gpt-6.1-sol", "none", "medium")]
    [InlineData("gpt-6.2-astra", "none", "medium")]
    [InlineData("gpt-6.2-sol", "max", "max")]
    [InlineData("gpt-6.2-sol-healthcare", "none", "medium")]
    [InlineData("gpt-6-luna", "minimal", "none")]
    public async Task ProcessAsync_SendsTheSavedReasoningEffortOnlyWhenTheGpt6ModelAcceptsIt(
        string model, string savedEffort, string expectedEffort)
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"output_text":"Hello, how are you?"}"""));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-live";
        host.SetSetting("reasoningEffort", savedEffort);
        host.SetSetting("llmTemperatureMode", "custom");
        host.SetSetting("llmTemperatureValue", 0.7);
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("Return only corrected text.", "hello how are you", model, CancellationToken.None);

        Assert.Equal("Hello, how are you?", result);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(expectedEffort, doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
        Assert.Equal(
            LlmOutputTokenBudget.CalculateWithReasoningReserve("Return only corrected text.", "hello how are you"),
            doc.RootElement.GetProperty("max_output_tokens").GetInt32());
    }

    [Fact]
    public async Task ProcessAsync_SendsMaxCompletionTokensToChatModelsOfAnUnknownFamily()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""
            {
              "choices": [
                { "message": { "content": "Hello, how are you?" } }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-live";
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("Return only corrected text.", "hello how are you", "gpt-7-nova", CancellationToken.None);

        Assert.Equal("Hello, how are you?", result);
        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal(
            LlmOutputTokenBudget.Calculate("Return only corrected text.", "hello how are you"),
            doc.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_QueriesModelsEndpointFiltersChatModelsAndPersists()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHandler((request, _) =>
        {
            capturedRequest = request;
            return Task.FromResult(JsonResponse("""
            {
              "data": [
                null,
                { "id": "whisper-1", "owned_by": "openai" },
                { "id": "gpt-transcribe", "owned_by": "openai" },
                { "id": "gpt-4o-mini-transcribe", "owned_by": "openai" },
                { "id": "gpt-4o-mini-transcribe-2025-03-20", "owned_by": "openai" },
                { "id": "gpt-4o-transcribe-diarize", "owned_by": "openai" },
                { "id": "gpt-live-transcribe", "owned_by": "openai" },
                { "id": "gpt-live-transcribe-2026-07-28", "owned_by": "openai" },
                { "id": "gpt-realtime-whisper", "owned_by": "openai" },
                { "id": "gpt-4o-realtime-preview-2024-12-17", "owned_by": "openai" },
                { "id": "gpt-4o-search-preview", "owned_by": "openai" },
                { "id": "gpt-audio-2025-08-28", "owned_by": "openai" },
                { "id": "gpt-image-1", "owned_by": "openai" },
                { "id": "o4-mini", "owned_by": "openai" },
                { "id": "gpt-4.1-mini", "owned_by": "openai" },
                { "id": "tts-1", "owned_by": "openai" }
              ]
            }
            """));
        });

        using var httpClient = new HttpClient(handler);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-live";
        host.SetSetting("selectedLLMModel", "stale-model");
        host.SetSetting("selectedModel", "whisper-1");
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync(CancellationToken.None);

        Assert.Equal(["gpt-4.1-mini", "o4-mini"], models.Select(m => m.Id).ToArray());
        Assert.Equal(["gpt-4.1-mini", "o4-mini"], sut.SupportedModels.Select(m => m.Id).ToArray());
        Assert.Equal("gpt-4.1-mini", sut.SelectedLlmModelId);
        // A refresh never overwrites the saved model; it applies again once a later list offers it.
        Assert.Null(host.GetSetting<OpenAiPlugin.LlmSelectionSnapshot>("llmSelection"));
        Assert.Equal("stale-model", host.GetSetting<string>("selectedLLMModel"));
        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.Equal(
            [
                "gpt-transcribe",
                "whisper-1",
                "gpt-4o-mini-transcribe",
                "gpt-4o-mini-transcribe-2025-03-20",
                "gpt-live-transcribe",
                "gpt-live-transcribe-2026-07-28",
                "gpt-realtime-whisper",
            ],
            sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.DoesNotContain(
            sut.TranscriptionModels,
            model => model.Id.Contains("diarize", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("https://api.openai.com/v1/models", capturedRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer", capturedRequest?.Headers.Authorization?.Scheme);
        Assert.Equal("sk-live", capturedRequest?.Headers.Authorization?.Parameter);
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);

        var snapshot = host.GetSetting<OpenAiPlugin.ApiCatalogSnapshot>("apiModelCatalogSnapshot");
        Assert.NotNull(snapshot);
        Assert.True(snapshot.HasFetched);
        var cachedModels = snapshot.LlmModels;
        Assert.Equal(["gpt-4.1-mini", "o4-mini"], cachedModels.Select(m => m.Id).ToArray());

        var cachedTranscriptionModels = snapshot.TranscriptionModels;
        Assert.Equal(7, cachedTranscriptionModels.Count);
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_KeepsCachedCatalogsWhenApiRequestFails()
    {
        var handler = new CapturingHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-live";
        host.SetSetting(
            "fetchedLLMModels",
            new List<OpenAiFetchedModel> { new("gpt-4.1-mini", "openai") });
        host.SetSetting(
            "fetchedTranscriptionModels",
            new List<OpenAiFetchedModel> { new("whisper-1", "openai") });
        host.SetSetting("selectedModel", "whisper-1");

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync();

        Assert.Empty(models);
        Assert.Equal(["gpt-4.1-mini"], sut.SupportedModels.Select(model => model.Id).ToArray());
        Assert.Equal(["whisper-1"], sut.TranscriptionModels.Select(model => model.Id).ToArray());
        Assert.Equal("whisper-1", sut.SelectedModelId);
        Assert.Equal(0, host.NotifyCapabilitiesChangedCount);
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_QueriesAccountSpecificChatGptCatalog()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new CapturingHandler((request, _) =>
        {
            capturedRequest = request;
            return Task.FromResult(JsonResponse("""
            {
              "models": [
                null,
                {
                  "slug": "gpt-5.6-sol",
                  "display_name": "GPT-5.6-Sol",
                  "visibility": "list",
                  "priority": 1,
                  "available_in_plans": ["plus", "pro"]
                },
                {
                  "slug": "gpt-5.6-luna",
                  "display_name": "GPT-5.6-Luna",
                  "visibility": "list",
                  "priority": 2,
                  "available_in_plans": ["pro"]
                },
                {
                  "slug": "gpt-5.5",
                  "display_name": "GPT-5.5",
                  "visibility": "list",
                  "priority": 7,
                  "available_in_plans": []
                },
                {
                  "slug": "codex-auto-review",
                  "display_name": "Codex Auto Review",
                  "visibility": "hide",
                  "priority": 40
                }
              ]
            }
            """));
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("selectedLLMModel", "stale-model");
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthPlanType", "plus");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync(CancellationToken.None);

        Assert.Equal(["gpt-5.6-sol", "gpt-5.5"], models.Select(model => model.Id).ToArray());
        Assert.Equal("GPT-5.6-Sol", models.First().DisplayName);
        Assert.Equal("gpt-5.6-sol", sut.SelectedLlmModelId);
        // A refresh never overwrites the saved model; it applies again once a later list offers it.
        Assert.Null(host.GetSetting<OpenAiPlugin.LlmSelectionSnapshot>("llmSelection"));
        Assert.Equal("stale-model", host.GetSetting<string>("selectedLLMModel"));
        Assert.Equal(
            "https://chatgpt.com/backend-api/codex/models?client_version=1.2.1",
            capturedRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer access-token", capturedRequest?.Headers.Authorization?.ToString());
        Assert.Equal(
            "acct_123",
            capturedRequest?.Headers.GetValues("ChatGPT-Account-Id").Single());
        Assert.Equal("typewhisper", capturedRequest?.Headers.GetValues("originator").Single());
        Assert.Equal(1, host.NotifyCapabilitiesChangedCount);

        var cachedModels =
            host.GetSetting<OpenAiPlugin.ChatGptCatalogSnapshot>("chatGPTModelCatalogSnapshot")?.Models;
        Assert.NotNull(cachedModels);
        Assert.Equal(["gpt-5.6-sol", "gpt-5.5"], cachedModels.Select(model => model.Slug).ToArray());
    }

    [Fact]
    public async Task RefreshAvailableLlmModels_RefreshesExpiredChatGptTokenBeforeCatalogRequest()
    {
        var requestedUris = new List<string>();
        var handler = new CapturingHandler((request, body) =>
        {
            requestedUris.Add(request.RequestUri!.ToString());
            if (request.RequestUri!.Host == "auth.openai.com")
            {
                Assert.Contains("grant_type=refresh_token", body);
                Assert.Contains("refresh_token=old-refresh-token", body);
                return Task.FromResult(JsonResponse("""
                {
                  "access_token": "new-access-token",
                  "refresh_token": "new-refresh-token",
                  "expires_in": 3600
                }
                """));
            }

            Assert.Equal("Bearer new-access-token", request.Headers.Authorization?.ToString());
            return Task.FromResult(JsonResponse("""
            {
              "models": [
                {
                  "slug": "gpt-5.6-sol",
                  "display_name": "GPT-5.6-Sol",
                  "visibility": "list",
                  "priority": 1
                }
              ]
            }
            """));
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddMinutes(-1));
        host.Secrets["oauth-access-token"] = "expired-access-token";
        host.Secrets["oauth-refresh-token"] = "old-refresh-token";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var models = await sut.RefreshAvailableLlmModelsAsync();

        Assert.Equal(
            [
                "https://auth.openai.com/oauth/token",
                "https://chatgpt.com/backend-api/codex/models?client_version=1.2.1",
            ],
            requestedUris);
        Assert.Equal(["gpt-5.6-sol"], models.Select(model => model.Id).ToArray());
        Assert.Equal("new-access-token", JsonDocument.Parse(host.Secrets["chatgpt-session"]!).RootElement.GetProperty("AccessToken").GetString());
        Assert.Equal("new-refresh-token", JsonDocument.Parse(host.Secrets["chatgpt-session"]!).RootElement.GetProperty("RefreshToken").GetString());
    }

    [Fact]
    public async Task ProcessAsync_UsesReasoningChatCompletionParametersForOModels()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new CapturingHandler((request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            return Task.FromResult(JsonResponse("""
            {
              "choices": [
                { "message": { "content": "Reasoned result" } }
              ]
            }
            """));
        });
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-live";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("Fix grammar", "hello world", "o4-mini", CancellationToken.None);

        Assert.Equal("Reasoned result", result);
        Assert.Equal("https://api.openai.com/v1/chat/completions", capturedRequest?.RequestUri?.ToString());
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("o4-mini", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(
            LlmOutputTokenBudget.CalculateWithReasoningReserve("Fix grammar", "hello world"),
            doc.RootElement.GetProperty("max_completion_tokens").GetInt32());
        Assert.Equal("medium", doc.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.False(doc.RootElement.TryGetProperty("max_tokens", out _));
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task ProcessAsync_UsesCustomTemperatureForApiKeyChatCompletions()
    {
        string? capturedBody = null;
        var handler = new CapturingHandler((_, body) =>
        {
            capturedBody = body;
            return Task.FromResult(JsonResponse("""
            {
              "choices": [
                { "message": { "content": "Warmer result" } }
              ]
            }
            """));
        });
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "sk-live";
        host.SetSetting("llmTemperatureMode", "custom");
        host.SetSetting("llmTemperatureValue", 1.2);

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("Fix grammar", "hello world", "gpt-4o", CancellationToken.None);

        Assert.Equal("Warmer result", result);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("gpt-4o", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal(2048, doc.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(1.2, doc.RootElement.GetProperty("temperature").GetDouble(), precision: 3);
        Assert.False(doc.RootElement.TryGetProperty("reasoning_effort", out _));
    }

    [Fact]
    public async Task ChatGptAuthMode_IsAvailableWithBrowserLoginTokensWithoutApiKey()
    {
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));

        using var sut = new OpenAiPlugin(new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse("{}")))));
        await sut.ActivateAsync(host);

        Assert.Equal(OpenAiAuthMode.ChatGpt, sut.AuthMode);
        Assert.False(sut.IsConfigured);
        Assert.True(sut.IsAvailable);
        Assert.False(sut.SupportsDictionaryTerms);
        Assert.False(sut.SupportsStreaming);
        Assert.Equal("gpt-5.5", sut.SupportedModels.First().Id);

        var transcriptionError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.TranscribeAsync(
                [0, 1, 2, 3],
                "de",
                translate: false,
                prompt: null,
                CancellationToken.None));
        var ttsError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.SpeakAsync(new TtsSpeakRequest("Hallo", "de"), CancellationToken.None));

        Assert.Contains("API key", transcriptionError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("API key", ttsError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ChatGptAuthorizeUri_UsesPkceLoopbackAndOpenAiIssuer()
    {
        var uri = OpenAiOAuthClient.BuildAuthorizeUri(
            state: "state_123",
            pkce: new OpenAiPkceCodes("verifier", "challenge"));
        var query = ParseQuery(uri);

        Assert.Equal("https", uri.Scheme);
        Assert.Equal("auth.openai.com", uri.Host);
        Assert.Equal("/oauth/authorize", uri.AbsolutePath);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal(OpenAiOAuthClient.ClientId, query["client_id"]);
        Assert.Equal(OpenAiOAuthClient.RedirectUri, query["redirect_uri"]);
        Assert.Equal("challenge", query["code_challenge"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("state_123", query["state"]);
    }

    [Fact]
    public void LoopbackOAuthServer_ParsesCallbackRequestLineAndRejectsWrongState()
    {
        var code = OpenAiLoopbackOAuthServer.ParseAuthorizationCode(
            "GET /auth/callback?code=abc123&state=expected HTTP/1.1",
            "expected");

        Assert.Equal("abc123", code);
        Assert.Throws<InvalidOperationException>(() =>
            OpenAiLoopbackOAuthServer.ParseAuthorizationCode(
                "GET /auth/callback?code=abc123&state=wrong HTTP/1.1",
                "expected"));
    }

    [Fact]
    public async Task ProcessAsync_UsesChatGptEndpointWhenChatGptAuthModeIsSelected()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var handler = new CapturingHandler((request, body) =>
        {
            capturedRequest = request;
            capturedBody = body;
            return Task.FromResult(JsonResponse("""{"output_text":"Cleaned with ChatGPT"}"""));
        });
        var host = new TestPluginHostServices();
        host.SetSetting("authMode", "chatgpt");
        host.SetSetting("oauthAccountID", "acct_123");
        host.SetSetting("oauthExpiresAt", DateTimeOffset.UtcNow.AddHours(1));
        host.Secrets["oauth-access-token"] = "access-token";
        host.Secrets["oauth-refresh-token"] = "refresh-token";

        using var httpClient = new HttpClient(handler);
        var sut = new OpenAiPlugin(httpClient, _ => new FakeTtsPlaybackSession());
        await sut.ActivateAsync(host);

        var result = await sut.ProcessAsync("Fix grammar", "hello world", "gpt-5.5", CancellationToken.None);

        Assert.Equal("Cleaned with ChatGPT", result);
        Assert.Equal("https://chatgpt.com/backend-api/codex/responses", capturedRequest?.RequestUri?.ToString());
        Assert.Equal("Bearer", capturedRequest?.Headers.Authorization?.Scheme);
        Assert.Equal("access-token", capturedRequest?.Headers.Authorization?.Parameter);
        Assert.Equal("acct_123", capturedRequest?.Headers.GetValues("ChatGPT-Account-Id").Single());
        Assert.Equal("text/event-stream", capturedRequest?.Headers.Accept.Single().MediaType);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("gpt-5.5", doc.RootElement.GetProperty("model").GetString());
        Assert.False(doc.RootElement.GetProperty("store").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public void ChatGptResponseParser_ExtractsServerSentEventText()
    {
        var stream = """
        event: response.output_text.delta
        data: {"type":"response.output_text.delta","delta":"Hello"}
        event: response.output_text.delta
        data: {"type":"response.output_text.delta","delta":" world"}
        data: {"type":"response.completed","response":{"status":"completed"}}
        data: [DONE]

        """;

        Assert.Equal("Hello world", OpenAiChatGptClient.ParseResponseText(stream));
    }

    [Fact]
    public void ChatGptResponseParser_RejectsIncompleteEventAfterPartialText()
    {
        var stream = """
        event: response.output_text.delta
        data: {"type":"response.output_text.delta","delta":"Partial workflow result"}
        event: response.incomplete
        data: {"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"}}}

        """;

        var error = Assert.Throws<PluginRequestException>(() =>
            OpenAiChatGptClient.ParseResponseText(stream));

        Assert.Equal(PluginRequestFailureKind.OutputTruncated, error.FailureKind);
    }

    [Fact]
    public async Task ImportExistingLogin_LoadsTokensFromCodexAuthFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var authPath = Path.Combine(tempDir, "auth.json");
        await File.WriteAllTextAsync(authPath, """
        {
          "tokens": {
            "access_token": "access-token",
            "refresh_token": "refresh-token",
            "id_token": null,
            "account_id": "acct_from_file"
          }
        }
        """);
        var host = new TestPluginHostServices();
        using var sut = new OpenAiPlugin(new HttpClient(new CapturingHandler((_, _) => Task.FromResult(JsonResponse("{}")))));
        await sut.ActivateAsync(host);

        try
        {
            await sut.ImportExistingLoginAsync(authPath);

            Assert.Equal("access-token", JsonDocument.Parse(host.Secrets["chatgpt-session"]!).RootElement.GetProperty("AccessToken").GetString());
            Assert.Equal("refresh-token", JsonDocument.Parse(host.Secrets["chatgpt-session"]!).RootElement.GetProperty("RefreshToken").GetString());
            Assert.Equal("acct_from_file", JsonDocument.Parse(host.Secrets["chatgpt-session"]!).RootElement.GetProperty("AccountId").GetString());
            Assert.True(sut.HasChatGptCredentials);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // Before the built-in Whisper and GPT-4o transcription models reach their shutdown date.
    private static readonly TimeProvider BeforeTranscriptionShutdown = new TestClock(new(2026, 11, 21, 12, 0, 0, TimeSpan.Zero));

    private static OpenAiPlugin CreateOfflinePlugin(TimeProvider? clock = null) =>
        new(new HttpClient(new CapturingHandler((request, _) =>
            throw new InvalidOperationException($"Unexpected network request to {request.RequestUri?.Host}."))),
            clock: clock ?? BeforeTranscriptionShutdown);

    private static Dictionary<string, string> ParseQuery(Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        return query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1].Replace("+", " ")) : "");
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static void AssertMultipartToken(string body, string name, string value)
    {
        Assert.True(
            body.Contains($"{name}=\"{value}\"", StringComparison.Ordinal)
            || body.Contains($"{name}={value}", StringComparison.Ordinal),
            $"Multipart body did not contain {name}={value}:{Environment.NewLine}{body}");
    }

    private sealed class CapturingHandler(
        Func<HttpRequestMessage, string?, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return await responder(request, body);
        }
    }

    private sealed class TestPluginHostServices : IPluginHostServices
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly Dictionary<string, JsonElement> _settings = [];
        public bool FailWrites { get; set; }
        public bool FailSecretWrites { get; set; }
        public bool FailAfterSecretWrite { get; set; }
        public string? FailSettingKey { get; set; }
        public Dictionary<string, string?> Secrets { get; } = [];
        public int NotifyCapabilitiesChangedCount { get; private set; }

        /// <summary>Runs before a secret is stored, so a test can hold a key change inside its secret write.</summary>
        public Func<Task>? BeforeStoreSecret { get; set; }

        public async Task StoreSecretAsync(string key, string value)
        {
            if (BeforeStoreSecret is { } before) await before();
            if (FailWrites || FailSecretWrites) throw new IOException("Fixture write failed.");
            Secrets[key] = value;
            if (FailAfterSecretWrite) throw new IOException("Fixture failure after write.");
        }

        public Task<string?> LoadSecretAsync(string key) =>
            Task.FromResult(Secrets.TryGetValue(key, out var value) ? value : null);

        public Task DeleteSecretAsync(string key)
        {
            if (FailSecretWrites) throw new IOException("Fixture write failed.");
            Secrets.Remove(key);
            if (FailAfterSecretWrite) throw new IOException("Fixture failure after write.");
            return Task.CompletedTask;
        }

        public T? GetSetting<T>(string key) =>
            _settings.TryGetValue(key, out var value)
                ? value.Deserialize<T>(JsonOptions)
                : default;

        public void SetSetting<T>(string key, T value)
        {
            if (FailWrites || key == FailSettingKey) throw new IOException("Fixture write failed.");
            _settings[key] = JsonSerializer.SerializeToElement(value, JsonOptions);
        }

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public List<string> Warnings { get; } = [];
        public void Log(PluginLogLevel level, string message)
        {
            if (level == PluginLogLevel.Warning) lock (Warnings) Warnings.Add(message);
        }
        public void NotifyCapabilitiesChanged() => NotifyCapabilitiesChangedCount++;
        public IPluginLocalization Localization { get; } = new TestPluginLocalization();
    }

    private sealed class TestPluginLocalization : IPluginLocalization
    {
        public string CurrentLanguage => System.Globalization.CultureInfo.CurrentUICulture.Name;
        public IReadOnlyList<string> AvailableLanguages => ["en"];
        public string GetString(string key) => key;
        public string GetString(string key, params object[] args) => string.Format(key, args);
    }

    private sealed class TestPluginEventBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent) where T : PluginEvent { }

        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : PluginEvent =>
            new NoOpDisposable();
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
