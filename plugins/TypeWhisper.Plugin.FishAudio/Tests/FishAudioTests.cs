using System.Net;
using System.Text;
using TypeWhisper.Plugin.FishAudio;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

public partial class FishAudioTests
{
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }
    private static HttpResponseMessage Json(string value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    private static FishAudioPlugin Plugin(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler,
        Func<string, FishAudioStreamRequest, CancellationToken, Task<IStreamingSession>>? connectLive = null) => new(new HttpClient(new Handler(handler)), connectLive);
    private static FishAudioPlugin Offline() => Plugin((_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"));
    private static TestPluginHostServices Host()
    {
        var host = new TestPluginHostServices(); host.Secrets["api-key"] = "fixture-key"; return host;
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

    [Fact]
    public async Task OneModelTwentyNineLanguagesAndDictionaryTerms()
    {
        using var plugin = Offline();
        var host = Host();
        await plugin.ActivateAsync(host);
        Assert.Equal("com.typewhisper.fish-audio", plugin.PluginId); Assert.Equal("fish-audio", plugin.ProviderId);
        var model = Assert.Single(plugin.TranscriptionModels);
        Assert.Equal(("transcribe-2-pro", "Transcribe 2 Pro", 29, true), (model.Id, model.DisplayName, model.LanguageCount, model.IsRecommended));
        Assert.Equal("transcribe-2-pro", plugin.SelectedModelId); Assert.Equal(29, plugin.SupportedLanguages.Count);
        Assert.Contains("de", plugin.SupportedLanguages); Assert.Contains("tl", plugin.SupportedLanguages); Assert.DoesNotContain("uk", plugin.SupportedLanguages);
        Assert.True(plugin.IsConfigured); Assert.True(plugin.SupportsStreaming); Assert.True(plugin.SupportsStreamingCompletion);
        Assert.True(plugin.SupportsDictionaryTerms); Assert.True(plugin.SupportsStructuredDictionaryTerms); Assert.False(plugin.SupportsTranslation);
        Assert.True(plugin.SupportsStreamingForPrompt("TypeWhisper")); Assert.False(plugin.SupportsStreamingPreviewForPrompt("TypeWhisper"));
        Assert.True(plugin.SupportsStreamingForPrompt(null)); Assert.True(plugin.SupportsStreamingForPrompt(new string('a', 32)));
        Assert.True(plugin.SupportsStreamingForPrompt(string.Join(", ", Enumerable.Range(0, 100).Select(i => "T" + i))));
        // A dictionary a live session cannot take whole streams only for the preview; the recording keeps every term.
        foreach (var larger in new[] { string.Join(", ", Enumerable.Range(0, 101).Select(i => "T" + i)), "TypeWhisper, " + new string('a', 33) })
        {
            Assert.False(plugin.SupportsStreamingForPrompt(larger)); Assert.True(plugin.SupportsStreamingPreviewForPrompt(larger));
        }
        Assert.Equal(new DictionaryTermsBudget(MaxTerms: 128, MaxCharsPerTerm: 50, MaxWordsPerTerm: 8, MaxTotalChars: 1000), plugin.DictionaryTermsBudget);
        Assert.Equal(44 + 600 * 32000, plugin.MaximumAudioUploadBytes);
        Assert.Equal(2, plugin.TextSettings.Count); Assert.Single(plugin.SettingsActions);
        plugin.SelectModel("transcribe-2-pro");
        Assert.Throws<ArgumentException>(() => plugin.SelectModel("transcribe-1"));
        await plugin.DeactivateAsync(); Assert.False(plugin.IsConfigured);
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("de-DE", "de")]
    [InlineData("pt_BR", "pt")]
    [InlineData(" EN ", "en")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("auto", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("uk", null)]
    public void LanguagesMapToFishAudiosCodes(string? language, string? expected) =>
        Assert.Equal(expected, FishAudioModels.LanguageCode(language));

    [Fact]
    public void DictionaryTermsLeaveOutWhatFishAudioRefuses()
    {
        string[] terms =
        [
            "TypeWhisper", "typewhisper", "ＴｙｐｅＷｈｉｓｐｅｒ", "Washington, D.C.", "C:\\Temp", "<tag>", "[x]", "{y}", "Tab\tTerm",
            "style: formal", "Glossary: x", "Hillger", "eins zwei drei vier fünf sechs sieben acht", "eins zwei drei vier fünf sechs sieben acht neun",
            new string('x', 50), new string('y', 51), "東京タワー"
        ];
        Assert.Equal(["TypeWhisper", "Hillger", "eins zwei drei vier fünf sechs sieben acht", new string('x', 50), "東京タワー"],
            FishAudioKeyterms.Terms(PluginDictionaryTerms.CreateStructuredPrompt(terms, DictionaryTermsBudget.Default with { MaxTotalChars = null })));
        // The budget: 128 terms and 1,000 characters with separators.
        Assert.Equal(128, FishAudioKeyterms.Terms(string.Join(", ", Enumerable.Range(0, 200).Select(i => "T" + i))).Count);
        var long40 = FishAudioKeyterms.Terms(string.Join(", ", Enumerable.Range(0, 40).Select(i => i.ToString("D2") + new string('z', 38))));
        Assert.Equal(23, long40.Count); Assert.True(long40.Sum(t => t.Length) + 2 * (long40.Count - 1) <= 1000);
        Assert.Empty(FishAudioKeyterms.Terms(null)); Assert.Empty(FishAudioKeyterms.Terms(" "));
        // Live sessions take up to 100 terms of up to 32 characters.
        Assert.True(FishAudioKeyterms.FitLiveSession([.. Enumerable.Range(0, 100).Select(i => "S" + i)]));
        Assert.False(FishAudioKeyterms.FitLiveSession([.. Enumerable.Range(0, 101).Select(i => "S" + i)]));
        Assert.True(FishAudioKeyterms.FitLiveSession([new string('b', 32)])); Assert.False(FishAudioKeyterms.FitLiveSession([new string('a', 33)]));
        Assert.True(FishAudioKeyterms.FitLiveSession([]));
    }

    private const string GermanResponse = """
        {"text":" Bitte schick mir den Entwurf. ","duration":5.64,"language":"German","language_code":"de","segments":[],"request_id":"r"}
        """;

    [Fact]
    public async Task RecordingsGoToTranscribe2ProWithTheLanguageAndTerms()
    {
        HttpRequestMessage? sent = null; List<(string Name, string? FileName, string? ContentType, byte[] Content)> parts = [];
        using var plugin = Plugin(async (request, _) => { sent = request; parts = await PartsAsync(request); return Json(GermanResponse); });
        var host = Host(); await plugin.ActivateAsync(host);
        var wav = Wav(0.5);
        var result = await plugin.TranscribeAsync(wav, "de-DE", false, PluginDictionaryTerms.CreateStructuredPrompt(["TypeWhisper", "Hillger", "a,b"]), default);

        Assert.Equal(HttpMethod.Post, sent!.Method); Assert.Equal(FishAudioPlugin.BatchUrl, sent.RequestUri!.ToString());
        Assert.Equal("Bearer fixture-key", sent.Headers.Authorization!.ToString());
        // The header selects the model; without it Fish Audio bills Transcribe 1.
        Assert.Equal("transcribe-2-pro", Assert.Single(sent.Headers.GetValues("model")));
        Assert.StartsWith("multipart/form-data", sent.Content!.Headers.ContentType!.ToString());
        Assert.Equal(["audio", "language", "diarize", "tag_audio_events", "keyterms", "keyterms"], parts.Select(p => p.Name));
        Assert.Equal(("audio.wav", "audio/wav"), (parts[0].FileName, parts[0].ContentType)); Assert.Equal(wav, parts[0].Content);
        Assert.Equal(["de", "false", "false", "TypeWhisper", "Hillger"], parts.Skip(1).Select(p => Encoding.UTF8.GetString(p.Content)));
        // Form fields carry no content type, as in a browser form.
        Assert.All(parts.Skip(1), p => Assert.Null(p.ContentType));

        Assert.Equal("Bitte schick mir den Entwurf.", result.Text); Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(5.64, result.DurationSeconds); Assert.Empty(result.Segments);
    }

    [Theory]
    [InlineData(null, """{"text":"Hello.","language_code":"en"}""", "en")]
    [InlineData("auto", """{"text":"Hello.","language_code":"EN"}""", "en")]
    [InlineData("uk", """{"text":"Привіт."}""", null)]
    [InlineData("fr", """{"text":"Bonjour."}""", "fr")]
    public async Task WithoutAKnownLanguageFishAudioDetectsIt(string? language, string response, string? detected)
    {
        List<string> names = [];
        using var plugin = Plugin(async (request, _) => { names = [.. (await PartsAsync(request)).Select(p => p.Name)]; return Json(response); });
        await plugin.ActivateAsync(Host());
        var result = await plugin.TranscribeAsync(Wav(0.1), language, false, null, default);
        Assert.Equal(language == "fr", names.Contains("language")); Assert.DoesNotContain("keyterms", names);
        Assert.Equal(detected, result.DetectedLanguage); Assert.Equal(0, result.DurationSeconds);
    }

    [Fact]
    public async Task ARefusedDictionaryTermRetriesOnceWithoutTerms()
    {
        var requests = new List<List<string>>();
        using var plugin = Plugin(async (request, _) =>
        {
            requests.Add([.. (await PartsAsync(request)).Select(p => p.Name)]);
            return requests.Count == 1
                ? Json("""{"status":400,"code":"invalid_parameter","message":"private term"}""", HttpStatusCode.BadRequest)
                : Json("""{"text":"Hallo."}""");
        });
        await plugin.ActivateAsync(Host());
        Assert.Equal("Hallo.", (await plugin.TranscribeAsync(Wav(0.1), "de", false, "TypeWhisper", default)).Text);
        Assert.Equal(2, requests.Count); Assert.Contains("keyterms", requests[0]); Assert.DoesNotContain("keyterms", requests[1]);

        // Without terms the refusal stands.
        requests.Clear();
        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(Wav(0.1), "de", false, null, default));
        Assert.Single(requests); Assert.Equal(PluginRequestFailureKind.InvalidRequest, ex.FailureKind); Assert.Contains("(invalid_parameter)", ex.Message);
    }

    [Theory]
    [InlineData(401, """{"status":401,"message":"Invalid token"}""", PluginRequestFailureKind.Authentication, false, null)]
    [InlineData(403, "", PluginRequestFailureKind.Permission, false, null)]
    [InlineData(402, """{"status":402,"message":"private"}""", PluginRequestFailureKind.RateLimit, false, null)]
    [InlineData(429, """{"status":429,"message":"private"}""", PluginRequestFailureKind.RateLimit, true, null)]
    [InlineData(400, """{"status":400,"code":"invalid_audio","message":"private"}""", PluginRequestFailureKind.InvalidRequest, false, "invalid_audio")]
    [InlineData(400, """{"code":"has spaces and private text"}""", PluginRequestFailureKind.InvalidRequest, false, null)]
    [InlineData(413, "<html>private</html>", PluginRequestFailureKind.RequestTooLarge, false, null)]
    [InlineData(503, """{"status":503,"code":"upstream_unavailable","message":"private"}""", PluginRequestFailureKind.ServerError, true, "upstream_unavailable")]
    [InlineData(502, "<html>private</html>", PluginRequestFailureKind.ServerError, true, null)]
    public async Task RejectedRequestsReportTheKindAndFishAudiosCodeOnly(int status, string response, PluginRequestFailureKind kind, bool transient, string? code)
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(response, (HttpStatusCode)status)));
        await plugin.ActivateAsync(Host());
        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(Wav(0.1), "de", false, null, default));
        Assert.Equal(kind, ex.FailureKind); Assert.Equal(status, ex.HttpStatusCode); Assert.Equal(transient, ex.IsTransient);
        Assert.DoesNotContain("private", ex.Message);
        if (code is null) Assert.DoesNotContain("(", ex.Message); else Assert.Contains($"({code})", ex.Message);
        if (status == 402) Assert.Contains("no API credit", ex.Message);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"text":5}""")]
    [InlineData("[]")]
    [InlineData("not json")]
    public async Task AResponseWithoutTextIsIncomplete(string response)
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(response)));
        await plugin.ActivateAsync(Host());
        var ex = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(Wav(0.1), "de", false, null, default));
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, ex.FailureKind);
    }

    [Fact]
    public async Task RecordingsNeedAKeyAudioAndNoTranslation()
    {
        using var plugin = Offline(); var host = new TestPluginHostServices(); await plugin.ActivateAsync(host);
        Assert.False(plugin.IsConfigured);
        Assert.Equal(PluginRequestFailureKind.Configuration,
            (await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(Wav(0.1), "de", false, null, default))).FailureKind);
        await plugin.SetApiKeyAsync("key");
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.TranscribeAsync(Wav(0.1), "de", true, null, default));
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.TranscribeAsync([], "de", false, null, default));
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(401, PluginRequestFailureKind.Authentication)]
    [InlineData(503, PluginRequestFailureKind.ServerError)]
    public async Task KeyCheckReadsTheApiCreditWithoutAudio(int status, PluginRequestFailureKind? failure)
    {
        HttpRequestMessage? sent = null;
        using var plugin = Plugin((request, _) =>
        {
            sent = request;
            return Task.FromResult(Json("""{"_id":"x","credit":"0.9","available_credit":"0.9","has_credit":true}""", (HttpStatusCode)status));
        });
        var host = Host(); await plugin.ActivateAsync(host);
        var check = plugin.ExecuteProfileActionAsync("fish-audio", "checkConnection", new Dictionary<string, string>(), " draft-key ", default);
        if (failure is null) Assert.Equal("Connection verified. No changes saved.", (await check).Message);
        else Assert.Equal(failure, (await Assert.ThrowsAsync<PluginRequestException>(() => check)).FailureKind);
        Assert.Equal(HttpMethod.Get, sent!.Method); Assert.Equal(FishAudioPlugin.CreditUrl, sent.RequestUri!.ToString());
        Assert.Equal("Bearer draft-key", sent.Headers.Authorization!.ToString()); Assert.Null(sent.Content);
        // The check saves nothing.
        Assert.Equal("fixture-key", host.Secrets["api-key"]); Assert.Single(host.Secrets);

        // Without a draft key the saved key is checked.
        sent = null;
        if (failure is null) await plugin.ValidateConfigurationAsync(default); else await Assert.ThrowsAsync<PluginRequestException>(() => plugin.ValidateConfigurationAsync(default));
        Assert.Equal("Bearer fixture-key", sent!.Headers.Authorization!.ToString());
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.ExecuteProfileActionAsync("fish-audio", "other", new Dictionary<string, string>(), null, default));
    }

    [Fact]
    public async Task SettingsSaveTheModeAndKeyTogether()
    {
        using var plugin = Offline(); var host = Host(); await plugin.ActivateAsync(host);
        await plugin.SaveProfileSettingsAsync("fish-audio", new Dictionary<string, string> { ["transcriptionMode"] = "batch" }, "new-key", default);
        Assert.Equal(FishAudioModes.Batch, plugin.Mode); Assert.False(plugin.SupportsStreaming);
        var secret = Assert.Single(host.Secrets); Assert.Equal("new-key", secret.Value); Assert.StartsWith("api-key-", secret.Key);

        using var restarted = Offline(); await restarted.ActivateAsync(host);
        Assert.False(restarted.SupportsStreaming); Assert.True(restarted.IsConfigured);
        Assert.Equal("batch", restarted.TextSettings.Single(s => s.Id == "transcriptionMode").Value);

        await Assert.ThrowsAsync<ArgumentException>(() => restarted.SaveTextSettingAsync("transcriptionMode", "async", default));
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.SaveTextSettingAsync("selectedModel", "transcribe-1", default));
        await Assert.ThrowsAsync<ArgumentException>(() => restarted.SaveProfileSettingsAsync("other", new Dictionary<string, string>(), null, default));
        await restarted.SaveTextSettingAsync("configurationProfile", "fish-audio", default);
        await restarted.SaveTextSettingAsync("transcriptionMode", "live", default);
        Assert.True(restarted.SupportsStreaming); Assert.Equal("new-key", Assert.Single(host.Secrets).Value);

        await restarted.SetApiKeyAsync("");
        Assert.Empty(host.Secrets); Assert.False(restarted.IsConfigured);
        await Assert.ThrowsAsync<PluginRequestException>(() => restarted.TranscribeAsync(Wav(0.1), "en", false, null, default));
    }

    [Fact]
    public async Task AnUnknownSavedModeBecomesLive()
    {
        using var plugin = Offline(); var host = Host();
        host.SetSetting("configuration", new { Mode = "turbo", SecretName = "api-key" });
        await plugin.ActivateAsync(host);
        Assert.Equal(FishAudioModes.Live, plugin.Mode); Assert.True(plugin.IsConfigured);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSettingsWriteKeepsThePreviousConfigurationAndKey(bool failSecretStore)
    {
        using var plugin = Offline(); var host = Host(); await plugin.ActivateAsync(host);
        if (failSecretStore) host.FailWrites = true; else host.FailSettings = true;
        await Assert.ThrowsAsync<IOException>(() => plugin.SaveProfileSettingsAsync("fish-audio",
            new Dictionary<string, string> { ["transcriptionMode"] = "batch" }, "new-key", default));
        Assert.Equal(FishAudioModes.Live, plugin.Mode); Assert.Equal("fixture-key", Assert.Single(host.Secrets).Value);
    }

    [Fact]
    public async Task OnlyTheLiveModeStreamsDictationsWithHintsAndTerms()
    {
        var opened = new List<FishAudioStreamRequest>(); string? key = null;
        using var plugin = Plugin((_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"),
            (k, request, _) => { key = k; opened.Add(request); return Task.FromException<IStreamingSession>(new IOException("fixture")); });
        await plugin.ActivateAsync(Host());
        // A term too long for a live session needs the complete recording, so no session opens with a shortened list.
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.StartStreamingWithLanguageHintsAndPromptAsync(["de"],
            PluginDictionaryTerms.CreateStructuredPrompt(["TypeWhisper", new string('x', 40)]), default));
        Assert.Empty(opened);
        await Assert.ThrowsAsync<IOException>(() => plugin.StartStreamingWithLanguageHintsAndPromptAsync([" ", "de-DE", "xx", "de", "en"],
            PluginDictionaryTerms.CreateStructuredPrompt(["TypeWhisper", new string('x', 32)]), default));
        Assert.Equal("fixture-key", key);
        Assert.Equal(["de", "en"], opened[0].LanguageHints); Assert.Null(opened[0].PinnedLanguage);
        Assert.Equal(["TypeWhisper", new string('x', 32)], opened[0].Terms);

        await Assert.ThrowsAsync<IOException>(() => plugin.StartStreamingAsync("auto", default));
        Assert.Empty(opened[1].LanguageHints); Assert.Empty(opened[1].Terms);
        await Assert.ThrowsAsync<IOException>(() => plugin.StartStreamingAsync("fr-FR", default));
        Assert.Equal("fr", opened[2].PinnedLanguage);

        await plugin.SaveTextSettingAsync("transcriptionMode", "batch", default);
        Assert.False(plugin.SupportsStreaming); Assert.False(plugin.SupportsStreamingForPrompt(null));
        Assert.False(plugin.SupportsStreamingPreviewForPrompt(new string('a', 33)));
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.StartStreamingAsync("fr", default));
        Assert.Equal(3, opened.Count);
    }

    [Fact]
    public async Task RefusedLiveSettingsRetryOnceWithoutTerms()
    {
        var opened = new List<FishAudioStreamRequest>();
        using var plugin = Plugin((_, _) => throw new Xunit.Sdk.XunitException("Unexpected network call"),
            (_, request, _) =>
            {
                opened.Add(request);
                return Task.FromException<IStreamingSession>(new FishAudioConfigRejectedException());
            });
        await plugin.ActivateAsync(Host());
        await Assert.ThrowsAsync<FishAudioConfigRejectedException>(() => plugin.StartStreamingWithLanguageHintsAndPromptAsync(["de"], "TypeWhisper", default));
        Assert.Equal(2, opened.Count); Assert.Equal(["TypeWhisper"], opened[0].Terms); Assert.Empty(opened[1].Terms);
        Assert.Equal(["de"], opened[1].LanguageHints);

        // Without terms there is nothing to leave out.
        opened.Clear();
        await Assert.ThrowsAsync<FishAudioConfigRejectedException>(() => plugin.StartStreamingAsync("de", default));
        Assert.Single(opened);
    }
}
