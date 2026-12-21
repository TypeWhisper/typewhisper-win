using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.Speechify;

/// <summary>The WebSocket of one dictation, so tests can play the server.</summary>
internal interface ISpeechifySocket : IDisposable
{
    Task SendTextAsync(string text, CancellationToken ct);
    Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    /// <summary>The next text message, or null once the server closed the socket.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
    /// <summary>Closes the socket at once; a pending receive ends.</summary>
    void Abort();
}

/// <summary>What <c>dictation.done</c> reports.</summary>
/// <param name="Reason"><c>closed</c> after <c>input.close</c>; <c>idle</c>, <c>session_limit</c> or <c>shutdown</c> when
/// Speechify ended the dictation on its own with the text so far.</param>
/// <param name="Text">The formatted text: filler words and false starts removed, numbers, lists and punctuation formatted.</param>
/// <param name="Transcript">The words as heard, before formatting.</param>
internal sealed record SpeechifyDictationResult(string Reason, string Text, string Transcript)
{
    internal string Output(bool verbatim) => (verbatim ? Transcript : Text).Trim();
}

/// <summary>Speechify's error messages and their failure kinds.</summary>
internal static partial class SpeechifyErrors
{
    internal const string InvalidKey = "Speechify rejected the API key.";
    internal const string NoBalance = "Your Speechify balance is used up. Add credit at speechify.ai, or wait until your free balance renews.";
    internal const string NoAccess = "Speechify refused the dictation. The API key needs the audio:dictation or audio:all scope, and the workspace needs a plan that includes Dictation.";
    internal const string Busy = "Speechify's limit of parallel dictations for your account is reached. Try again in a moment.";
    internal const string Unavailable = "Speechify is not available right now. Try again in a moment.";

    /// <summary>The failure for a <c>dictation.error</c> code. Speechify's free-text message is left out, so no request content reaches logs.</summary>
    internal static PluginRequestException FromCode(string? code) => code switch
    {
        "unauthorized" => new(InvalidKey, PluginRequestFailureKind.Authentication),
        "forbidden" or "insufficient_scope" => new(NoAccess, PluginRequestFailureKind.Permission),
        "payment_required" or "spend_cap_exceeded" => new(NoBalance, PluginRequestFailureKind.RateLimit, isTransient: false),
        "rate_limited" or "concurrency_limit_reached" => new(Busy, PluginRequestFailureKind.RateLimit),
        "upstream_failure" or "internal_error" or "service_unavailable" => new(Unavailable, PluginRequestFailureKind.ServerError),
        _ => new("Speechify rejected the dictation" + (code is not null && SafeIdentifier().IsMatch(code) ? $" ({code})." : "."),
            PluginRequestFailureKind.InvalidRequest)
    };

    /// <summary>The failure for a refused WebSocket upgrade.</summary>
    internal static PluginRequestException FromStatus(int status) => status switch
    {
        401 => new(InvalidKey, PluginRequestFailureKind.Authentication, status),
        402 => new(NoBalance, PluginRequestFailureKind.RateLimit, status, isTransient: false),
        403 => new(NoAccess, PluginRequestFailureKind.Permission, status),
        429 => new(Busy, PluginRequestFailureKind.RateLimit, status),
        >= 500 => new(Unavailable, PluginRequestFailureKind.ServerError, status),
        _ => new($"Speechify refused the dictation (HTTP {status}).", PluginRequestFailureKind.InvalidRequest, status)
    };

    internal static PluginRequestException Closed(string what) => new($"Speechify {what}.", PluginRequestFailureKind.Network);

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")]
    private static partial Regex SafeIdentifier();
}

/// <summary>
/// One Speechify dictation: the WebSocket from <c>dictation.started</c> to <c>dictation.done</c>.
/// </summary>
/// <remarks>
/// Audio goes out as 16 kHz PCM16 in binary frames of at most 256 KiB. The context (dictionary terms and, when the user
/// allowed it, the field around the cursor) follows <c>dictation.started</c> before any audio. <c>dictation.partial</c>
/// replaces the text so far; <c>input.close</c> asks for <c>dictation.done</c>, which carries the formatted <c>text</c> and
/// the verbatim <c>transcript</c>. https://docs.speechify.ai/build/guides/dictation
/// </remarks>
internal sealed class SpeechifyDictation : IAsyncDisposable
{
    internal const int SampleRate = 16_000;
    /// <summary>256 KiB, Speechify's largest frame.</summary>
    internal const int MaximumFrameBytes = 256 * 1024;
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    private const string CloseMessage = """{"type":"input.close"}""";

    private readonly ISpeechifySocket _socket;
    private readonly Action<string> _onPartial;
    private readonly Action<bool> _onSpeech;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<SpeechifyDictationResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _receiver;
    private bool _closeSent;
    private int _disposed;
    private long _sentBytes;

