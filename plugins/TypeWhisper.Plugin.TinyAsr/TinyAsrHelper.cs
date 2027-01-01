using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TypeWhisper.Plugin.TinyAsr;

/// <summary>The helper program could not be started or ended by itself. The next request starts a new one.</summary>
internal sealed class TinyAsrStoppedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>A word with its times in seconds. <paramref name="Joins"/>: written without a space before it, as in Chinese.</summary>
internal readonly record struct TinyAsrWord(string Text, double Start, double End, bool Joins = false);

/// <summary>
/// The helper program in a process of its own. It is licensed under the GPL and holds the recognition library; this side
/// only writes requests and audio to its standard input and reads JSON lines from its standard output, as
/// Vendor/TinyASRHelper/PROTOCOL.md in the typewhisper-mac repository describes. The program ends with its standard input,
/// so it also ends when the app does, however that happens.
/// </summary>
internal sealed class TinyAsrHelper : IAsyncDisposable
{
    private const int ProtocolVersion = 1;
    private static readonly TimeSpan ExitTime = TimeSpan.FromSeconds(2);

    private readonly Process _process;
    private readonly Stream _input;
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly Dictionary<ulong, Waiting> _waiting = [];
    private readonly HashSet<ulong> _sessions = [];
    private readonly Task _reading;
    private ulong _lastId;
    private bool _ended;
    private int _disposed;

    private sealed record Waiting(ulong? Session, TaskCompletionSource<Reply> Answer);

