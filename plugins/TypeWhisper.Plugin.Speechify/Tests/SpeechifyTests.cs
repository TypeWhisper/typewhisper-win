using System.Buffers.Binary;
using System.Text.Json;
using TypeWhisper.Plugin.Speechify;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

public partial class SpeechifyTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static async Task<(SpeechifyPlugin Plugin, TestPluginHostServices Host)> ActivatedAsync(FakeSpeechifyServer server,
        Func<Func<CancellationToken, Task<SpeechifyField?>>?>? fieldReader = null, string? key = "key")
    {
        var plugin = new SpeechifyPlugin(server.ConnectAsync, fieldReader ?? (() => null));
        var host = new TestPluginHostServices();
        if (key is not null) host.Secrets["api-key"] = key;
        await plugin.ActivateAsync(host);
        return (plugin, host);
    }

    private static byte[] Wav(int samples, int sampleRate = 16_000, bool openSize = false)
    {
        var wav = new byte[44 + samples * 2];
        "RIFF"u8.CopyTo(wav); "WAVE"u8.CopyTo(wav.AsSpan(8)); "fmt "u8.CopyTo(wav.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1); BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), sampleRate); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2); BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), openSize ? -1 : samples * 2);
        for (var i = 44; i < wav.Length; i++) wav[i] = (byte)i;
        return wav;
    }

    private static JsonElement Context(FakeSocket socket) =>
        JsonDocument.Parse(socket.SentText.Single(text => FakeSpeechifyServer.Type(text) == "input.context")).RootElement.GetProperty("context");

    // Dictation

    [Fact]
    public async Task ADictationSendsTheContextAfterItStartedThenAudioAndReturnsTextAndTranscript()
    {
        var server = new FakeSpeechifyServer { StartsDictations = false };
        var open = SpeechifyDictation.OpenAsync(ct => server.ConnectAsync("key", "formal", ct),
            _ => Task.FromResult(SpeechifyContext.Message(["TypeWhisper"], null)));
        await Task.Delay(50);
        Assert.False(open.IsCompleted);
        Assert.True(server.Sockets.TryPeek(out var socket));
        Assert.Empty(socket!.SentText);
        socket.Server(FakeSpeechifyServer.Event("dictation.started"));
        await using var dictation = await open.WaitAsync(Wait);
        Assert.Equal(["TypeWhisper"], Context(socket).GetProperty("dictionary").EnumerateArray().Select(term => term.GetString()));

        var audio = Enumerable.Range(0, 10_000).Select(i => (byte)i).ToArray();
        await dictation.SendAudioAsync(audio, 4_000, default);
        Assert.Equal([4_000, 4_000, 2_000], socket.SentAudio.Select(frame => frame.Length));
        Assert.Equal(audio, socket.Audio);
        Assert.Equal(10_000 / 2.0 / 16_000, dictation.SentSeconds);

        var result = await dictation.FinishAsync(Wait, default);
        Assert.Equal("input.close", FakeSpeechifyServer.Type(socket.SentText.Last()));
        Assert.Equal("Formatted text.", result.Output(verbatim: false));
        Assert.Equal("um formatted text", result.Output(verbatim: true));
        Assert.True(socket.Aborted);
    }

    [Fact]
    public async Task FramesNeverExceedSpeechifysLimit()
    {
        var server = new FakeSpeechifyServer();
        await using var dictation = await SpeechifyDictation.OpenAsync(ct => server.ConnectAsync("key", "formal", ct), _ => Task.FromResult<string?>(null));
        await dictation.SendAudioAsync(new byte[SpeechifyDictation.MaximumFrameBytes * 2 + 10], int.MaxValue, default);
        server.Sockets.TryPeek(out var socket);
        Assert.Equal([SpeechifyDictation.MaximumFrameBytes, SpeechifyDictation.MaximumFrameBytes, 10], socket!.SentAudio.Select(frame => frame.Length));
        Assert.Empty(socket.SentText);
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("session_limit")]
    public async Task ADictationThatSpeechifyEndsBeforeTheCloseFails(string reason)
    {
        var server = new FakeSpeechifyServer();
        await using var dictation = await SpeechifyDictation.OpenAsync(ct => server.ConnectAsync("key", "formal", ct), _ => Task.FromResult<string?>(null));
        server.Sockets.TryPeek(out var socket);
        socket!.Server(FakeSpeechifyServer.Done("partial", "partial", reason));
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => dictation.FinishAsync(Wait, default));
        Assert.Contains(reason, failure.Message);
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, failure.FailureKind);
        await Assert.ThrowsAsync<PluginRequestException>(() => dictation.SendAudioAsync(new byte[2], 2, default));
    }

    [Fact]
    public async Task ADoneWithAnotherReasonAfterTheCloseFailsToo()
    {
        var server = new FakeSpeechifyServer { OnText = (_, text) => FakeSpeechifyServer.Type(text) == "input.close" ? [FakeSpeechifyServer.Done("a", "a", "shutdown")] : [] };
        await using var dictation = await SpeechifyDictation.OpenAsync(ct => server.ConnectAsync("key", "formal", ct), _ => Task.FromResult<string?>(null));
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => dictation.FinishAsync(Wait, default));
        Assert.Contains("shutdown", failure.Message);
        // Whatever is sent afterwards names the same reason.
        failure = await Assert.ThrowsAsync<PluginRequestException>(() => dictation.SendAudioAsync(new byte[2], 2, default));
        Assert.Contains("shutdown", failure.Message);
    }

    [Fact]
    public async Task ADictationThatEndsWhileTheCloseWaitsToBeSentNamesItsReason()
    {
        var server = new FakeSpeechifyServer();
        await using var dictation = await SpeechifyDictation.OpenAsync(ct => server.ConnectAsync("key", "formal", ct), _ => Task.FromResult<string?>(null));
        server.Sockets.TryPeek(out var socket);
        // The close waits behind the last audio while Speechify ends the dictation and closes the socket.
        socket!.HoldsAudio = true;
        using var audio = new CancellationTokenSource();
        var sending = dictation.SendAudioAsync(new byte[2], 2, audio.Token);
        var finishing = dictation.FinishAsync(Wait, default);
        dictation.Handle(FakeSpeechifyServer.Done("partial", "partial", "idle"));
        socket.Abort();
        audio.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => finishing);
        Assert.Contains("idle", failure.Message);
        Assert.Equal(PluginRequestFailureKind.OutputIncomplete, failure.FailureKind);
    }

    [Theory]
    [InlineData("unauthorized", PluginRequestFailureKind.Authentication, false)]
    [InlineData("insufficient_scope", PluginRequestFailureKind.Permission, false)]
    [InlineData("payment_required", PluginRequestFailureKind.RateLimit, false)]
    [InlineData("concurrency_limit_reached", PluginRequestFailureKind.RateLimit, true)]
    [InlineData("internal_error", PluginRequestFailureKind.ServerError, true)]
    [InlineData("invalid_context", PluginRequestFailureKind.InvalidRequest, false)]
    public async Task DictationErrorsKeepTheirCodeButNotSpeechifysMessage(string code, PluginRequestFailureKind kind, bool transient)
    {
        var server = new FakeSpeechifyServer { StartsDictations = false };
        var open = SpeechifyDictation.OpenAsync(ct => server.ConnectAsync("key", "formal", ct), _ => Task.FromResult<string?>(null));
        await Task.Delay(20);
        server.Sockets.TryPeek(out var socket);
        socket!.Server(FakeSpeechifyServer.Error(code));
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => open.WaitAsync(Wait));
        Assert.Equal(kind, failure.FailureKind);
        Assert.Equal(transient, failure.IsTransient);
        Assert.DoesNotContain("private", failure.Message);
        if (kind == PluginRequestFailureKind.InvalidRequest) Assert.Contains(code, failure.Message);
        Assert.True(socket.Aborted);
    }

    [Theory]
    [InlineData(401, PluginRequestFailureKind.Authentication)]
    [InlineData(402, PluginRequestFailureKind.RateLimit)]
    [InlineData(403, PluginRequestFailureKind.Permission)]
    [InlineData(429, PluginRequestFailureKind.RateLimit)]
    [InlineData(503, PluginRequestFailureKind.ServerError)]
    [InlineData(400, PluginRequestFailureKind.InvalidRequest)]
    public void RefusedUpgradesMapToFailureKinds(int status, PluginRequestFailureKind kind)
    {
        var failure = SpeechifyErrors.FromStatus(status);
        Assert.Equal(kind, failure.FailureKind);
        Assert.Equal(status, failure.HttpStatusCode);
        Assert.Equal(status is 429 or 503, failure.IsTransient);
    }

    [Fact]
    public async Task ADictationThatNeverStartsTimesOut()
    {
        var server = new FakeSpeechifyServer { StartsDictations = false };
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => SpeechifyDictation.OpenAsync(
            ct => server.ConnectAsync("key", "formal", ct), _ => Task.FromResult<string?>(null), startTimeout: TimeSpan.FromMilliseconds(100)));
        Assert.Equal(PluginRequestFailureKind.Timeout, failure.FailureKind);
        server.Sockets.TryPeek(out var socket);
        Assert.True(socket!.Aborted);
    }

    [Fact]
    public async Task AClosedSocketFailsTheDictation()
    {
        var server = new FakeSpeechifyServer { OnText = (_, _) => [] };
        await using var dictation = await SpeechifyDictation.OpenAsync(ct => server.ConnectAsync("key", "formal", ct), _ => Task.FromResult<string?>(null));
        server.Sockets.TryPeek(out var socket);
        socket!.Close();
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => dictation.FinishAsync(Wait, default));
        Assert.Equal(PluginRequestFailureKind.Network, failure.FailureKind);
    }

    // Context

    [Fact]
    public void TheContextCarriesTermsAppFieldTypeAndTheTextNearestTheCursor()
    {
        var before = "x" + new string('b', 1_998) + "\U0001F600";
        var after = new string('a', 1_999) + "\U0001F600" + "rest";
        var field = new SpeechifyField("Microsoft Outlook", "OUTLOOK", false, before, after);
        var message = JsonDocument.Parse(SpeechifyContext.Message(["Homer"], field)!).RootElement;
        Assert.Equal("input.context", message.GetProperty("type").GetString());
        var context = message.GetProperty("context");
        Assert.Equal("Homer", context.GetProperty("dictionary")[0].GetString());
        Assert.Equal("Microsoft Outlook", context.GetProperty("app_name").GetString());
        Assert.Equal("email", context.GetProperty("field_type").GetString());
        // The 2,000 characters nearest the cursor, without half a surrogate pair.
        Assert.Equal(new string('b', 1_998) + "\U0001F600", context.GetProperty("before_cursor").GetString());
        Assert.Equal(new string('a', 1_999), context.GetProperty("after_cursor").GetString());
    }

    [Fact]
    public void AnEmptyContextSendsNothingAndAFieldWithoutTextSendsTheAppOnly()
    {
        Assert.Null(SpeechifyContext.Message([], null));
        var context = JsonDocument.Parse(SpeechifyContext.Message([], new(null, "Code", false, "", ""))!).RootElement.GetProperty("context");
        Assert.Equal("Code", context.GetProperty("app_name").GetString());
        Assert.Equal("code", context.GetProperty("field_type").GetString());
        Assert.False(context.TryGetProperty("before_cursor", out _));
        Assert.False(context.TryGetProperty("dictionary", out _));
    }

    [Theory]
    [InlineData("chrome", true, "search")]
    [InlineData("slack", false, "chat")]
    [InlineData("idea64", false, "code")]
    [InlineData("WINWORD", false, "document")]
    [InlineData("olk", false, "email")]
    [InlineData("chrome", false, null)]
    [InlineData(null, false, null)]
    public void FieldTypesComeFromTheFieldAndTheApp(string? process, bool search, string? expected) =>
        Assert.Equal(expected, SpeechifyContext.FieldType(new(null, process, search, "", "")));

    [Fact]
    public void TermsStayWithinTwoHundredOfAHundredCharacters()
    {
        var prompt = string.Join(", ", Enumerable.Range(0, 250).Select(i => "Term" + i).Append(new string('x', 101)));
        var terms = SpeechifyContext.Terms(prompt);
        Assert.Equal(200, terms.Count);
        Assert.All(terms, term => Assert.True(term.Length <= 100));
        Assert.Equal(["Alpha", "Beta Gamma"], SpeechifyContext.Terms(PluginDictionaryTerms.CreateStructuredPrompt(["Alpha", "Beta Gamma"])));
    }

    [Fact]
    public void WithoutAHostReaderThereIsNoField() => Assert.Null(SpeechifyContext.HostFieldReader());

    // Languages and audio

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("auto")]
    [InlineData("en")]
    [InlineData("en-GB")]
    [InlineData("de,en")]
    public void EnglishAndAutomaticDetectionPass(string? languages) =>
        SpeechifyPlugin.CheckLanguages(languages is null ? new string?[] { null } : languages.Split(',', StringSplitOptions.RemoveEmptyEntries));

    [Theory]
    [InlineData("de")]
    [InlineData("fr-FR")]
    public void AnotherLanguageFailsWithAMessageThatSaysWhy(string language)
    {
        var failure = Assert.Throws<PluginRequestException>(() => SpeechifyPlugin.CheckLanguages([language]));
        Assert.Equal(SpeechifyPlugin.EnglishOnly, failure.Message);
        Assert.False(failure.IsTransient);
    }

    [Fact]
    public void WavAudioBecomesItsSamples()
    {
        var wav = Wav(100);
        Assert.Equal(wav[44..], SpeechifyPlugin.Pcm16(wav));
        Assert.Equal(wav[44..], SpeechifyPlugin.Pcm16(Wav(100, openSize: true)));
        Assert.Throws<ArgumentException>(() => SpeechifyPlugin.Pcm16(Wav(100, sampleRate: 44_100)));
        Assert.Throws<ArgumentException>(() => SpeechifyPlugin.Pcm16([1, 2, 3]));
    }

    // Finished audio

    [Theory]
    [InlineData(TranscriptionPurpose.Dictation, "formal", "Formatted text.")]
    [InlineData(TranscriptionPurpose.Verbatim, "formal", "um formatted text")]
    [InlineData(TranscriptionPurpose.Dictation, "verbatim", "um formatted text")]
    public async Task FinishedAudioGoesOverTheSocketAndDictationsGetTheFormattedText(TranscriptionPurpose purpose, string style, string expected)
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        await plugin.SaveTextSettingAsync(SpeechifyPlugin.StyleSetting, style, default);
        using var scope = TranscriptionRequestContext.Begin(purpose);
        var wav = Wav(16_000 * 5);
        var result = await plugin.TranscribeAsync(wav, "en", false, "TypeWhisper", default);
        Assert.Equal(expected, result.Text);
        Assert.Equal("en", result.DetectedLanguage);
        Assert.Equal(5, result.DurationSeconds, 3);
        var socket = Assert.Single(server.Sockets);
        Assert.Equal(("key", "formal"), Assert.Single(server.Connections));
        Assert.Equal(wav[44..], socket.Audio);
        Assert.Equal([SpeechifyPlugin.BatchFrameBytes, 16_000 * 2], socket.SentAudio.Select(frame => frame.Length));
        Assert.Equal(["input.context", "input.close"], socket.SentText.Select(FakeSpeechifyServer.Type));
    }

    [Fact]
    public async Task AudioLongerThanADictationTakesSeveral()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        using var scope = TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation);
        var result = await plugin.TranscribeAsync(Wav(16_000 * 300), null, false, null, default);
        Assert.Equal("Formatted text. Formatted text. 1", result.Text);
        Assert.Equal([270.0, 30.0], server.Sockets.Select(socket => socket.Audio.Length / 32_000.0));
        Assert.All(server.Sockets, socket => Assert.Equal(["input.close"], socket.SentText.Select(FakeSpeechifyServer.Type)));
    }

    [Fact]
    public async Task UnconfiguredTranslatedOrGermanRequestsFailBeforeConnecting()
    {
        var server = new FakeSpeechifyServer();
        var (unconfigured, _) = await ActivatedAsync(server, key: null);
        Assert.False(unconfigured.IsConfigured);
        Assert.Equal(PluginRequestFailureKind.Configuration,
            (await Assert.ThrowsAsync<PluginRequestException>(() => unconfigured.TranscribeAsync(Wav(10), null, false, null, default))).FailureKind);
        var (plugin, _) = await ActivatedAsync(server);
        await Assert.ThrowsAsync<NotSupportedException>(() => plugin.TranscribeAsync(Wav(10), null, true, null, default));
        await Assert.ThrowsAsync<PluginRequestException>(() => plugin.TranscribeAsync(Wav(10), "de", false, null, default));
        await Assert.ThrowsAsync<PluginRequestException>(() => plugin.StartStreamingWithLanguageHintsAndPromptAsync(["de"], null, default));
        Assert.Empty(server.Connections);
    }

    // Settings

    [Fact]
    public async Task SettingsSaveTheStyleAndTheFieldContextAndRejectOtherValues()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, host) = await ActivatedAsync(server);
        Assert.Equal("formal", plugin.Style);
        Assert.False(plugin.SendsFieldContext);
        Assert.Equal("off", plugin.TextSettings.Single(setting => setting.Id == SpeechifyPlugin.FieldContextSetting).Value);
        await plugin.SaveProfileSettingsAsync("speechify", new Dictionary<string, string>
        { [SpeechifyPlugin.StyleSetting] = "very_casual", [SpeechifyPlugin.FieldContextSetting] = "on" }, null, default);
        Assert.Equal("very_casual", plugin.Style);
        Assert.True(plugin.SendsFieldContext);
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.SaveTextSettingAsync(SpeechifyPlugin.StyleSetting, "loud", default));
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.SaveTextSettingAsync(SpeechifyPlugin.FieldContextSetting, "yes", default));
        Assert.Equal("very_casual", plugin.Style);

        var restarted = new SpeechifyPlugin(server.ConnectAsync, () => null);
        await restarted.ActivateAsync(host);
        Assert.Equal("very_casual", restarted.Style);
        Assert.True(restarted.SendsFieldContext);
        Assert.True(restarted.IsConfigured);
    }

    [Fact]
    public async Task TheConnectionCheckOpensADictationWithoutAudioAndSavesNothing()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, host) = await ActivatedAsync(server);
        var result = await plugin.ExecuteProfileActionAsync("speechify", "checkConnection", new Dictionary<string, string>(), "new-key", default);
        Assert.Equal("Connection verified. No changes saved.", result.Message);
        Assert.Equal(("new-key", "formal"), Assert.Single(server.Connections));
        var socket = Assert.Single(server.Sockets);
        Assert.Empty(socket.SentAudio);
        Assert.Empty(socket.SentText);
        Assert.True(socket.Aborted);
        Assert.Equal("key", host.Secrets["api-key"]);

        server.RefuseWith = 401;
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.ValidateConfigurationAsync(default));
        Assert.Equal(PluginRequestFailureKind.Authentication, failure.FailureKind);
    }

    [Fact]
    public async Task ANewKeyReplacesTheOldSecretAtOneCommitPoint()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, host) = await ActivatedAsync(server);
        await plugin.SaveProfileSettingsAsync("speechify", new Dictionary<string, string>(), "replacement", default);
        var secret = Assert.Single(host.Secrets);
        Assert.Equal("replacement", secret.Value);
        Assert.NotEqual("api-key", secret.Key);
        host.FailSettings = true;
        await Assert.ThrowsAsync<IOException>(() => plugin.SaveProfileSettingsAsync("speechify", new Dictionary<string, string>(), "third", default));
        Assert.Equal("replacement", Assert.Single(host.Secrets).Value);
        await plugin.TranscribeAsync(Wav(10), null, false, null, default);
        Assert.Equal("replacement", server.Connections.Last().Key);
    }
}
