using System.Net.WebSockets;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.FishAudio;

/// <summary>Fish Audio refused a live session's settings (<c>invalid_config</c>) before it started.</summary>
internal sealed class FishAudioConfigRejectedException() : IOException("Fish Audio rejected the live session's settings (invalid_config).");

/// <summary>
/// Streams a dictation to Fish Audio's Transcribe Stream 2 while it is recorded.
/// </summary>
/// <remarks>
/// Every message is a MessagePack map in a binary frame. The session sends <c>config</c> with manual turn detection (the
/// turn ends when the recording does) and waits for <c>session_started</c> before any audio, so a refused setting fails
/// before the recording streams. Audio goes out as 16 kHz PCM16 in <c>audio</c> messages of 100 ms. <c>draft</c> holds
/// the live text of the open turn, <c>committed</c> the final text of a turn. When the recording stops, the session sends
/// <c>audio_done</c> and waits for <c>session_done</c>, which follows the last <c>committed</c> (0.2 s after the stop in
/// TypeWhisper's benchmark).
/// <para>
/// The host joins final events with spaces, but Chinese and Japanese turns join without them. So every update is a
/// preview of the whole transcript, and the whole final text arrives as one final event once Fish Audio sent
/// <c>session_done</c>. A session that ends any other way fails, and the host transcribes the complete recording instead.
/// </para>
/// https://docs.fish.audio/api-reference/endpoint/websocket/asr-realtime
/// </remarks>
internal sealed partial class FishAudioStreamingSession : IStreamingSession
{
    internal static readonly Uri RealtimeUri = new("wss://api.fish.audio/v1/asr/realtime");
    internal const int FrameBytes = 3200; // 100 ms, mono PCM16 at 16 kHz.
    private readonly WebSocket _socket;
    private readonly string? _pinnedLanguage;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly MemoryStream _buffer = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _receiver;
    private readonly TimeSpan _timeout;
    // Turns by index. Only the receiver changes them; FinalizeAsync reads them once the receiver ended.
    private readonly SortedDictionary<long, (string Text, bool Committed)> _turns = [];
    private string? _detectedLanguage;
    private string _previewText = "";
    private bool _finishing;
    private bool _audioDoneSent;
    private int _disposed;
    public event Action<StreamingTranscriptEvent>? TranscriptReceived;

    internal FishAudioStreamingSession(WebSocket socket, string? pinnedLanguage, TimeSpan? timeout = null)
    {
        _socket = socket;
        _pinnedLanguage = pinnedLanguage;
        _timeout = timeout ?? TimeSpan.FromSeconds(10);
        _receiver = ReceiveAsync(_lifetime.Token);
    }

    internal static async Task<IStreamingSession> ConnectAsync(string key, FishAudioStreamRequest request, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        // The header selects the model; without it Fish Audio uses Transcribe Stream 1.
        socket.Options.SetRequestHeader("model", FishAudioModels.StreamModelId);
        FishAudioStreamingSession? session = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try { await socket.ConnectAsync(RealtimeUri, deadline.Token).ConfigureAwait(false); }
            catch (WebSocketException ex) when (!ct.IsCancellationRequested)
            {
                var status = (int)socket.HttpStatusCode;
                if (status >= 400) throw FishAudioPlugin.Rejected(status, "", live: true);
                throw new IOException("Could not open the Fish Audio live session.", ex);
            }
            session = new(socket, request.PinnedLanguage);
            await session.StartAsync(request, deadline.Token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            else socket.Dispose();
            throw;
        }
    }

    /// <summary>Sends the settings and waits until Fish Audio started the session.</summary>
    internal async Task StartAsync(FishAudioStreamRequest request, CancellationToken ct)
    {
        await SendMessageAsync(request.Config(), ct).ConfigureAwait(false);
        Task winner;
        try { winner = await Task.WhenAny(_started.Task, _receiver).WaitAsync(_timeout, ct).ConfigureAwait(false); }
        catch (TimeoutException) { throw new IOException("Fish Audio did not start the live session."); }
        await winner.ConfigureAwait(false);
        if (!_started.Task.IsCompletedSuccessfully) throw new IOException("Fish Audio ended the live session before it started.");
    }

    private async Task SendMessageAsync(Dictionary<string, object?> message, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try { await _socket.SendAsync(MessagePack.Encode(message), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false); }
        finally { _sendLock.Release(); }
    }

