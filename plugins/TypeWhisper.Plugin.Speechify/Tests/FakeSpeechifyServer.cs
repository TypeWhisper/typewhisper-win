using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using TypeWhisper.Plugin.Speechify;

/// <summary>Plays Speechify's dictation WebSocket. Each connection is one <see cref="FakeSocket"/>.</summary>
internal sealed class FakeSpeechifyServer
{
    /// <summary>
    /// Answers a socket's text messages: by default it starts every dictation, and answers <c>input.close</c> with
    /// <c>dictation.done</c> holding <see cref="Text"/> and <see cref="Transcript"/> plus the socket's number.
    /// </summary>
    public Func<FakeSocket, string, IEnumerable<string>>? OnText { get; set; }
    /// <summary>Refuses every connection with this HTTP status.</summary>
    public int? RefuseWith { get; set; }
    /// <summary>Whether a new socket says <c>dictation.started</c> on its own.</summary>
    public bool StartsDictations { get; set; } = true;
    public string Text { get; set; } = "Formatted text.";
    public string Transcript { get; set; } = "um formatted text";
    public ConcurrentQueue<FakeSocket> Sockets { get; } = new();
    public List<(string Key, string Style)> Connections { get; } = [];

    public Task<ISpeechifySocket> ConnectAsync(string key, string style, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Connections) Connections.Add((key, style));
        if (RefuseWith is { } status) throw SpeechifyErrors.FromStatus(status);
        var socket = new FakeSocket(this, Sockets.Count);
        Sockets.Enqueue(socket);
        if (StartsDictations) socket.Server(Event("dictation.started"));
        return Task.FromResult<ISpeechifySocket>(socket);
    }

    internal IEnumerable<string> Answer(FakeSocket socket, string text)
    {
        if (OnText is not null) return OnText(socket, text);
        return Type(text) == "input.close" ? [Done(Numbered(Text, socket), Numbered(Transcript, socket))] : [];
    }

    private string Numbered(string text, FakeSocket socket) => socket.Number == 0 ? text : $"{text} {socket.Number}";

    public static string Type(string json) => JsonDocument.Parse(json).RootElement.GetProperty("type").GetString()!;
    public static string Event(string type, params (string Key, object? Value)[] fields)
    {
        var map = new Dictionary<string, object?> { ["type"] = type };
        foreach (var (key, value) in fields) map[key] = value;
        return JsonSerializer.Serialize(map);
    }
    public static string Done(string text, string transcript, string reason = "closed") =>
        Event("dictation.done", ("reason", reason), ("text", text), ("transcript", transcript), ("audio_duration_ms", 1000));
    public static string Error(string code) =>
        Event("dictation.error", ("error", new Dictionary<string, object?> { ["code"] = code, ["message"] = "private details" }));
}

internal sealed class FakeSocket(FakeSpeechifyServer server, int number) : ISpeechifySocket
{
    private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
    public int Number { get; } = number;
    public ConcurrentQueue<string> SentText { get; } = new();
    public ConcurrentQueue<byte[]> SentAudio { get; } = new();
    public bool Aborted { get; private set; }
    public byte[] Audio => [.. SentAudio.SelectMany(frame => frame)];

    public void Server(string message) => _incoming.Writer.TryWrite(message);
    public void Close() => _incoming.Writer.TryWrite(null);

    public Task SendTextAsync(string text, CancellationToken ct)
    {
        if (Aborted) throw new IOException("aborted");
        SentText.Enqueue(text);
        foreach (var answer in server.Answer(this, text)) Server(answer);
        return Task.CompletedTask;
    }

    /// <summary>Makes audio sends wait until they are cancelled, like a connection that stopped taking data.</summary>
    public bool HoldsAudio { get; set; }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (Aborted) throw new IOException("aborted");
        if (HoldsAudio) await Task.Delay(Timeout.Infinite, ct);
        SentAudio.Enqueue(data.ToArray());
    }

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        try { return await _incoming.Reader.ReadAsync(ct); }
        catch (ChannelClosedException) { throw new IOException("aborted"); }
    }

    public void Abort() { Aborted = true; _incoming.Writer.TryComplete(); }
    public void Dispose() => Abort();
}
