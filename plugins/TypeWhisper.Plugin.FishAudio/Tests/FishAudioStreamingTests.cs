using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using TypeWhisper.Plugin.FishAudio;
using TypeWhisper.PluginSDK;

public sealed class FishAudioStreamingTests
{
    private static readonly FishAudioStreamRequest German = new(["de"], ["TypeWhisper"]);

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value);

    private static async Task<(Socket Socket, FishAudioStreamingSession Session)> StartedAsync(FishAudioStreamRequest? request = null, TimeSpan? timeout = null)
    {
        request ??= German;
        var socket = new Socket(); var session = new FishAudioStreamingSession(socket, request.PinnedLanguage, timeout);
        var start = session.StartAsync(request, default);
        await NextSentAsync(socket, start);
        socket.Server(Map(("type", "session_started"), ("session_id", "s"), ("config", Map(("model", "transcribe-stream-2")))));
        await start.WaitAsync(TimeSpan.FromSeconds(2));
        return (socket, session);
    }

    /// <summary>
    /// The next control message (not audio) the session sends. <paramref name="operation"/> sends it; when it ends first,
    /// its fault is rethrown instead of waiting for a message that never comes.
    /// </summary>
    private static async Task<Dictionary<string, object?>> NextSentAsync(Socket socket, Task operation)
    {
        var sent = socket.Sent.Reader.ReadAsync().AsTask();
        if (await Task.WhenAny(sent, operation).WaitAsync(TimeSpan.FromSeconds(2)) == operation && !sent.IsCompleted)
        {
            await operation;
            throw new Xunit.Sdk.XunitException("The operation ended without sending a message.");
        }
        return await sent;
    }

    [Fact]
    public async Task SessionSendsTheConfigThenAudioAndReturnsTheCommittedTurns()
    {
        var (socket, session) = await StartedAsync();
        await using var owned = session;
        var config = socket.Messages[0];
        Assert.Equal("config", config["type"]);
        Assert.Equal(Map(("format", "pcm_s16le"), ("sample_rate", 16000L), ("channels", 1L)), config["audio"]);
        Assert.Equal(Map(("mode", "manual")), config["turn_detection"]);
        Assert.Equal(Map(("drafts", true), ("diarize", false), ("tag_audio_events", false)), config["results"]);
        Assert.Equal(new List<object?> { "de" }, config["language_hints"]);
        Assert.Equal(Map(("terms", new List<object?> { "TypeWhisper" })), config["context"]);

        var events = new List<StreamingTranscriptEvent>(); session.TranscriptReceived += events.Add;
        var audio = Enumerable.Range(0, 8000).Select(i => (byte)i).ToArray();
        await session.SendAudioAsync(audio.AsMemory(0, 1000), default);
        await session.SendAudioAsync(audio.AsMemory(1000), default);
        socket.Server(Map(("type", "speech_start"), ("turn_index", 0L)));
        socket.Server(Map(("type", "draft"), ("turn_index", 0L), ("text", "Hallo")));
        socket.Server(Map(("type", "draft"), ("turn_index", 0L), ("text", "Hallo Welt")), fragmented: true);
        socket.Server(Map(("type", "committed"), ("turn_index", 0L), ("text", " Hallo Welt. "), ("language_code", "de"), ("degraded", false)));
        socket.Server(Map(("type", "draft"), ("turn_index", 0L), ("text", "stale")));
        socket.Server(Map(("type", "draft"), ("turn_index", 1L), ("text", "Wie")));
        socket.Server(Map(("type", "error"), ("error_type", "engine_error"), ("code", 503L), ("message", "private"), ("recoverable", true)));
        var finish = session.FinalizeAsync(default);
        Assert.Equal("audio_done", (await NextSentAsync(socket, finish))["type"]);
        Assert.False(finish.IsCompleted);
        socket.Server(Map(("type", "committed"), ("turn_index", 1L), ("text", "Wie geht's?"), ("reason", "audio_done")));
        socket.Server(Map(("type", "session_done"), ("stats", Map(("audio_ms", 250L), ("turns", 2L)))));
        await finish.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(["Hallo", "Hallo Welt", "Hallo Welt.", "Hallo Welt. Wie", "Hallo Welt. Wie geht's?"],
            events.Where(e => !e.IsFinal).Select(e => e.Text));
        // One final event with the whole text, so the host joins nothing.
        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("Hallo Welt. Wie geht's?", final.Text); Assert.Equal("de", final.DetectedLanguage);
        var sentAudio = socket.Messages.Where(m => (string?)m["type"] == "audio").Select(m => Assert.IsType<byte[]>(m["data"])).ToList();
        Assert.Equal(audio, sentAudio.SelectMany(b => b));
        Assert.All(sentAudio.SkipLast(1), b => Assert.Equal(FishAudioStreamingSession.FrameBytes, b.Length));
        Assert.Equal("audio_done", socket.Messages[^1]["type"]);
        Assert.All(socket.Messages, m => Assert.True(m.ContainsKey("type")));
    }

    [Fact]
    public async Task WithoutHintsFishAudioDetectsTheLanguageAndTurnsKeepTheirOrder()
    {
        var (socket, session) = await StartedAsync(new([], []));
        await using var owned = session;
        Assert.False(socket.Messages[0].ContainsKey("language_hints")); Assert.False(socket.Messages[0].ContainsKey("context"));
        var events = new List<StreamingTranscriptEvent>(); session.TranscriptReceived += events.Add;
        var finish = session.FinalizeAsync(default); await NextSentAsync(socket, finish);
        socket.Server(Map(("type", "committed"), ("turn_index", 1L), ("text", "monde."), ("language_code", "fr")));
        socket.Server(Map(("type", "committed"), ("turn_index", 0L), ("text", "Bonjour")));
        // A committed turn without an index follows the last one.
        socket.Server(Map(("type", "committed"), ("text", "Salut.")));
        socket.Server(Map(("type", "session_done")));
        await finish.WaitAsync(TimeSpan.FromSeconds(2));
        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("Bonjour monde. Salut.", final.Text); Assert.Equal("fr", final.DetectedLanguage);
    }

    [Fact]
    public async Task APinnedLanguageIsTheTranscriptsLanguageWhenFishAudioReportsNone()
    {
        var (socket, session) = await StartedAsync(new(["ja"], []));
        await using var owned = session;
        var events = new List<StreamingTranscriptEvent>(); session.TranscriptReceived += events.Add;
        var finish = session.FinalizeAsync(default); await NextSentAsync(socket, finish);
        socket.Server(Map(("type", "committed"), ("turn_index", 0L), ("text", "今日は")));
        socket.Server(Map(("type", "committed"), ("turn_index", 1L), ("text", "いい天気です。")));
        socket.Server(Map(("type", "session_done")));
        await finish.WaitAsync(TimeSpan.FromSeconds(2));
        var final = Assert.Single(events, e => e.IsFinal);
        Assert.Equal("今日はいい天気です。", final.Text); Assert.Equal("ja", final.DetectedLanguage);
    }

    [Fact]
    public async Task SilenceFinishesWithoutAFinalEvent()
    {
        var (socket, session) = await StartedAsync();
        await using var owned = session;
        var events = new List<StreamingTranscriptEvent>(); session.TranscriptReceived += events.Add;
        var finish = session.FinalizeAsync(default); await NextSentAsync(socket, finish);
        socket.Server(Map(("type", "committed"), ("turn_index", 0L), ("text", "  ")));
        socket.Server(Map(("type", "session_done")));
        await finish.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(events);
    }

    [Theory]
    [InlineData("invalid_config", true)]
    [InlineData("unsupported_audio", false)]
    [InlineData("close", false)]
    [InlineData("garbage", false)]
    [InlineData("array", false)]
    [InlineData("untyped", false)]
    [InlineData("other model", false)]
    public async Task FishAudioRefusingTheSettingsFailsTheStart(string response, bool configRejected)
    {
        var socket = new Socket(); await using var session = new FishAudioStreamingSession(socket, "de");
        var start = session.StartAsync(German, default);
        await NextSentAsync(socket, start);
        // Text frames are not part of the protocol and are skipped.
        socket.Text("{\"type\":\"session_started\"}");
        switch (response)
        {
            case "close": socket.Close(); break;
            case "garbage": socket.Binary([0xC1]); break;
            case "array": socket.Server(new List<object?> { "session_started" }); break;
            case "untyped": socket.Server(Map(("session_id", "s"))); break;
            case "other model": socket.Server(Map(("type", "session_started"), ("config", Map(("model", "transcribe-stream-1"))))); break;
            default: socket.Server(Map(("type", "error"), ("error_type", response), ("code", 400L), ("message", "private key and recording"), ("recoverable", false))); break;
        }
        var ex = await Assert.ThrowsAnyAsync<IOException>(() => start.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(configRejected, ex is FishAudioConfigRejectedException);
        Assert.DoesNotContain("private", ex.ToString());
        if (response == "unsupported_audio") Assert.Contains("(unsupported_audio)", ex.Message);
    }

    [Fact]
    public async Task ASessionThatNeverStartsTimesOut()
    {
        var socket = new Socket(); await using var session = new FishAudioStreamingSession(socket, "de", TimeSpan.FromMilliseconds(100));
        var ex = await Assert.ThrowsAsync<IOException>(() => session.StartAsync(German, default));
        Assert.Contains("did not start", ex.Message); Assert.Single(socket.Messages);
    }

    [Theory]
    [InlineData("close")]
    [InlineData("internal")]
    [InlineData("server_restarting")]
    [InlineData("timeout")]
    public async Task ASessionThatEndsBeforeSessionDoneFails(string ending)
    {
        var (socket, session) = await StartedAsync(timeout: TimeSpan.FromMilliseconds(300));
        await using var owned = session;
        var events = new List<StreamingTranscriptEvent>(); session.TranscriptReceived += events.Add;
        socket.Server(Map(("type", "committed"), ("turn_index", 0L), ("text", "Hallo.")));
        var finish = session.FinalizeAsync(default); await NextSentAsync(socket, finish);
        if (ending == "close") socket.Close();
        else if (ending != "timeout")
            // server_restarting is recoverable by Fish Audio's rules, but a new session would miss the speech so far.
            socket.Server(Map(("type", "error"), ("error_type", ending), ("message", "private"), ("recoverable", ending == "server_restarting")));
        var ex = await Assert.ThrowsAsync<IOException>(() => finish.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.DoesNotContain("private", ex.ToString());
        // The host then transcribes the complete recording; a preview is not a final text.
        Assert.DoesNotContain(events, e => e.IsFinal);
    }

    [Fact]
    public async Task FinishingFailsWithinTheLimitWhenTheAudioDoneSendStalls()
    {
        var (socket, session) = await StartedAsync(timeout: TimeSpan.FromMilliseconds(300));
        await using var owned = session;
        socket.StallSends = true;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<IOException>(() => session.FinalizeAsync(default).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("did not finish", ex.Message); Assert.InRange(started.ElapsedMilliseconds, 250, 1500);
        // Cancelling the caller's token stays a cancellation.
        var (_, other) = await StartedAsync(timeout: TimeSpan.FromSeconds(5));
        await using var otherOwned = other;
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => other.FinalizeAsync(cancel.Token).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task SessionDoneBeforeTheDictationEndsFails()
    {
        var (socket, session) = await StartedAsync();
        await using var owned = session;
        socket.Server(Map(("type", "session_done")));
        // Audio keeps going until the receiver has read the early session_done; from then on the session refuses it.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        IOException? refused = null;
        while (refused is null && waited.Elapsed < TimeSpan.FromSeconds(5))
        {
            try { await session.SendAudioAsync(new byte[3200], default); await Task.Delay(10); }
            catch (IOException ex) { refused = ex; }
        }
        Assert.NotNull(refused);
        await Assert.ThrowsAsync<IOException>(() => session.SendAudioAsync(new byte[3200], default));
        await Assert.ThrowsAsync<IOException>(() => session.FinalizeAsync(default));
    }

    [Fact]
    public async Task SendingRejectsHalfSamplesAndAudioAfterTheStop()
    {
        var (socket, session) = await StartedAsync();
        await using var owned = session;
        await Assert.ThrowsAsync<ArgumentException>(() => session.SendAudioAsync(new byte[3], default));
        var finish = session.FinalizeAsync(default); await NextSentAsync(socket, finish);
        socket.Server(Map(("type", "session_done")));
        await finish.WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<Exception>(() => session.SendAudioAsync(new byte[2], default));
    }

    [Fact]
    public async Task CancelledSessionClosesItsConnectionAtOnce()
    {
        var (socket, session) = await StartedAsync();
        await session.SendAudioAsync(new byte[6400], default);
        await session.DisposeAsync();
        Assert.True(socket.Aborted);
        Assert.DoesNotContain(socket.Messages, m => (string?)m["type"] == "audio_done");
        await session.DisposeAsync();
    }

    [Theory]
    [InlineData(new[] { "今日は", "いい天気です。" }, "今日はいい天気です。")]
    [InlineData(new[] { "你好。", "再见" }, "你好。再见")]
    [InlineData(new[] { "안녕하세요.", "반갑습니다." }, "안녕하세요. 반갑습니다.")]
    [InlineData(new[] { "Hallo", "", "Welt" }, "Hallo Welt")]
    [InlineData(new[] { "TypeWhisper", "です。" }, "TypeWhisper です。")]
    [InlineData(new[] { "𠀀", "𠀁" }, "𠀀𠀁")]
    public void TurnsJoinWithoutSpacesBetweenChineseOrJapaneseText(string[] turns, string expected) =>
        Assert.Equal(expected, FishAudioStreamingSession.JoinedText(turns));

    private sealed class Socket : WebSocket
    {
        private readonly Channel<(byte[] Bytes, WebSocketMessageType Type, bool End)> _incoming = Channel.CreateUnbounded<(byte[], WebSocketMessageType, bool)>();
        public readonly Channel<Dictionary<string, object?>> Sent = Channel.CreateUnbounded<Dictionary<string, object?>>();
        public readonly List<Dictionary<string, object?>> Messages = [];
        public bool Aborted;
        public bool StallSends;
        private WebSocketCloseStatus? _closeStatus;
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => Aborted ? WebSocketState.Aborted : WebSocketState.Open;
        public override string? SubProtocol => null;

        /// <summary>A server message as Fish Audio sends it: MessagePack in a binary frame.</summary>
        public void Server(object message, bool fragmented = false) => Binary(MessagePack.Encode(message), fragmented);

        public void Binary(byte[] bytes, bool fragmented = false)
        {
            if (fragmented)
            {
                var split = bytes.Length / 2;
                _incoming.Writer.TryWrite((bytes[..split], WebSocketMessageType.Binary, false));
                _incoming.Writer.TryWrite((bytes[split..], WebSocketMessageType.Binary, true));
            }
            else _incoming.Writer.TryWrite((bytes, WebSocketMessageType.Binary, true));
        }

        public void Text(string text) => _incoming.Writer.TryWrite((Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true));

        public void Close()
        {
            _closeStatus = (WebSocketCloseStatus)4400;
            _incoming.Writer.TryWrite(([], WebSocketMessageType.Close, true));
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var frame = await _incoming.Reader.ReadAsync(ct); frame.Bytes.CopyTo(buffer.AsSpan());
            return new(frame.Bytes.Length, frame.Type, frame.End);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Aborted) throw new WebSocketException("aborted");
            if (StallSends) return Task.Delay(Timeout.Infinite, ct);
            Assert.Equal(WebSocketMessageType.Binary, type); Assert.True(end);
            var message = Assert.IsType<Dictionary<string, object?>>(MessagePack.Decode(buffer));
            Messages.Add(message);
            // Audio is checked through Messages; Sent carries the control messages a test waits for.
            if ((string?)message["type"] != "audio") Sent.Writer.TryWrite(message);
            return Task.CompletedTask;
        }

        public override void Abort() { Aborted = true; _incoming.Writer.TryComplete(); }
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
    }
}