    private SpeechifyDictation(ISpeechifySocket socket, Action<string>? onPartial, Action<bool>? onSpeech)
    {
        _socket = socket;
        _onPartial = onPartial ?? (_ => { });
        _onSpeech = onSpeech ?? (_ => { });
        // Observed through _started and _done; a faulted receiver must not raise unobserved exceptions.
        _ = _started.Task.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _ = _done.Task.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _receiver = ReceiveAsync(_lifetime.Token);
    }

    /// <summary>Seconds of audio sent so far.</summary>
    internal double SentSeconds => Interlocked.Read(ref _sentBytes) / 2.0 / SampleRate;

    /// <summary>
    /// Opens a dictation and returns once Speechify started it and took the context, so a wrong key or a refused setting
    /// fails here instead of during the recording. <paramref name="context"/> runs while the socket opens, so reading the
    /// text field costs no time.
    /// </summary>
    internal static async Task<SpeechifyDictation> OpenAsync(Func<CancellationToken, Task<ISpeechifySocket>> connect,
        Func<CancellationToken, Task<string?>> context, Action<string>? onPartial = null, Action<bool>? onSpeech = null,
        TimeSpan? startTimeout = null, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(startTimeout ?? StartTimeout);
        var message = context(deadline.Token);
        SpeechifyDictation? dictation = null;
        try
        {
            var socket = await connect(deadline.Token).ConfigureAwait(false);
            dictation = new(socket, onPartial, onSpeech);
            await dictation._started.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (await message.ConfigureAwait(false) is { } text) await dictation.SendTextAsync(text, deadline.Token).ConfigureAwait(false);
            // A refused context ends the dictation right away.
            if (dictation._done.Task.IsFaulted) await dictation._done.Task.ConfigureAwait(false);
            return dictation;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (dictation is not null) await dictation.DisposeAsync().ConfigureAwait(false);
            throw new PluginRequestException("Speechify did not start the dictation.", PluginRequestFailureKind.Timeout);
        }
        catch
        {
            if (dictation is not null) await dictation.DisposeAsync().ConfigureAwait(false);
            // The context read must not outlive a dictation that never started.
            _ = message.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    /// <summary>Sends <paramref name="pcm16"/> in frames of at most <paramref name="frameBytes"/>.</summary>
    internal async Task SendAudioAsync(ReadOnlyMemory<byte> pcm16, int frameBytes, CancellationToken ct)
    {
        if (pcm16.Length % 2 != 0) throw new ArgumentException("PCM16 requires complete samples.");
        frameBytes = Math.Clamp(frameBytes - frameBytes % 2, 2, MaximumFrameBytes);
        while (!pcm16.IsEmpty)
        {
            var frame = pcm16[..Math.Min(frameBytes, pcm16.Length)];
            await SendAsync(frame, ct).ConfigureAwait(false);
            Interlocked.Add(ref _sentBytes, frame.Length);
            pcm16 = pcm16[frame.Length..];
        }
    }

    /// <summary>
    /// Sends <c>input.close</c> and waits for <c>dictation.done</c>. A dictation that Speechify ended on its own (idle,
    /// session limit, shutdown) misses the rest of the audio and fails.
    /// </summary>
    internal async Task<SpeechifyDictationResult> FinishAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            if (!_done.Task.IsCompleted)
            {
                // Set first: the receiver may read dictation.done before this send returns.
                Volatile.Write(ref _closeSent, true);
                await SendTextAsync(CloseMessage, deadline.Token).ConfigureAwait(false);
            }
            var result = await _done.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            if (result.Reason != "closed") throw EndedEarly(result.Reason);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new PluginRequestException("Speechify did not finish the dictation.", PluginRequestFailureKind.Timeout); }
        finally { _socket.Abort(); }
    }

    private static PluginRequestException EndedEarly(string reason) =>
        new($"Speechify ended the dictation early ({(Regex.IsMatch(reason, "^[a-z_]{1,32}$") ? reason : "unknown")}).",
            PluginRequestFailureKind.OutputIncomplete);

    private async Task SendTextAsync(string text, CancellationToken ct) =>
        await SendAsync(Encoding.UTF8.GetBytes(text), ct, WebSocketMessageType.Text).ConfigureAwait(false);