    public async Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct)
    {
        if (pcm16Audio.Length % 2 != 0) throw new ArgumentException("PCM16 requires complete samples.");
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await EnsureOpenAsync().ConfigureAwait(false);
            if (_finishing) throw new InvalidOperationException("Stream already finalized.");
            while (!pcm16Audio.IsEmpty)
            {
                var count = Math.Min(FrameBytes - (int)_buffer.Length, pcm16Audio.Length);
                _buffer.Write(pcm16Audio.Span[..count]);
                pcm16Audio = pcm16Audio[count..];
                if (_buffer.Length == FrameBytes) await FlushAsync(ct).ConfigureAwait(false);
            }
        }
        finally { _sendLock.Release(); }
    }

    /// <summary>The <c>audio</c> message for <paramref name="pcm16Audio"/>.</summary>
    internal static byte[] AudioMessage(ReadOnlyMemory<byte> pcm16Audio) =>
        MessagePack.Encode(new Dictionary<string, object?> { ["type"] = "audio", ["data"] = pcm16Audio });

    private async Task FlushAsync(CancellationToken ct)
    {
        if (_buffer.Length == 0) return;
        var message = AudioMessage(_buffer.GetBuffer().AsMemory(0, (int)_buffer.Length));
        _buffer.SetLength(0);
        await _socket.SendAsync(message, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
    }

    private static readonly byte[] AudioDoneMessage = MessagePack.Encode(new Dictionary<string, object?> { ["type"] = "audio_done" });

    public async Task FinalizeAsync(CancellationToken ct)
    {
        // The limit covers the whole stop: waiting for a running send, the last audio, audio_done and session_done.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        try
        {
            await _sendLock.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                await EnsureOpenAsync().ConfigureAwait(false);
                if (_finishing) throw new InvalidOperationException("Stream already finalized.");
                _finishing = true;
                await FlushAsync(deadline.Token).ConfigureAwait(false);
                // Set first: the receiver may read session_done before this send returns.
                Volatile.Write(ref _audioDoneSent, true);
                await _socket.SendAsync(AudioDoneMessage, WebSocketMessageType.Binary, true, deadline.Token).ConfigureAwait(false);
                // The receiver ends at session_done, which follows the last committed turn; anything else is a failure.
                await _receiver.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            finally { _sendLock.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new IOException("Fish Audio did not finish the live transcript."); }
        var text = CurrentText;
        if (text.Length > 0) TranscriptReceived?.Invoke(new(text, true) { DetectedLanguage = _detectedLanguage ?? _pinnedLanguage });
    }

    private async Task EnsureOpenAsync()
    {
        if (_receiver.IsCompleted) await _receiver.ConfigureAwait(false);
        if (_socket.State != WebSocketState.Open || Volatile.Read(ref _disposed) != 0 || _receiver.IsCompleted)
            throw new IOException("Fish Audio live connection is closed.");
    }

    /// <summary>The final text of every committed turn and the draft of the open one, in turn order.</summary>
    internal string CurrentText => JoinedText(_turns.Values.Select(turn => turn.Text));

    /// <summary>Joins turn texts with a space, except between Chinese or Japanese characters, which are written without spaces.</summary>
    internal static string JoinedText(IEnumerable<string> texts)
    {
        var joined = new System.Text.StringBuilder();
        foreach (var text in texts)
        {
            if (text.Length == 0) continue;
            if (joined.Length > 0 && !(IsWrittenWithoutSpaces(joined, joined.Length - 1) && IsWrittenWithoutSpaces(text, 0))) joined.Append(' ');
            joined.Append(text);
        }
        return joined.ToString();
    }

    private static bool IsWrittenWithoutSpaces(System.Text.StringBuilder text, int index) =>
        IsWrittenWithoutSpaces(char.IsLowSurrogate(text[index]) && index > 0 ? char.ConvertToUtf32(text[index - 1], text[index]) : text[index]);

    private static bool IsWrittenWithoutSpaces(string text, int index) =>
        IsWrittenWithoutSpaces(char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? char.ConvertToUtf32(text, index) : text[index]);

    /// <summary>Chinese and Japanese put no spaces between words or after their punctuation. Korean does, so Hangul is not included.</summary>
    private static bool IsWrittenWithoutSpaces(int codePoint) => codePoint is
        >= 0x3000 and <= 0x303F // CJK symbols and punctuation
        or >= 0x3040 and <= 0x30FF // Hiragana and Katakana
        or >= 0x3400 and <= 0x4DBF // CJK extension A
        or >= 0x4E00 and <= 0x9FFF // CJK ideographs
        or >= 0xF900 and <= 0xFAFF // CJK compatibility ideographs
        or >= 0xFF00 and <= 0xFFEF // Halfwidth and fullwidth forms
        or >= 0x20000 and <= 0x323AF; // CJK extensions B to H

    private async Task ReceiveAsync(CancellationToken ct)
    {
        try { await ReceiveMessagesAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidCastException or FormatException or InvalidDataException)
        { throw new IOException("Fish Audio returned an invalid live response."); }
        catch (WebSocketException ex) when (!ct.IsCancellationRequested)
        { throw new IOException("Fish Audio live connection failed.", ex); }
    }

    private async Task ReceiveMessagesAsync(CancellationToken ct)
    {
        var bytes = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            WebSocketReceiveResult frame;
            do
            {
                frame = await _socket.ReceiveAsync(new ArraySegment<byte>(bytes), ct).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close)
                    throw new IOException("Fish Audio live connection ended before completion"
                        + (_socket.CloseStatus is { } status ? $" ({(int)status})." : "."));
                if (message.Length + frame.Count > 1024 * 1024) throw new InvalidDataException("Fish Audio live response is too large.");
                message.Write(bytes, 0, frame.Count);
            } while (!frame.EndOfMessage);
            // Fish Audio sends MessagePack in binary frames only.
            if (frame.MessageType != WebSocketMessageType.Binary) continue;
            if (MessagePack.Decode(message.GetBuffer().AsSpan(0, (int)message.Length)) is not Dictionary<string, object?> map)
                throw new InvalidDataException("Unexpected Fish Audio live response.");
            switch (String(map, "type"))
            {
                case "session_started":
                    // A wrong model header silently falls back to Transcribe Stream 1.
                    if (map.GetValueOrDefault("config") is Dictionary<string, object?> config && String(config, "model") is { } model
                        && model != FishAudioModels.StreamModelId)
                        throw new IOException("Fish Audio started the live session with another model.");
                    _started.TrySetResult();
                    break;
                case "draft":
                    if (Integer(map, "turn_index") is { } draftTurn && !(_turns.TryGetValue(draftTurn, out var open) && open.Committed))
                        Update(draftTurn, String(map, "text"), committed: false);
                    break;
                case "committed":
                    var turn = Integer(map, "turn_index") ?? (_turns.Count == 0 ? 0 : _turns.Keys.Max() + 1);
                    if (String(map, "language_code") is { Length: > 0 } language) _detectedLanguage = LanguageCode(language);
                    Update(turn, String(map, "text"), committed: true);
                    break;
                case "session_done":
                    if (!Volatile.Read(ref _audioDoneSent)) throw new IOException("Fish Audio ended the live session before the dictation ended.");
                    return;
                case "error":
                    // A recoverable error keeps the session; after engine_error a degraded commit follows. server_restarting
                    // asks for a new session, which would miss the speech so far. Fish Audio's message is left out, so no
                    // request content reaches logs.
                    var errorType = String(map, "error_type") is { } type && SafeIdentifier().IsMatch(type) ? type : null;
                    if (map.GetValueOrDefault("recoverable") is true && errorType != "server_restarting") break;
                    if (errorType == "invalid_config" && !_started.Task.IsCompleted) throw new FishAudioConfigRejectedException();
                    throw new IOException("Fish Audio rejected the live transcription" + (errorType is null ? "." : $" ({errorType})."));
                case null: throw new InvalidDataException("Unexpected Fish Audio live response.");
            }
        }
    }

    private void Update(long turn, string? text, bool committed)
    {
        _turns[turn] = ((text ?? "").Trim(), committed);
        var preview = CurrentText;
        if (preview.Length == 0 || preview == _previewText) return;
        _previewText = preview;
        TranscriptReceived?.Invoke(new(preview, false));
    }

    private static string? String(Dictionary<string, object?> map, string key) => map.GetValueOrDefault(key) as string;
    private static long? Integer(Dictionary<string, object?> map, string key) => map.GetValueOrDefault(key) switch
    {
        long value => value,
        double value when double.IsFinite(value) && value == Math.Floor(value) && Math.Abs(value) < 1e15 => (long)value,
        _ => null
    };

    /// <summary>The two-letter code of a reported language such as <c>de</c> or <c>pt-BR</c>.</summary>
    private static string? LanguageCode(string language)
    {
        var code = language.Trim().Split('-', '_')[0].ToLowerInvariant();
        return SafeIdentifier().IsMatch(code) ? code : null;
    }

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    internal static partial Regex SafeIdentifier();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Fish Audio bills the time the connection is open, so a cancelled dictation closes it at once.
        _lifetime.Cancel();
        _socket.Abort();
        try { await _receiver.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _socket.Dispose();
        _lifetime.Dispose();
        _buffer.Dispose();
        _sendLock.Dispose();
    }
}
