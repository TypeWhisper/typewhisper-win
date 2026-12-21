using System.Text.Json;
using TypeWhisper.Plugin.Speechify;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

public partial class SpeechifyTests
{
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition did not hold in time.");
            await Task.Delay(10);
        }
    }

    private static byte[] Seconds(double seconds) => new byte[(int)(seconds * 16_000) * 2];

    [Fact]
    public async Task ALiveDictationShowsPartialsAndEndsWithOneFinalEvent()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        await using var session = await plugin.StartStreamingWithLanguageHintsAndPromptAsync(["en-US"], "TypeWhisper", default);
        var events = new List<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Add;
        var socket = Assert.Single(server.Sockets);
        Assert.Equal("TypeWhisper", Context(socket).GetProperty("dictionary")[0].GetString());

        await session.SendAudioAsync(new byte[1_000], default);
        await session.SendAudioAsync(new byte[3_000], default);
        // The second chunk completes a frame, and the frame carries everything buffered.
        await WaitUntilAsync(() => socket.Audio.Length == 4_000);
        socket.Server(FakeSpeechifyServer.Event("dictation.partial", ("text", " Hello ")));
        socket.Server(FakeSpeechifyServer.Event("dictation.partial", ("text", "Hello world")));
        await WaitUntilAsync(() => events.Count == 2);
        await session.FinalizeAsync(default);

        Assert.Equal(4_000, socket.Audio.Length);
        Assert.Equal(["Hello", "Hello world"], events.Where(e => !e.IsFinal).Select(e => e.Text));
        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("Formatted text.", final.Text);
        Assert.Equal("en", final.DetectedLanguage);
        Assert.Equal("input.close", FakeSpeechifyServer.Type(socket.SentText.Last()));
    }

    [Fact]
    public async Task WordForWordDictationsInsertTheTranscript()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        await plugin.SaveTextSettingAsync(SpeechifyPlugin.StyleSetting, "verbatim", default);
        await using var session = await plugin.StartStreamingAsync(null, default);
        var events = new List<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Add;
        await session.SendAudioAsync(new byte[3_200], default);
        await session.FinalizeAsync(default);
        Assert.Equal("um formatted text", Assert.Single(events, e => e.IsFinal).Text);
        Assert.Equal(("key", "formal"), Assert.Single(server.Connections));
    }

    [Fact]
    public async Task CasualStylesAskSpeechifyForThem()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        await plugin.SaveTextSettingAsync(SpeechifyPlugin.StyleSetting, "casual", default);
        await using var session = await plugin.StartStreamingAsync("en", default);
        Assert.Equal("casual", Assert.Single(server.Connections).Style);
        Assert.Equal("wss://api.speechify.ai/v1/audio/dictation/ws?input_format=pcm_16000&model=homer-1.0&formatting_style=very_casual",
            SpeechifyWebSocket.DictationUri("very_casual").ToString());
    }

    [Theory]
    [InlineData(0, 280, false, true)]
    [InlineData(280, 0, false, true)]
    [InlineData(250, 0, true, true)]
    [InlineData(250, 0, false, false)]
    [InlineData(200, 0, true, false)]
    public void ADictationMovesOnAtAPauseAfterFourMinutesAndAt440Anyway(double sent, double open, bool pause, bool expected) =>
        Assert.Equal(expected, SpeechifyStreamingSession.ShouldMoveOn(sent, TimeSpan.FromSeconds(open), pause));

    [Fact]
    public async Task ALongDictationMovesOnToANewDictationAndJoinsTheTexts()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        await using var session = await plugin.StartStreamingAsync(null, default);
        var events = new System.Collections.Concurrent.ConcurrentQueue<StreamingTranscriptEvent>();
        session.TranscriptReceived += events.Enqueue;
        var first = Assert.Single(server.Sockets);
        // 250 seconds in one-second chunks, then a pause Speechify reports.
        for (var i = 0; i < 250; i++) await session.SendAudioAsync(Seconds(1), default);
        await WaitUntilAsync(() => first.Audio.Length == 250 * 32_000);
        first.Server(FakeSpeechifyServer.Event("dictation.speech_ended"));
        // The receiver records the pause before the next audio arrives.
        await Task.Delay(100);
        await session.SendAudioAsync(Seconds(1), default);
        await WaitUntilAsync(() => server.Sockets.Count == 2);
        // The first dictation's final text shows in the preview while the second one runs.
        await WaitUntilAsync(() => events.Any(e => !e.IsFinal && e.Text == "Formatted text."));
        await session.SendAudioAsync(Seconds(2), default);
        await session.FinalizeAsync(default);

        var second = server.Sockets.Last();
        Assert.Equal(250 * 32_000, first.Audio.Length);
        Assert.Equal(3 * 32_000, second.Audio.Length);
        Assert.Equal("input.close", FakeSpeechifyServer.Type(first.SentText.Last()));
        Assert.Equal("Formatted text. Formatted text. 1", Assert.Single(events, e => e.IsFinal).Text);
    }

    [Fact]
    public async Task AFailedDictationFailsTheSessionSoTheHostTranscribesTheRecording()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        await using var session = await plugin.StartStreamingAsync(null, default);
        var socket = Assert.Single(server.Sockets);
        socket.Server(FakeSpeechifyServer.Error("internal_error"));
        // Audio sent before the error is read still goes out; the next audio after it fails the session.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            for (var i = 0; i < 200; i++) { await session.SendAudioAsync(Seconds(0.2), default); await Task.Delay(10); }
        });
        Assert.True(socket.Aborted);
        await Assert.ThrowsAnyAsync<Exception>(() => session.FinalizeAsync(default));
    }

    [Fact]
    public async Task AConnectionThatStopsTakingAudioFailsTheSession()
    {
        var server = new FakeSpeechifyServer();
        await using var session = await SpeechifyStreamingSession.StartAsync((onPartial, onSpeech, ct) => SpeechifyDictation.OpenAsync(
            token => server.ConnectAsync("key", "formal", token), _ => Task.FromResult<string?>(null), onPartial, onSpeech, ct: ct),
            verbatim: false, default, sendTimeout: TimeSpan.FromMilliseconds(200));
        var socket = Assert.Single(server.Sockets);
        socket.HoldsAudio = true;
        var failure = await Assert.ThrowsAsync<PluginRequestException>(async () =>
        {
            for (var i = 0; i < 300; i++) { await session.SendAudioAsync(Seconds(0.2), default); await Task.Delay(10); }
        });
        Assert.Equal("Speechify stopped accepting audio.", failure.Message);
        Assert.True(socket.Aborted);
    }

    [Fact]
    public async Task AnEarlierDictationThatFailsToFinishFailsTheSessionWhileTheRecordingGoesOn()
    {
        var server = new FakeSpeechifyServer
        {
            OnText = (socket, text) => FakeSpeechifyServer.Type(text) != "input.close" ? []
                : socket.Number == 0 ? [FakeSpeechifyServer.Error("internal_error")] : [FakeSpeechifyServer.Done("Second.", "second")]
        };
        var (plugin, _) = await ActivatedAsync(server);
        await using var session = await plugin.StartStreamingAsync(null, default);
        var first = Assert.Single(server.Sockets);
        for (var i = 0; i < 250; i++) await session.SendAudioAsync(Seconds(1), default);
        await WaitUntilAsync(() => first.Audio.Length == 250 * 32_000);
        first.Server(FakeSpeechifyServer.Event("dictation.speech_ended"));
        await Task.Delay(100);
        var failure = await Assert.ThrowsAsync<PluginRequestException>(async () =>
        {
            for (var i = 0; i < 300; i++) { await session.SendAudioAsync(Seconds(0.2), default); await Task.Delay(10); }
        });
        Assert.Equal(SpeechifyErrors.Unavailable, failure.Message);
        Assert.Equal(2, server.Sockets.Count);
        Assert.True(server.Sockets.Last().Aborted);
    }

    [Fact]
    public async Task DisposingAnOpenSessionClosesItsDictationAtOnce()
    {
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server);
        var session = await plugin.StartStreamingAsync(null, default);
        await session.SendAudioAsync(Seconds(0.5), default);
        await session.DisposeAsync();
        var socket = Assert.Single(server.Sockets);
        Assert.True(socket.Aborted);
        Assert.DoesNotContain(socket.SentText, text => FakeSpeechifyServer.Type(text) == "input.close");
        await Assert.ThrowsAsync<PluginRequestException>(() => session.SendAudioAsync(new byte[2], default));
    }

    [Fact]
    public async Task ARefusedStartFailsTheStreamingCall()
    {
        var server = new FakeSpeechifyServer { RefuseWith = 403 };
        var (plugin, _) = await ActivatedAsync(server);
        var failure = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.StartStreamingAsync(null, default));
        Assert.Equal(SpeechifyErrors.NoAccess, failure.Message);
    }

    // Field context

    [Fact]
    public async Task TheFieldGoesAlongOnlyWhenTheUserTurnedItOn()
    {
        var reads = 0;
        Func<CancellationToken, Task<SpeechifyField?>> read = _ =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<SpeechifyField?>(new("Slack", "slack", false, "Hi team,", ""));
        };
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server, () => read);

        await using (await plugin.StartStreamingAsync(null, default)) { }
        Assert.Equal(0, reads);
        Assert.DoesNotContain(server.Sockets.Last().SentText, text => FakeSpeechifyServer.Type(text) == "input.context");

        await plugin.SaveTextSettingAsync(SpeechifyPlugin.FieldContextSetting, "on", default);
        await using var on = await plugin.StartStreamingAsync(null, default);
        Assert.Equal(1, reads);
        var context = Context(server.Sockets.Last());
        Assert.Equal("Slack", context.GetProperty("app_name").GetString());
        Assert.Equal("chat", context.GetProperty("field_type").GetString());
        Assert.Equal("Hi team,", context.GetProperty("before_cursor").GetString());
        Assert.False(context.TryGetProperty("after_cursor", out _));
    }

    [Fact]
    public async Task AFieldReadThatFailsOrHangsSendsNoField()
    {
        Func<CancellationToken, Task<SpeechifyField?>> failing = _ => Task.FromException<SpeechifyField?>(new InvalidOperationException());
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server, () => failing);
        await plugin.SaveTextSettingAsync(SpeechifyPlugin.FieldContextSetting, "on", default);
        await using var session = await plugin.StartStreamingWithLanguageHintsAndPromptAsync([], "Term", default);
        var context = Context(server.Sockets.Last());
        Assert.False(context.TryGetProperty("app_name", out _));
        Assert.Equal("Term", context.GetProperty("dictionary")[0].GetString());
    }

    [Fact]
    public async Task FinishedAudioNeverReadsTheField()
    {
        var reads = 0;
        Func<CancellationToken, Task<SpeechifyField?>> read = _ => { reads++; return Task.FromResult<SpeechifyField?>(null); };
        var server = new FakeSpeechifyServer();
        var (plugin, _) = await ActivatedAsync(server, () => read);
        await plugin.SaveTextSettingAsync(SpeechifyPlugin.FieldContextSetting, "on", default);
        using var scope = TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation);
        await plugin.TranscribeAsync(Wav(1_000), null, false, null, default);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task TheHostsReaderReachesThePluginDuringTheStreamingCall()
    {
        var reader = new HostReader(new DictationFieldContext { AppName = "Notepad", ProcessName = "Notepad", TextBeforeCursor = "Dear", TextAfterCursor = "!" });
        var server = new FakeSpeechifyServer();
        var plugin = new SpeechifyPlugin(server.ConnectAsync);
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "key";
        await plugin.ActivateAsync(host);
        await plugin.SaveTextSettingAsync(SpeechifyPlugin.FieldContextSetting, "on", default);
        using (TranscriptionRequestContext.BeginDictationField(reader))
        await using (var session = await plugin.StartStreamingAsync(null, default)) { }
        Assert.Equal(SpeechifyContext.MaximumCursorTextLength, reader.AskedFor);
        var context = Context(server.Sockets.Last());
        Assert.Equal("document", context.GetProperty("field_type").GetString());
        Assert.Equal("Dear", context.GetProperty("before_cursor").GetString());
        Assert.Equal("!", context.GetProperty("after_cursor").GetString());
    }

    private sealed class HostReader(DictationFieldContext field) : IDictationFieldReader
    {
        public int AskedFor { get; private set; }

        public Task<DictationFieldContext?> ReadAsync(int maximumCharacters, CancellationToken ct)
        {
            AskedFor = maximumCharacters;
            return Task.FromResult<DictationFieldContext?>(field);
        }
    }
}