    private async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct, WebSocketMessageType type = WebSocketMessageType.Binary)
    {
        if (_done.Task.IsCompleted)
        {
            if (_done.Task.IsFaulted) await _done.Task.ConfigureAwait(false);
            throw SpeechifyErrors.Closed("closed the dictation");
        }
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (type == WebSocketMessageType.Text) await _socket.SendTextAsync(Encoding.UTF8.GetString(data.Span), ct).ConfigureAwait(false);
            else await _socket.SendBinaryAsync(data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            // The receiver usually knows why the socket closed.
            if (_done.Task.IsFaulted) await _done.Task.ConfigureAwait(false);
            throw SpeechifyErrors.Closed("closed the dictation");
        }
        finally { _sendLock.Release(); }
    }

    private async Task ReceiveAsync(CancellationToken ct)
    {
        await Task.Yield();
        try
        {
            while (await _socket.ReceiveAsync(ct).ConfigureAwait(false) is { } message)
                if (Handle(message)) return;
            Fail(SpeechifyErrors.Closed(_started.Task.IsCompleted ? "closed the dictation before it finished" : "closed the dictation before it started"));
        }
        catch (PluginRequestException ex) { Fail(ex); }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or ObjectDisposedException)
        { Fail(SpeechifyErrors.Closed("closed the dictation")); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        { Fail(new PluginRequestException("Speechify returned an invalid dictation message.", PluginRequestFailureKind.OutputIncomplete)); }
    }

    /// <summary>Handles one server message; true once the dictation ended.</summary>
    internal bool Handle(string message)
    {
        using var document = JsonDocument.Parse(message);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;
        switch (String(root, "type"))
        {
            case "dictation.started":
                _started.TrySetResult();
                return false;
            case "dictation.partial":
                if (!_done.Task.IsCompleted) _onPartial((String(root, "text") ?? "").Trim());
                return false;
            case "dictation.speech_started":
                _onSpeech(true);
                return false;
            case "dictation.speech_ended":
                _onSpeech(false);
                return false;
            case "dictation.done":
                var result = new SpeechifyDictationResult(String(root, "reason") ?? "", String(root, "text") ?? "", String(root, "transcript") ?? "");
                // An early end before the close: the rest of the recording would go nowhere.
                if (result.Reason != "closed" && !Volatile.Read(ref _closeSent)) Fail(EndedEarly(result.Reason));
                else { _started.TrySetResult(); _done.TrySetResult(result); }
                return true;
            case "dictation.error":
                var code = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object ? String(error, "code") : null;
                Fail(SpeechifyErrors.FromCode(code));
                return true;
            default:
                return false;
        }
    }

    private void Fail(Exception error)
    {
        _started.TrySetException(error);
        _done.TrySetException(error);
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Ends the dictation at once without waiting for its text.</summary>
    internal void Abort() => _socket.Abort();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        _socket.Abort();
        Fail(SpeechifyErrors.Closed("closed the dictation"));
        try { await _receiver.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _socket.Dispose();
        _lifetime.Dispose();
        _sendLock.Dispose();
    }
}

/// <summary>The <see cref="ClientWebSocket"/> of a dictation.</summary>
internal sealed class SpeechifyWebSocket : ISpeechifySocket
{
    internal static readonly Uri BaseUri = new("wss://api.speechify.ai/v1/audio/dictation/ws");
    private readonly ClientWebSocket _socket;

    private SpeechifyWebSocket(ClientWebSocket socket) => _socket = socket;

    /// <summary>The dictation URL for a <c>formatting_style</c>.</summary>
    internal static Uri DictationUri(string formattingStyle) =>
        new($"{BaseUri}?input_format=pcm_16000&model={SpeechifyPlugin.ModelId}&formatting_style={Uri.EscapeDataString(formattingStyle)}");

    /// <summary>Opens the socket with the key as a bearer token; a refused upgrade fails with its HTTP status.</summary>
    internal static async Task<ISpeechifySocket> ConnectAsync(string key, string formattingStyle, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", "Bearer " + key);
        try
        {
            await socket.ConnectAsync(DictationUri(formattingStyle), ct).ConfigureAwait(false);
            return new SpeechifyWebSocket(socket);
        }
        catch (WebSocketException ex) when (!ct.IsCancellationRequested)
        {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            if (status >= 400) throw SpeechifyErrors.FromStatus(status);
            throw new PluginRequestException("Could not reach Speechify.", PluginRequestFailureKind.Network, innerException: ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public Task SendTextAsync(string text, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    public Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
        _socket.SendAsync(data, WebSocketMessageType.Binary, true, ct).AsTask();

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult frame;
            do
            {
                frame = await _socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (frame.MessageType == WebSocketMessageType.Close) return null;
                if (message.Length + frame.Count > 4 * 1024 * 1024) throw new IOException("Speechify sent a message that is too large.");
                message.Write(buffer, 0, frame.Count);
            } while (!frame.EndOfMessage);
            // Speechify sends JSON in text frames.
            if (frame.MessageType == WebSocketMessageType.Text) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    public void Abort() => _socket.Abort();
    public void Dispose() => _socket.Dispose();
}
