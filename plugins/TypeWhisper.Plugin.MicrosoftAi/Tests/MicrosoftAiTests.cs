using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.MicrosoftAi;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

public partial class MicrosoftAiTests
{
    private const string Endpoint = "https://westeurope.api.cognitive.microsoft.com";
    private const string TranscribeUrl = Endpoint + "/speechtotext/transcriptions:transcribe?api-version=2025-10-15";
    private const string Backup = "https://swedencentral.api.cognitive.microsoft.com";
    private const string Reply = """
        {"durationMilliseconds":5640,"combinedPhrases":[{"text":"Bitte schick mir den Entwurf."}],
         "phrases":[{"speaker":0,"offsetMilliseconds":1080,"durationMilliseconds":3980,"text":"Bitte schick mir den Entwurf.","locale":"de","confidence":0}]}
        """;

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }
    private static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static MicrosoftAiPlugin Plugin(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => new(new HttpClient(new Handler(handler)));
    private static MicrosoftAiPlugin Offline() => Plugin((_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"));

    /// <summary>A host with a saved endpoint and key, and optionally a backup endpoint with its key.</summary>
    private static TestPluginHostServices Host(bool backup = false, string model = "MAI-Transcribe-2.5", bool diarization = false)
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "primary-key";
        if (backup) host.Secrets["backup-api-key"] = "backup-key";
        host.SetSetting("configuration", new
        {
            Endpoint, Model = model, TranscriptStyle = "clean", SpeakerDiarizationEnabled = diarization, SecretName = "api-key",
            BackupEndpoint = backup ? Backup : "", BackupSecretName = backup ? "backup-api-key" : null
        });
        host.SettingWrites = 0;
        return host;
    }

    private static byte[] Wav(double seconds)
    {
        var data = (int)(seconds * 32000);
        var wav = new byte[44 + data];
        "RIFF"u8.CopyTo(wav); BitConverter.GetBytes(36 + data).CopyTo(wav, 4); "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(wav, 16); BitConverter.GetBytes((short)1).CopyTo(wav, 20); BitConverter.GetBytes((short)1).CopyTo(wav, 22);
        BitConverter.GetBytes(16000).CopyTo(wav, 24); BitConverter.GetBytes(32000).CopyTo(wav, 28); BitConverter.GetBytes((short)2).CopyTo(wav, 32);
        BitConverter.GetBytes((short)16).CopyTo(wav, 34); "data"u8.CopyTo(wav.AsSpan(36)); BitConverter.GetBytes(data).CopyTo(wav, 40);
        return wav;
    }

    /// <summary>The parts of a multipart request in order: name, file name, content type and content.</summary>
    private static async Task<List<(string Name, string? FileName, string? ContentType, byte[] Content)>> PartsAsync(HttpRequestMessage request)
    {
        var parts = new List<(string, string?, string?, byte[])>();
        foreach (var part in Assert.IsType<MultipartFormDataContent>(request.Content))
        {
            var disposition = part.Headers.ContentDisposition!;
            parts.Add((disposition.Name!.Trim('"'), disposition.FileName?.Trim('"'), part.Headers.ContentType?.MediaType, await part.ReadAsByteArrayAsync()));
        }
        return parts;
    }

    private static async Task<JsonElement> DefinitionAsync(HttpRequestMessage request) =>
        JsonDocument.Parse((await PartsAsync(request))[0].Content).RootElement.Clone();

    [Fact]
    public async Task TwoModelsWithTheirLanguagesAndPhraseListLimits()
    {
        using var plugin = Offline();
        var host = Host();
        await plugin.ActivateAsync(host);
        Assert.Equal(("com.typewhisper.microsoft-ai", "microsoft-ai", "1.1.0"), (plugin.PluginId, plugin.ProviderId, plugin.PluginVersion));
        Assert.Equal(new[] { ("MAI-Transcribe-2.5", "MAI Transcribe 2.5", 65, true), ("MAI-Transcribe-2", "MAI Transcribe 2", 60, false) },
            plugin.TranscriptionModels.Select(m => (m.Id, m.DisplayName, m.LanguageCount, m.IsRecommended)));
        Assert.Equal("MAI-Transcribe-2.5", plugin.SelectedModelId);
        Assert.Equal(65, plugin.SupportedLanguages.Count);
        Assert.Contains("cy", plugin.SupportedLanguages); Assert.Contains("yue", plugin.SupportedLanguages); Assert.Contains("fil", plugin.SupportedLanguages);
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 500, MaxTotalChars: 20_000), plugin.DictionaryTermsBudget);
        Assert.True(plugin.IsConfigured); Assert.True(plugin.SupportsDictionaryTerms); Assert.True(plugin.SupportsStructuredDictionaryTerms);
        Assert.True(plugin.SupportsLanguageHints); Assert.False(plugin.SupportsTranslation); Assert.False(((ITranscriptionEnginePlugin)plugin).SupportsStreaming);
        Assert.Equal(44 + 3600 * 32000, plugin.MaximumAudioUploadBytes);

        plugin.SelectModel("mai-transcribe-2");
        Assert.Equal("MAI-Transcribe-2", plugin.SelectedModelId);
        Assert.Equal(60, plugin.SupportedLanguages.Count); Assert.DoesNotContain("cy", plugin.SupportedLanguages);
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 200, MaxTotalChars: 20_000), plugin.DictionaryTermsBudget);
        Assert.Equal("MAI-Transcribe-2", host.GetSetting<JsonElement>("configuration").GetProperty("Model").GetString());
        Assert.Throws<ArgumentException>(() => plugin.SelectModel("MAI-Transcribe-1.5"));
        await plugin.DeactivateAsync(); Assert.False(plugin.IsConfigured);
    }

    [Fact]
    public async Task ActivationReplacesAnUnknownModelAndNeedsAnEndpoint()
    {
        using var plugin = Offline();
        var host = Host(model: "MAI-Transcribe-9");
        await plugin.ActivateAsync(host);
        Assert.Equal("MAI-Transcribe-2.5", plugin.SelectedModelId);
        Assert.Equal("MAI-Transcribe-2.5", host.GetSetting<JsonElement>("configuration").GetProperty("Model").GetString());

        using var fresh = Offline();
        var empty = new TestPluginHostServices();
        await fresh.ActivateAsync(empty);
        Assert.False(fresh.IsConfigured);
        await fresh.SetApiKeyAsync("key-only");
        Assert.False(fresh.IsConfigured);
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => fresh.TranscribeAsync(Wav(1), "de", false, null, default));
        Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
    }

    [Fact]
    public async Task ActivationAdoptsTheSettingsOfTheFormerWpfPlugin()
    {
        // A profile migrated from the WPF app keeps that plugin's separate settings and its secret "api-key".
        using var plugin = Offline();
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "primary-key";
        host.SetSetting("endpoint", "https://westeurope.api.cognitive.microsoft.com");
        host.SetSetting("selectedModel", "MAI-Transcribe-2");
        host.SetSetting("transcriptStyle", "Verbatim");
        host.SetSetting("speakerDiarizationEnabled", true);
        await plugin.ActivateAsync(host);
        Assert.True(plugin.IsConfigured);
        Assert.Equal("MAI-Transcribe-2", plugin.SelectedModelId);
        var saved = host.GetSetting<JsonElement>("configuration");
        Assert.Equal(("https://westeurope.api.cognitive.microsoft.com", "verbatim", true, "api-key"),
            (saved.GetProperty("Endpoint").GetString(), saved.GetProperty("TranscriptStyle").GetString(),
             saved.GetProperty("SpeakerDiarizationEnabled").GetBoolean(), saved.GetProperty("SecretName").GetString()));

        // MAI-Transcribe-1.5 is no longer offered, so it becomes the default; a saved configuration wins over the old keys.
        using var older = Offline();
        var oldHost = new TestPluginHostServices();
        oldHost.SetSetting("endpoint", "my-speech");
        oldHost.SetSetting("selectedModel", "MAI-Transcribe-1.5");
        await older.ActivateAsync(oldHost);
        Assert.Equal("MAI-Transcribe-2.5", older.SelectedModelId);
        using var current = Offline();
        var currentHost = Host();
        currentHost.SetSetting("selectedModel", "MAI-Transcribe-2");
        currentHost.SettingWrites = 0;
        await current.ActivateAsync(currentHost);
        Assert.Equal("MAI-Transcribe-2.5", current.SelectedModelId);
        Assert.Equal(0, currentHost.SettingWrites);

        // Without old settings nothing is written.
        var empty = new TestPluginHostServices();
        using var fresh = Offline();
        await fresh.ActivateAsync(empty);
        Assert.Equal(0, empty.SettingWrites);
    }

    [Theory]
    [InlineData("my-speech", "https://my-speech.cognitiveservices.azure.com")]
    [InlineData(" https://WestEurope.api.cognitive.microsoft.com/ ", "https://westeurope.api.cognitive.microsoft.com")]
    [InlineData("https://res.services.ai.azure.com", "https://res.services.ai.azure.com")]
    [InlineData("https://res.cognitiveservices.azure.us:443", "https://res.cognitiveservices.azure.us")]
    [InlineData("http://westeurope.api.cognitive.microsoft.com", null)]
    [InlineData("https://westeurope.api.cognitive.microsoft.com/speechtotext", null)]
    [InlineData("https://westeurope.api.cognitive.microsoft.com/?x=1", null)]
    [InlineData("https://user:pass@westeurope.api.cognitive.microsoft.com", null)]
    [InlineData("https://example.com", null)]
    [InlineData("https://example.com/.cognitiveservices.azure.com", null)]
    [InlineData("https://cognitiveservices.azure.com", null)]
    [InlineData("-bad-", null)]
    [InlineData("", null)]
    public void EndpointsAreAzureHostsOrResourceNames(string input, string? expected) =>
        Assert.Equal(expected, MicrosoftAiEndpoint.Normalize(input) is { } uri ? MicrosoftAiEndpoint.Text(uri) : null);

    [Fact]
    public void RegionalEndpointsNameTheirRegion()
    {
        Assert.Equal("westeurope", MicrosoftAiEndpoint.Region(MicrosoftAiEndpoint.Normalize(Endpoint)!));
        Assert.Null(MicrosoftAiEndpoint.UnsupportedRegion(MicrosoftAiEndpoint.Normalize(Endpoint)!));
        Assert.Equal("germanywestcentral", MicrosoftAiEndpoint.UnsupportedRegion(MicrosoftAiEndpoint.Normalize("https://germanywestcentral.api.cognitive.microsoft.com")!));
        Assert.Null(MicrosoftAiEndpoint.Region(MicrosoftAiEndpoint.Normalize("my-speech")!));
        Assert.Contains("germanywestcentral", MicrosoftAiPlugin.RegionMessage(MicrosoftAiEndpoint.Normalize("https://germanywestcentral.api.cognitive.microsoft.com")!));
        Assert.Contains("westeurope, westus, westus2", MicrosoftAiPlugin.RegionMessage(MicrosoftAiEndpoint.Normalize("my-speech")!));
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("de-DE", "de")]
    [InlineData("pt_BR", "pt")]
    [InlineData(" EN ", "en")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("zh-TW", null)]
    [InlineData("yue", "yue")]
    [InlineData("no", "nb")]
    [InlineData("tl", "fil")]
    [InlineData("cy", "cy")]
    [InlineData("auto", null)]
    [InlineData("xx", null)]
    [InlineData(null, null)]
    public void LanguagesMapToMaiCodes(string? language, string? expected) =>
        Assert.Equal(expected, MicrosoftAiModels.LanguageCode(language, MicrosoftAiModels.Mai25));

    [Fact]
    public void LanguageHintsSendOneLanguageOrLetMaiDetect()
    {
        Assert.Null(MicrosoftAiModels.LanguageCode("cy", MicrosoftAiModels.Mai2));
        Assert.Equal("de", MicrosoftAiModels.LanguageCode(["de-DE", "de"], MicrosoftAiModels.Mai25));
        Assert.Null(MicrosoftAiModels.LanguageCode(["de", "en"], MicrosoftAiModels.Mai25));
        Assert.Null(MicrosoftAiModels.LanguageCode(["de", "xx"], MicrosoftAiModels.Mai25));
        Assert.Null(MicrosoftAiModels.LanguageCode([], MicrosoftAiModels.Mai25));
    }

    [Fact]
    public async Task RecordingsSendTheDefinitionAndWavWithDiarizationAndTerms()
    {
        HttpRequestMessage? sent = null; JsonElement definition = default; List<(string Name, string? FileName, string? ContentType, byte[] Content)> parts = [];
        using var plugin = Plugin(async (request, _) =>
        {
            sent = request; parts = await PartsAsync(request); definition = await DefinitionAsync(request);
            return Json(Reply);
        });
        await plugin.ActivateAsync(Host(diarization: true));
        var wav = Wav(1);
        var prompt = PluginDictionaryTerms.CreateStructuredPrompt(["TypeWhisper", "Azure, Speech"]);
        var result = await plugin.TranscribeAsync(wav, "de-DE", false, prompt, default);

        Assert.Equal(HttpMethod.Post, sent!.Method);
        Assert.Equal(TranscribeUrl, sent.RequestUri!.AbsoluteUri);
        Assert.Equal("primary-key", Assert.Single(sent.Headers.GetValues("Ocp-Apim-Subscription-Key")));
        Assert.Equal("application/json", Assert.Single(sent.Headers.Accept).MediaType);
        Assert.Equal(new[] { ("definition", (string?)null, (string?)"application/json"), ("audio", "audio.wav", "audio/wav") },
            parts.Select(p => (p.Name, p.FileName, p.ContentType)));
        Assert.Equal(wav, parts[1].Content);
        Assert.Equal("""{"locales":["de"],"enhancedMode":{"enabled":true,"model":"MAI-Transcribe-2.5","modelOptions":{"timestamps":"segment","transcribeStyle":"clean"}},"diarization":{"enabled":true},"phraseList":{"phrases":["TypeWhisper","Azure, Speech"]},"profanityFilterMode":"None"}""",
            definition.GetRawText());

        Assert.Equal("Speaker 0: Bitte schick mir den Entwurf.", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(5.64, result.DurationSeconds, 3);
        var segment = Assert.Single(result.Segments);
        Assert.Equal(("Speaker 0: Bitte schick mir den Entwurf.", 1.08, 5.06), (segment.Text, segment.Start, Math.Round(segment.End, 2)));
    }

    [Fact]
    public async Task DictationsLeaveDiarizationOutAndAutoDetectWithoutALanguage()
    {
        JsonElement definition = default;
        using var plugin = Plugin(async (request, _) => { definition = await DefinitionAsync(request); return Json(Reply); });
        await plugin.ActivateAsync(Host(diarization: true));
        await plugin.SaveProfileSettingsAsync("microsoft-ai", new Dictionary<string, string> { ["transcriptStyle"] = "verbatim" }, null, default);
        var result = await plugin.TranscribeAsync(Wav(1), [], false, null, dictation: true, default);
        Assert.Equal("""{"enhancedMode":{"enabled":true,"model":"MAI-Transcribe-2.5","modelOptions":{"timestamps":"segment","transcribeStyle":"verbatim"}},"profanityFilterMode":"None"}""",
            definition.GetRawText());
        Assert.Equal("Bitte schick mir den Entwurf.", result.Text);

        using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation))
            await plugin.TranscribeWithLanguageHintsAsync(Wav(1), ["de", "en"], false, null, default);
        Assert.False(definition.TryGetProperty("diarization", out _)); Assert.False(definition.TryGetProperty("locales", out _));
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.TranscribeAsync(Wav(1), "de", true, null, default));
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.TranscribeAsync([], "de", false, null, default));
    }

    [Fact]
    public async Task PhraseListsFollowTheModelsLimit()
    {
        JsonElement definition = default;
        using var plugin = Plugin(async (request, _) => { definition = await DefinitionAsync(request); return Json(Reply); });
        await plugin.ActivateAsync(Host(model: "MAI-Transcribe-2"));
        var prompt = PluginDictionaryTerms.CreateStructuredPrompt(Enumerable.Range(0, 300).Select(i => "Term" + i), new(MaxTerms: 1000));
        await plugin.TranscribeAsync(Wav(1), null, false, prompt, default);
        Assert.Equal(200, definition.GetProperty("phraseList").GetProperty("phrases").GetArrayLength());
        Assert.Equal("MAI-Transcribe-2", definition.GetProperty("enhancedMode").GetProperty("model").GetString());
    }

    [Fact]
    public void ResponsesBecomeTextSegmentsAndLanguage()
    {
        var plain = new MicrosoftAiPlugin.MicrosoftAiRequest("MAI-Transcribe-2.5", "en", [], "clean", false);
        var labelled = plain with { Diarization = true };
        using var silence = JsonDocument.Parse("""{"durationMilliseconds":500,"combinedPhrases":[{"text":""}],"phrases":[]}""");
        var empty = MicrosoftAiPlugin.ParseResult(silence.RootElement, plain);
        Assert.Equal(("", "en", 0.5), (empty.Text, empty.DetectedLanguage, empty.DurationSeconds)); Assert.Empty(empty.Segments);

        using var two = JsonDocument.Parse("""
            {"combinedPhrases":[{"text":"Hello there."},{"text":" General Kenobi. "}],
             "phrases":[{"speaker":1,"offsetMilliseconds":0,"durationMilliseconds":900,"text":"Hello there.","locale":"en-US"},
                        {"speaker":"unknown","offsetMilliseconds":1000,"durationMilliseconds":1500,"text":" General Kenobi. "},
                        {"speaker":"Guest-2","offsetMilliseconds":3000,"durationMilliseconds":500,"text":"  "}]}
            """);
        var combined = MicrosoftAiPlugin.ParseResult(two.RootElement, plain);
        Assert.Equal("Hello there.\nGeneral Kenobi.", combined.Text);
        Assert.Equal(("en", 2.5), (combined.DetectedLanguage, combined.DurationSeconds));
        Assert.Equal(new[] { "Hello there.", "General Kenobi." }, combined.Segments.Select(s => s.Text));
        var speakers = MicrosoftAiPlugin.ParseResult(two.RootElement, labelled);
        Assert.Equal("Speaker 1: Hello there.\nGeneral Kenobi.", speakers.Text);

        using var phrasesOnly = JsonDocument.Parse("""{"phrases":[{"text":"a"},{"text":"b","speaker":"Speaker 3"}]}""");
        Assert.Equal("a b", MicrosoftAiPlugin.ParseResult(phrasesOnly.RootElement, plain).Text);
        Assert.Equal("a\nSpeaker 3: b", MicrosoftAiPlugin.ParseResult(phrasesOnly.RootElement, labelled).Text);
        using var neither = JsonDocument.Parse("""{"text":"x"}""");
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete,
            Assert.Throws<PluginRequestException>(() => MicrosoftAiPlugin.ParseResult(neither.RootElement, plain)).FailureKind);
    }

    [Fact]
    public void RejectionsKeepAzuresCodeButNotItsMessage()
    {
        var endpoint = MicrosoftAiEndpoint.Normalize(Endpoint)!;
        var secret = """{"error":{"code":"InvalidArgument","message":"Phrase 'Project Nightingale' is invalid"}}""";
        var invalid = MicrosoftAiPlugin.Rejected(400, secret, endpoint);
        Assert.Equal((PluginRequestFailureKind.InvalidRequest, 400, false), (invalid.FailureKind, invalid.HttpStatusCode, invalid.IsTransient));
        Assert.Contains("(InvalidArgument)", invalid.Message); Assert.DoesNotContain("Nightingale", invalid.Message);
        Assert.Equal(PluginRequestFailureKind.Authentication, MicrosoftAiPlugin.Rejected(401, """{"error":{"code":"401","message":"Access denied"}}""", endpoint).FailureKind);
        Assert.Equal(PluginRequestFailureKind.Permission, MicrosoftAiPlugin.Rejected(403, "", endpoint).FailureKind);
        Assert.Equal(PluginRequestFailureKind.Timeout, MicrosoftAiPlugin.Rejected(408, "", endpoint).FailureKind);
        Assert.Equal(PluginRequestFailureKind.RequestTooLarge, MicrosoftAiPlugin.Rejected(413, "", endpoint).FailureKind);
        var limited = MicrosoftAiPlugin.Rejected(429, "{}", endpoint, TimeSpan.FromSeconds(4));
        Assert.Equal((PluginRequestFailureKind.RateLimit, TimeSpan.FromSeconds(4), true), (limited.FailureKind, limited.RetryAfter, limited.IsTransient));
        var server = MicrosoftAiPlugin.Rejected(503, """{"error":{"code":"ServiceUnavailable","message":"x"}}""", endpoint);
        Assert.Equal((PluginRequestFailureKind.ServerError, true), (server.FailureKind, server.IsTransient)); Assert.Contains("ServiceUnavailable", server.Message);
        Assert.DoesNotContain("<", MicrosoftAiPlugin.Rejected(400, """{"error":{"code":"<script>","message":"x"}}""", endpoint).Message);
        // Formats Azure returned in a live check on December 3, 2026.
        Assert.Contains("(InvalidRequest)", MicrosoftAiPlugin.Rejected(400, """{"code":"InvalidRequest","message":"Requested MAI transcription model 'MAI-Transcribe-9' is not supported."}""", endpoint).Message);
        var wrapped = MicrosoftAiPlugin.Rejected(400, """MAI service returned an error: BadRequest - {"error":{"code":"invalid_language","message":"Invalid language code or locale: xx."}}""", endpoint);
        Assert.Equal("Azure Speech rejected the request (invalid_language).", wrapped.Message);
        Assert.Equal("Azure Speech rejected the request.", MicrosoftAiPlugin.Rejected(400, "Bad request", endpoint).Message);
        var region = MicrosoftAiPlugin.Rejected(400, """{"error":{"code":"InvalidRequest","message":"Enhanced mode with model MAI-Transcribe-2.5 is not supported in this region."}}""",
            MicrosoftAiEndpoint.Normalize("https://germanywestcentral.api.cognitive.microsoft.com")!);
        Assert.StartsWith("MAI Transcribe is not available in the Azure region germanywestcentral.", region.Message);
    }

    [Fact]
    public async Task ARefusedRequestGoesToTheBackupEndpointWithItsKey()
    {
        var calls = new List<(string Host, string Key)>();
        using var plugin = Plugin((request, _) =>
        {
            calls.Add((request.RequestUri!.Host, request.Headers.GetValues("Ocp-Apim-Subscription-Key").Single()));
            return Task.FromResult(calls.Count == 1 ? Json("""{"error":{"code":"429","message":"rate"}}""", HttpStatusCode.TooManyRequests) : Json(Reply));
        });
        await plugin.ActivateAsync(Host(backup: true));
        var result = await plugin.TranscribeAsync(Wav(1), "de", false, null, default);
        Assert.Equal("Bitte schick mir den Entwurf.", result.Text);
        Assert.Equal(new[] { ("westeurope.api.cognitive.microsoft.com", "primary-key"), ("swedencentral.api.cognitive.microsoft.com", "backup-key") }, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, 2)]
    [InlineData(HttpStatusCode.RequestTimeout, 2)]
    [InlineData(HttpStatusCode.BadRequest, 1)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    public async Task OnlyCapacityRefusalsReachTheBackupAndTheLastErrorSurfaces(HttpStatusCode status, int expectedCalls)
    {
        var calls = 0;
        using var plugin = Plugin((_, _) => { calls++; return Task.FromResult(Json("""{"error":{"code":"Busy"}}""", calls == 1 ? status : HttpStatusCode.BadGateway)); });
        await plugin.ActivateAsync(Host(backup: true));
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(Wav(1), "de", false, null, default));
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(expectedCalls == 2 ? 502 : (int)status, error.HttpStatusCode);
    }

    [Fact]
    public async Task UnreachableAndSlowEndpointsAlsoGoToTheBackup()
    {
        var calls = 0;
        using var plugin = Plugin((_, _) => ++calls == 1 ? throw new HttpRequestException("refused") : Task.FromResult(Json(Reply)));
        await plugin.ActivateAsync(Host(backup: true));
        Assert.Equal("Bitte schick mir den Entwurf.", (await plugin.TranscribeAsync(Wav(1), "de", false, null, default)).Text);
        Assert.Equal(2, calls);

        using var single = Plugin((_, _) => throw new HttpRequestException("refused"));
        await single.ActivateAsync(Host());
        Assert.Equal(PluginRequestFailureKind.Network,
            (await Assert.ThrowsAsync<PluginRequestException>(() => single.TranscribeAsync(Wav(1), "de", false, null, default))).FailureKind);

        using var cancelled = new CancellationTokenSource();
        using var waiting = Plugin(async (_, ct) => { cancelled.Cancel(); await Task.Delay(Timeout.Infinite, ct); return Json(Reply); });
        await waiting.ActivateAsync(Host(backup: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.TranscribeAsync(Wav(1), "de", false, null, cancelled.Token));
    }

    [Fact]
    public async Task SettingsShowTheConnectionModelsAndAMaskedBackupKey()
    {
        using var plugin = Offline();
        await plugin.ActivateAsync(Host(backup: true));
        var settings = plugin.TextSettings.ToDictionary(s => s.Id);
        Assert.Equal(new[] { "configurationProfile", "endpoint", "model", "transcriptStyle", "speakerDiarizationEnabled", "backupEndpoint", "backupApiKey" },
            plugin.TextSettings.Select(s => s.Id));
        Assert.Equal((Endpoint, PluginSettingsSection.Connection), (settings["endpoint"].Value, settings["endpoint"].Section));
        Assert.Equal(new[] { "MAI-Transcribe-2.5", "MAI-Transcribe-2" }, settings["model"].Choices.Select(c => c.Value));
        Assert.Equal(Backup, settings["backupEndpoint"].Value);
        var key = settings["backupApiKey"];
        Assert.Equal(("", PluginTextSettingKind.Secret, "Key saved - enter a replacement"), (key.Value, key.Kind, key.Placeholder));
        Assert.Equal("checkConnection", Assert.Single(plugin.SettingsActions).Id);
        Assert.True(plugin.ShowApiKeySettings); Assert.Equal("microsoft-ai", plugin.ConnectionIdentity);

        using var fresh = Offline();
        await fresh.ActivateAsync(new TestPluginHostServices());
        Assert.Null(fresh.TextSettings.Single(s => s.Id == "backupApiKey").Placeholder);
    }

    [Fact]
    public async Task SavingNormalizesEndpointsAndStoresBothKeysEncrypted()
    {
        using var plugin = Offline();
        var host = new TestPluginHostServices();
        await plugin.ActivateAsync(host);
        await plugin.SaveProfileSettingsAsync("microsoft-ai", new Dictionary<string, string>
        {
            ["endpoint"] = "my-speech", ["model"] = "MAI-Transcribe-2", ["transcriptStyle"] = "verbatim", ["speakerDiarizationEnabled"] = "true",
            ["backupEndpoint"] = "https://SwedenCentral.api.cognitive.microsoft.com/", ["backupApiKey"] = " backup-key "
        }, " primary-key ", default);
        Assert.True(plugin.IsConfigured);
        var saved = host.GetSetting<JsonElement>("configuration");
        Assert.Equal("https://my-speech.cognitiveservices.azure.com", saved.GetProperty("Endpoint").GetString());
        Assert.Equal(Backup, saved.GetProperty("BackupEndpoint").GetString());
        Assert.Equal(("MAI-Transcribe-2", "verbatim", true), (saved.GetProperty("Model").GetString(), saved.GetProperty("TranscriptStyle").GetString(),
            saved.GetProperty("SpeakerDiarizationEnabled").GetBoolean()));
        Assert.Equal("primary-key", host.Secrets[saved.GetProperty("SecretName").GetString()!]);
        Assert.Equal("backup-key", host.Secrets[saved.GetProperty("BackupSecretName").GetString()!]);
        Assert.Equal(2, host.Secrets.Count);

        // An empty masked field keeps the stored backup key; emptying the backup endpoint removes it.
        await plugin.SaveProfileSettingsAsync("microsoft-ai", new Dictionary<string, string> { ["backupEndpoint"] = Backup, ["backupApiKey"] = "" }, null, default);
        Assert.Equal(2, host.Secrets.Count);
        await plugin.SaveProfileSettingsAsync("microsoft-ai", new Dictionary<string, string> { ["backupEndpoint"] = " ", ["backupApiKey"] = "" }, null, default);
        saved = host.GetSetting<JsonElement>("configuration");
        Assert.Equal("", saved.GetProperty("BackupEndpoint").GetString());
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("BackupSecretName").ValueKind);
        Assert.Equal("primary-key", Assert.Single(host.Secrets).Value);
        Assert.Null(plugin.TextSettings.Single(s => s.Id == "backupApiKey").Placeholder);

        await plugin.SetApiKeyAsync("");
        Assert.False(plugin.IsConfigured); Assert.Empty(host.Secrets);
    }

    [Fact]
    public async Task InvalidSettingsAndFailedWritesKeepTheSavedConfiguration()
    {
        using var plugin = Offline();
        var host = Host();
        await plugin.ActivateAsync(host);
        async Task Rejects(Dictionary<string, string> values, string? message = null)
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => plugin.SaveProfileSettingsAsync("microsoft-ai", values, null, default));
            if (message is not null) Assert.Equal(message, error.Message);
        }
        await Rejects(new() { ["endpoint"] = "http://westeurope.api.cognitive.microsoft.com" });
        await Rejects(new() { ["backupEndpoint"] = Backup }, "Enter the API key of the backup endpoint.");
        await Rejects(new() { ["backupApiKey"] = "orphan" }, "Enter the backup endpoint for the backup API key.");
        await Rejects(new() { ["model"] = "whisper-1" });
        await Rejects(new() { ["transcriptStyle"] = "fancy" });
        await Rejects(new() { ["unknown"] = "x" });
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.SaveProfileSettingsAsync("other", new Dictionary<string, string>(), null, default));
        Assert.Equal(0, host.SettingWrites);

        host.FailWrites = true;
        await Assert.ThrowsAsync<IOException>(() => plugin.SaveProfileSettingsAsync("microsoft-ai",
            new Dictionary<string, string> { ["backupEndpoint"] = Backup, ["backupApiKey"] = "backup-key" }, "new-key", default));
        host.FailWrites = false;
        Assert.Equal("primary-key", Assert.Single(host.Secrets).Value);
        Assert.Equal("", host.GetSetting<JsonElement>("configuration").GetProperty("BackupEndpoint").GetString());

        host.FailSettings = true;
        await Assert.ThrowsAsync<IOException>(() => plugin.SaveProfileSettingsAsync("microsoft-ai",
            new Dictionary<string, string> { ["backupEndpoint"] = Backup, ["backupApiKey"] = "backup-key" }, "new-key", default));
        host.FailSettings = false;
        Assert.Equal("primary-key", Assert.Single(host.Secrets).Value);
        Assert.Null(plugin.TextSettings.Single(s => s.Id == "backupApiKey").Placeholder);
    }

    [Fact]
    public async Task CheckingTheConnectionSendsSilenceToBothEndpointsWithoutSaving()
    {
        var calls = new List<(string Url, string Key, string Model, int Bytes)>();
        using var plugin = Plugin(async (request, _) =>
        {
            var parts = await PartsAsync(request);
            calls.Add((request.RequestUri!.AbsoluteUri, request.Headers.GetValues("Ocp-Apim-Subscription-Key").Single(),
                JsonDocument.Parse(parts[0].Content).RootElement.GetProperty("enhancedMode").GetProperty("model").GetString()!, parts[1].Content.Length));
            return Json("""{"durationMilliseconds":500,"combinedPhrases":[{"text":""}],"phrases":[]}""");
        });
        var host = Host(backup: true);
        await plugin.ActivateAsync(host);
        var result = await plugin.ExecuteProfileActionAsync("microsoft-ai", "checkConnection", new Dictionary<string, string>
        {
            ["endpoint"] = "my-speech", ["model"] = "MAI-Transcribe-2", ["backupEndpoint"] = Backup, ["backupApiKey"] = ""
        }, "typed-key", default);
        Assert.Equal("Both endpoints accept MAI Transcribe 2. No changes saved.", result.Message);
        Assert.Equal(new[]
        {
            ("https://my-speech.cognitiveservices.azure.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15", "typed-key", "MAI-Transcribe-2", 16_044),
            ("https://swedencentral.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2025-10-15", "backup-key", "MAI-Transcribe-2", 16_044)
        }, calls);
        Assert.Equal(0, host.SettingWrites);
        Assert.Equal(Endpoint, plugin.TextSettings.Single(s => s.Id == "endpoint").Value);

        calls.Clear();
        // Without editor values the saved endpoints and model are checked.
        Assert.Equal("Both endpoints accept MAI Transcribe 2.5. No changes saved.", await plugin.ExecuteSettingsActionAsync("checkConnection", default));
        await plugin.ValidateConfigurationAsync(default);
        Assert.Equal(4, calls.Count);
    }

    [Fact]
    public async Task AFailedCheckShowsThePluginsOwnMessage()
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json("""{"error":{"code":"InvalidRequest","message":"Enhanced mode with model is not supported"}}""", HttpStatusCode.BadRequest)));
        await plugin.ActivateAsync(Host());
        var error = await Assert.ThrowsAsync<ArgumentException>(() => plugin.ExecuteProfileActionAsync("microsoft-ai", "checkConnection",
            new Dictionary<string, string> { ["endpoint"] = "https://germanywestcentral.api.cognitive.microsoft.com" }, null, default));
        Assert.StartsWith("MAI Transcribe is not available in the Azure region germanywestcentral.", error.Message);

        using var empty = Offline();
        await empty.ActivateAsync(new TestPluginHostServices());
        Assert.Equal("Enter the endpoint and the API key first.", (await Assert.ThrowsAsync<ArgumentException>(() =>
            empty.ExecuteProfileActionAsync("microsoft-ai", "checkConnection", new Dictionary<string, string> { ["endpoint"] = Endpoint }, null, default))).Message);
        await Assert.ThrowsAsync<ArgumentException>(() => empty.ExecuteProfileActionAsync("microsoft-ai", "other", new Dictionary<string, string>(), null, default));
    }
}