    /// <summary>Starts the program.</summary>
    internal TinyAsrHelper(string executable)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        try { _process = Process.Start(start) ?? throw new TinyAsrStoppedException("The TinyASR helper program did not start."); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException or DirectoryNotFoundException)
        {
            throw new TinyAsrStoppedException("The TinyASR helper program could not be started: " + ex.Message, ex);
        }
        ProcessId = _process.Id;
        _input = _process.StandardInput.BaseStream;
        _reading = Task.Run(ReadAsync);
    }

    internal int ProcessId { get; }
    internal bool IsRunning { get { lock (_waiting) return !_ended; } }

    internal async Task<(ulong Handle, string[] Languages)> LoadModelAsync(string model, string voiceActivity, int threads)
    {
        var reply = await SendAsync(new() { Op = "load", Model = model, Vad = voiceActivity, Threads = threads }).ConfigureAwait(false);
        return (reply.Id, reply.Languages ?? []);
    }

    internal async Task<ulong> LoadDetectorAsync(string model, string voiceActivity, int threads) =>
        (await SendAsync(new() { Op = "loadDetector", Model = model, Vad = voiceActivity, Threads = threads }).ConfigureAwait(false)).Id;

    internal async Task<ulong> OpenAsync(ulong model, string language, bool live, IReadOnlyList<string> terms, CancellationToken ct) =>
        (await SendAsync(new() { Op = "open", Model = model, Language = language, Mode = live ? "live" : "file", Terms = terms.Count > 0 ? terms : null },
            opens: true, ct: ct).ConfigureAwait(false)).Id;

    internal Task<Reply> PushAsync(ulong session, ReadOnlyMemory<float> samples, CancellationToken ct) =>
        SendAsync(new() { Op = "push", Session = session, Samples = samples.Length }, samples, ct: ct);

    internal Task<Reply> FinishAsync(ulong session, CancellationToken ct) => SendAsync(new() { Op = "finish", Session = session }, ct: ct);

    /// <summary>Seconds of speech in the audio.</summary>
    internal async Task<double> SpeechAsync(ulong detector, ReadOnlyMemory<float> samples, CancellationToken ct) =>
        (await SendAsync(new() { Op = "speech", Detector = detector, Samples = samples.Length }, samples, ct: ct).ConfigureAwait(false)).Speech ?? 0;

    internal async Task<Detection?> DetectAsync(ulong detector, IReadOnlyList<string> candidates, ReadOnlyMemory<float> samples, CancellationToken ct) =>
        (await SendAsync(new() { Op = "detect", Detector = detector, Candidates = candidates, Samples = samples.Length }, samples, ct: ct).ConfigureAwait(false)).Detected;

    /// <summary>Frees a session. Its requests that still wait for an answer end as canceled, because none comes any more.</summary>
    internal void Close(ulong handle)
    {
        Waiting[] waiting;
        lock (_waiting)
        {
            if (_ended || !_sessions.Remove(handle)) return;
            var ids = _waiting.Where(item => item.Value.Session == handle).Select(item => item.Key).ToArray();
            waiting = [.. ids.Select(id => _waiting[id])];
            foreach (var id in ids) _waiting.Remove(id);
        }
        foreach (var item in waiting) item.Answer.TrySetCanceled();
        _ = CloseAsync();

        async Task CloseAsync()
        {
            try { await WriteAsync(new() { Op = "close", Handle = handle }, default, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private async Task<Reply> SendAsync(Request request, ReadOnlyMemory<float> samples = default, bool opens = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var answer = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong id;
        ulong? session;
        lock (_waiting)
        {
            if (_ended) throw new TinyAsrStoppedException("The TinyASR helper program is not running.");
            if (request.Session is { } asked && !_sessions.Contains(asked)) throw new OperationCanceledException("The TinyASR session is closed.");
            id = ++_lastId;
            session = opens ? id : request.Session;
            if (opens) _sessions.Add(id);
            _waiting[id] = new(session, answer);
        }
        // A canceled request gives up its session: the audio after it would be missing.
        await using var canceled = ct.Register(() => { if (session is { } open) Close(open); answer.TrySetCanceled(ct); }).ConfigureAwait(false);
        try { await WriteAsync(request with { Id = id }, samples, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The program is gone. Whoever reads its output ends all requests, also this one.
            if (ex is not IOException) answer.TrySetException(new TinyAsrStoppedException("The TinyASR helper program stopped.", ex));
        }
        var reply = await answer.Task.ConfigureAwait(false);
        return reply.Error switch
        {
            null => reply,
            { Code: "load" } error => throw new InvalidDataException("The language pack could not be loaded: " + error.Message),
            { Code: "language" } => throw new NotSupportedException($"This language pack does not know the language {request.Language}."),
            { } error => throw new InvalidOperationException("The TinyASR helper program refused a request: " + error.Message)
        };
    }

    private async Task WriteAsync(Request request, ReadOnlyMemory<float> samples, CancellationToken ct)
    {
        var line = JsonSerializer.SerializeToUtf8Bytes(request, TinyAsrJson.Default.Request);
        var data = new byte[line.Length + 1 + samples.Length * sizeof(float)];
        line.CopyTo(data, 0);
        data[line.Length] = (byte)'\n';
        MemoryMarshal.AsBytes(samples.Span).CopyTo(data.AsSpan(line.Length + 1));
        await _writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _input.WriteAsync(data, ct).ConfigureAwait(false);
            await _input.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { _writing.Release(); }
    }

    private async Task ReadAsync()
    {
        Exception? failure = null;
        try
        {
            using var output = new StreamReader(_process.StandardOutput.BaseStream);
            var greeting = await output.ReadLineAsync().ConfigureAwait(false);
            if (greeting is not null)
            {
                if (JsonSerializer.Deserialize(greeting, TinyAsrJson.Default.Greeting)?.Protocol != ProtocolVersion)
                    throw new InvalidDataException("The TinyASR helper program speaks another protocol.");
                while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    var reply = JsonSerializer.Deserialize(line, TinyAsrJson.Default.Reply) ?? throw new InvalidDataException("The TinyASR helper program sent an empty answer.");
                    Waiting? waiting;
                    lock (_waiting)
                    {
                        _waiting.Remove(reply.Id, out waiting);
                        if (reply.Error is not null) _sessions.Remove(reply.Id);
                    }
                    waiting?.Answer.TrySetResult(reply);
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { failure = ex; Kill(); }
        Waiting[] rest;
        lock (_waiting)
        {
            _ended = true;
            rest = [.. _waiting.Values];
            _waiting.Clear();
            _sessions.Clear();
        }
        foreach (var item in rest) item.Answer.TrySetException(new TinyAsrStoppedException("The TinyASR helper program stopped unexpectedly.", failure));
    }

    private void Kill()
    {
        try { _process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Ends the program by closing its input, and by force when it does not follow.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _input.Dispose(); } catch (IOException) { }
        using (var limit = new CancellationTokenSource(ExitTime))
        {
            try { await _process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { Kill(); }
        }
        await _reading.ConfigureAwait(false);
        _process.Dispose();
    }

    internal sealed record Request
    {
        public string Op { get; init; } = "";
        public ulong? Id { get; init; }
        public ulong? Handle { get; init; }
        /// <summary>A path when loading, a handle when opening a session.</summary>
        public object? Model { get; init; }
        public string? Vad { get; init; }
        public int? Threads { get; init; }
        public ulong? Session { get; init; }
        public ulong? Detector { get; init; }
        public string? Language { get; init; }
        public string? Mode { get; init; }
        public IReadOnlyList<string>? Terms { get; init; }
        public IReadOnlyList<string>? Candidates { get; init; }
        public int? Samples { get; init; }
    }

    internal sealed record Greeting(int Protocol);
    internal sealed record Reply(ulong Id, string[]? Languages, Word[]? Words, Event[]? Events, double? Speech, Detection? Detected, Failure? Error);
    internal sealed record Word(string Text, double Start, double End, bool Join);
    internal sealed record Event(string Type, Word[]? Words, Word[]? Open, Word[]? Tail);
    internal sealed record Detection(string Language, double Probability);
    internal sealed record Failure(string Code, string Message);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TinyAsrHelper.Request))]
[JsonSerializable(typeof(TinyAsrHelper.Greeting))]
[JsonSerializable(typeof(TinyAsrHelper.Reply))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(ulong))]
internal sealed partial class TinyAsrJson : JsonSerializerContext;
