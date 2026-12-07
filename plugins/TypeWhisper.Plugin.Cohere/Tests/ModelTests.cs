using System.Net;
using System.Text.Json;
using TypeWhisper.Plugin.Cohere;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;

public sealed partial class ProviderTests
{
    private const string Transcribe2 = "cohere-transcribe-2.0";
    private const string Transcribe2Nano = "cohere-transcribe-2.0-nano";
    private const string Transcribe032026 = "cohere-transcribe-03-2026";

    [Fact]
    public async Task ModelCatalogListsTranscribe2FirstAndUsesItByDefault()
    {
        using var plugin = new CoherePlugin(); await plugin.ActivateAsync(new Host());
        Assert.Equal(new[] { Transcribe2, Transcribe2Nano, Transcribe032026 }, plugin.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(new[] { "Cohere Transcribe 2", "Cohere Transcribe 2 Nano", "Cohere Transcribe 03-2026" },
            plugin.TranscriptionModels.Select(m => m.DisplayName));
        Assert.Equal(Transcribe2, Assert.Single(plugin.TranscriptionModels, m => m.IsRecommended).Id);
        Assert.All(plugin.TranscriptionModels, m => Assert.Equal(plugin.SupportedLanguages, m.LanguageCodes));
        Assert.Equal(new[] { "ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh" }, plugin.SupportedLanguages);
        Assert.Equal(Transcribe2, plugin.SelectedModelId);
    }

    [Theory]
    [InlineData(null, Transcribe2)]
    [InlineData("", Transcribe2)]
    [InlineData("cohere-transcribe", Transcribe2)]
    [InlineData("TRANSCRIBE-2.0", Transcribe2)]
    [InlineData(Transcribe2Nano, Transcribe2Nano)]
    [InlineData(Transcribe032026, Transcribe032026)]
    public async Task SavedModelIdResolvesToAKnownModel(string? saved, string expected)
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host); await Configure(plugin);
        if (saved is not null) Restore(host, new() { ["model"] = saved });
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(expected, plugin.SelectedModelId);
        Assert.Equal(expected, plugin.TextSettings.Single(s => s.Id == "model").Value);
    }

    [Fact]
    public async Task ModelPickerPersistsTheChoiceAndRejectsUnknownModels()
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host); await Configure(plugin);
        var picker = plugin.TextSettings.Single(s => s.Id == "model");
        Assert.Equal(PluginSettingsSection.Transcription, picker.Section);
        Assert.Equal(plugin.TranscriptionModels.Select(m => (m.Id, m.DisplayName)), picker.Choices.Select(c => (c.Value, c.Title)));
        Assert.Equal("model", plugin.TextSettings.Single(s => s.Id == "language").VisibleWhen!.SettingId);
        Assert.Equal(new[] { Transcribe032026 }, plugin.TextSettings.Single(s => s.Id == "language").VisibleWhen!.Values);

        await plugin.SaveTextSettingAsync("model", Transcribe2Nano, default);
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.SaveTextSettingAsync("model", "whisper-1", default));
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(Transcribe2Nano, plugin.SelectedModelId);
        Assert.Equal(Transcribe2Nano, host.Settings["configuration"].GetProperty("Values").GetProperty("model").GetString());
    }

    [Theory]
    [InlineData(Transcribe2, "de", "de")]
    [InlineData(Transcribe2, "pt-BR", "pt")]
    [InlineData(Transcribe2, "auto", "auto")]
    [InlineData(Transcribe2, null, "auto")]
    [InlineData(Transcribe2Nano, "zh_Hans", "zh")]
    [InlineData(Transcribe2Nano, "Auto", "auto")]
    [InlineData(Transcribe032026, "en", "en")]
    [InlineData(Transcribe032026, "auto", "it")]
    [InlineData(Transcribe032026, null, "it")]
    public async Task LanguageFieldFollowsTheModel(string model, string? requested, string expected)
    {
        List<(string Name, string? Value)>? fields = null;
        using var http = new HttpClient(new Handler((request, _) => { fields = Fields(request); return Json("""{"text":"fixture"}"""); }));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        await plugin.SaveTextSettingAsync("language", "it", default); await plugin.SelectModelAsync(model, default);
        await plugin.TranscribeAsync(Audio(), requested, false, null, default);
        Assert.Equal(expected, fields!.Single(f => f.Name == "language").Value);
        Assert.Equal(model, fields!.Single(f => f.Name == "model").Value);
    }

    [Theory]
    [InlineData(Transcribe2, "ru")]
    [InlineData(Transcribe2Nano, "xx")]
    [InlineData(Transcribe032026, "ru")]
    public async Task UnsupportedExplicitLanguageFailsBeforeHttp(string model, string language)
    {
        using var http = new HttpClient(new Handler((_, _) => throw new Xunit.Sdk.XunitException("Unexpected HTTP request")));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        await plugin.SelectModelAsync(model, default);
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.TranscribeAsync(Audio(), language, false, null, default));
    }

    [Theory]
    [InlineData(Transcribe2)]
    [InlineData(Transcribe2Nano)]
    public async Task DetectingModelsIgnoreAnInvalidSavedFallbackLanguage(string model)
    {
        List<(string Name, string? Value)>? fields = null;
        using var http = new HttpClient(new Handler((request, _) => { fields = Fields(request); return Json("""{"text":"Hallo"}"""); }));
        var host = new Host(); using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(host); await Configure(plugin);
        Restore(host, new() { ["model"] = model, ["language"] = "xx" });
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal("Hallo", (await plugin.TranscribeAsync(Audio(), "auto", false, null, default)).Text);
        Assert.Equal("auto", fields!.Single(f => f.Name == "language").Value);
    }

    [Fact]
    public async Task SavedLanguageErrorNamesTheDetectingModels()
    {
        using var http = new HttpClient(new Handler((_, _) => throw new Xunit.Sdk.XunitException("Unexpected HTTP request")));
        var host = new Host(); using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(host); await Configure(plugin);
        Restore(host, new() { ["model"] = Transcribe032026, ["language"] = "xx" });
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(Audio(), null, false, null, default));
        Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
        // The test host speaks German; both texts name the two detecting models.
        Assert.Contains("Cohere Transcribe 2 bzw. 2 Nano", error.Message);
    }

    [Theory]
    [InlineData(Transcribe2, true)]
    [InlineData(Transcribe2Nano, true)]
    [InlineData(Transcribe032026, false)]
    public async Task WordTimeFieldsAreSentOnlyForTranscribe2Models(string model, bool wordTimes)
    {
        List<(string Name, string? Value)>? fields = null; string? body = null;
        using var http = new HttpClient(new Handler((request, content) => { fields = Fields(request); body = content; return Json("""{"text":"Hallo"}"""); }));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        await plugin.SelectModelAsync(model, default);
        await plugin.TranscribeAsync(Audio(), "de", false, null, default);
        var expected = wordTimes
            ? new (string, string?)[] { ("model", model), ("language", "de"), ("transcript_mode", "clean"), ("response_format", "verbose_json"), ("timestamp_granularities[]", "word"), ("file", null) }
            : new (string, string?)[] { ("model", model), ("language", "de"), ("file", null) };
        Assert.Equal(expected, fields!);
        if (!wordTimes) { Assert.DoesNotContain("verbose_json", body); Assert.DoesNotContain("timestamp_granularities", body); Assert.DoesNotContain("transcript_mode", body); }
    }

    [Theory]
    [InlineData(Transcribe2, "auto", "auto", "clean")]
    [InlineData(Transcribe2, null, "auto", "clean")]
    [InlineData(Transcribe2, "de", "de", "clean")]
    [InlineData(Transcribe2Nano, "auto", "auto", "clean")]
    [InlineData(Transcribe2Nano, "de", "de", "clean")]
    [InlineData(Transcribe032026, "auto", "it", null)]
    [InlineData(Transcribe032026, "de", "de", null)]
    public async Task CleanTranscriptModeIsSentOnlyForTranscribe2Models(string model, string? requested, string language, string? mode)
    {
        List<(string Name, string? Value)>? fields = null; string? body = null;
        using var http = new HttpClient(new Handler((request, content) => { fields = Fields(request); body = content; return Json("""{"text":"Hallo"}"""); }));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        await plugin.SaveTextSettingAsync("language", "it", default); await plugin.SelectModelAsync(model, default);
        await plugin.TranscribeAsync(Audio(), requested, false, null, default);
        Assert.Equal(language, fields!.Single(f => f.Name == "language").Value);
        if (mode is null) { Assert.DoesNotContain(fields!, f => f.Name == "transcript_mode"); Assert.DoesNotContain("transcript_mode", body); }
        else Assert.Equal(mode, fields!.Single(f => f.Name == "transcript_mode").Value);
    }

    [Theory]
    [InlineData(Transcribe2)]
    [InlineData(Transcribe2Nano)]
    public void FormFieldsWithAndWithoutWordTimes(string model)
    {
        Assert.Equal(new (string, string)[] { ("model", model), ("language", "auto"), ("transcript_mode", "clean"), ("response_format", "verbose_json"), ("timestamp_granularities[]", "word") },
            ProviderConnection.TranscriptionFields(model, "auto", wordTimestamps: true));
        Assert.Equal(new (string, string)[] { ("model", model), ("language", "de"), ("transcript_mode", "clean") },
            ProviderConnection.TranscriptionFields(model, "de", wordTimestamps: false));
        Assert.Equal(new (string, string)[] { ("model", Transcribe032026), ("language", "de") },
            ProviderConnection.TranscriptionFields(Transcribe032026, "de", wordTimestamps: false));
        Assert.Equal(new (string, string)[] { ("model", Transcribe032026), ("language", "de"), ("response_format", "verbose_json"), ("timestamp_granularities[]", "word") },
            ProviderConnection.TranscriptionFields(Transcribe032026, "de", wordTimestamps: true));
    }

    [Fact]
    public async Task VerboseJsonAnswerBecomesTextLanguageDurationAndWordTimes()
    {
        using var http = new HttpClient(new Handler((_, _) => Json("""
            {"duration":"3.779","language":"de","text":" Künstliche Intelligenz ","segments":[],
             "words":[{"word":"Künstliche","start":0.08,"end":0.64},{"word":"Intelligenz","start":0.7,"end":1.36}]}
            """)));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        var result = await plugin.TranscribeAsync(Audio(), "de", false, null, default);
        Assert.Equal("Künstliche Intelligenz", result.Text);
        Assert.Equal("de", result.DetectedLanguage);
        Assert.Equal(3.779, result.DurationSeconds);
        Assert.Empty(result.Segments);
        Assert.Equal(new[] { new VocabularyTokenTiming("Künstliche", 0.08, 0.64), new VocabularyTokenTiming("Intelligenz", 0.7, 1.36) }, result.TokenTimings);
    }

    [Theory]
    [InlineData("""{"text":"Hallo","duration":"1.2","segments":[],"words":[]}""")]
    [InlineData("""{"text":"Hallo","language":"","words":[]}""")]
    [InlineData("""{"text":"Hallo","language":"auto"}""")]
    public async Task AutomaticLanguageReportsNoDetectedLanguage(string answer)
    {
        using var http = new HttpClient(new Handler((_, _) => Json(answer)));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        var result = await plugin.TranscribeAsync(Audio(), "auto", false, null, default);
        Assert.Equal("Hallo", result.Text);
        Assert.Null(result.DetectedLanguage);
    }

    [Theory]
    [InlineData("""{"text":"Hallo"}""")]
    [InlineData("""{"text":"Hallo","words":null}""")]
    [InlineData("""{"text":"Hallo","words":{"word":"Hallo"}}""")]
    public async Task AnswerWithoutWordsHasNoWordTimes(string answer)
    {
        using var http = new HttpClient(new Handler((_, _) => Json(answer)));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        var result = await plugin.TranscribeAsync(Audio(), "de", false, null, default);
        Assert.Equal("Hallo", result.Text);
        Assert.Empty(result.TokenTimings);
        Assert.Equal(0, result.DurationSeconds);
    }

    [Fact]
    public void MalformedWordsAreSkippedAndValidWordsKept()
    {
        using var document = JsonDocument.Parse("""
            {"text":"a b","words":[
              {"word":"a","start":0.1,"end":0.4},
              {"word":"","start":0.4,"end":0.5},
              {"word":"missing-end","start":0.5},
              {"word":"negative","start":-1,"end":0.2},
              {"word":"backwards","start":0.9,"end":0.6},
              {"word":7,"start":1.0,"end":1.1},
              "b",
              {"word":"b","start":"1.2","end":1.5}]}
            """);
        Assert.Equal(new[] { new VocabularyTokenTiming("a", 0.1, 0.4), new VocabularyTokenTiming("b", 1.2, 1.5) },
            ProviderConnection.Words(document.RootElement));
    }

    [Fact]
    public async Task SplitUploadsOffsetTheWordTimesOfLaterParts()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((_, _) => ++calls switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge) { Content = new StringContent("{}") },
            2 => Json("""{"text":"Eins","words":[{"word":"Eins","start":0.5,"end":1.0}]}"""),
            _ => Json("""{"text":"Zwei","words":[{"word":"Zwei","start":0.25,"end":0.75}]}""")
        }));
        using var plugin = new CoherePlugin(http); await plugin.ActivateAsync(new Host()); await Configure(plugin);
        // Four seconds without a quiet window split in the middle, so the second upload starts at 2 s.
        var samples = Enumerable.Repeat(0.1f, 64_000).ToArray();
        var result = await LanguageHintTranscription.DecodeAsync(plugin, samples, Audio, "de", [], false, default);
        Assert.Equal(3, calls);
        Assert.Equal("Eins Zwei", result.Text);
        Assert.Equal(new[] { new VocabularyTokenTiming("Eins", 0.5, 1.0), new VocabularyTokenTiming("Zwei", 2.25, 2.75) }, result.TokenTimings);
    }

    // Values as this version saves them: with the marker of the 1.2.0 model migration.
    private static void Restore(Host host, Dictionary<string, string> values) =>
        RestoreFromOlderVersion(host, new(values) { [ProviderConnection.ModelMigrationKey] = ProviderConnection.ModelMigrationVersion });

    // Values as a version before 1.2.0 saved them, keeping the saved key reference.
    private static void RestoreFromOlderVersion(Host host, Dictionary<string, string> values)
    {
        var configuration = host.Settings["configuration"].Deserialize<ProviderConnection.Configuration>()!;
        host.Settings["configuration"] = JsonSerializer.SerializeToElement(configuration with { Values = values });
    }

    private static List<(string Name, string? Value)> Fields(HttpRequestMessage request) =>
        Assert.IsType<MultipartFormDataContent>(request.Content).Select(part => (part.Headers.ContentDisposition!.Name!.Trim('"'),
            part is StringContent ? part.ReadAsStringAsync().GetAwaiter().GetResult() : (string?)null)).ToList();
}
