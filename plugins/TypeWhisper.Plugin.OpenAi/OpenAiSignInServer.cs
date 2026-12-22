using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Web;

namespace TypeWhisper.Plugin.OpenAi;

/// <param name="Code">The authorization code.</param>
/// <param name="ClientId">Issued for a new registration. May be missing when the request already named one.</param>
internal sealed record OpenAiSignInCallback(string Code, string? ClientId);

/// <summary>
/// Receives the browser's redirect at the end of a ChatGPT sign-in.
///
/// Only this PC can reach the port, but every web page open in its browser can still send requests to it. A
/// request without this sign-in's state is therefore answered and otherwise ignored: only OpenAI's redirect ends
/// the sign-in.
/// </summary>
internal sealed class OpenAiSignInServer : IDisposable
{
    // Includes the cookies of every other server on this PC.
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxConnections = 16;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly string _expectedState;
    private readonly Func<OpenAiChatGptException?, string> _page;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopped = new();
    private readonly TaskCompletionSource<OpenAiSignInCallback> _callback = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _connections;

    /// <param name="expectedState">The random value only OpenAI's redirect can know.</param>
    /// <param name="page">The page the browser shows at the end, with the reason when the sign-in failed.</param>
    public OpenAiSignInServer(string expectedState, Func<OpenAiChatGptException?, string> page)
    {
        _expectedState = expectedState;
        _page = page;
        try { _listener.Start(); }
        catch (SocketException) { throw new OpenAiChatGptException(OpenAiChatGptError.CallbackUnavailable); }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    public Task<OpenAiSignInCallback> WaitAsync(CancellationToken ct) => _callback.Task.WaitAsync(ct);

    public void Dispose()
    {
        _stopped.Cancel();
        _listener.Stop();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stopped.Token); }
            // The browser gave up a connection before it was accepted.
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) { continue; }
            catch (Exception) when (_stopped.IsCancellationRequested) { return; }
            catch (SocketException)
            {
                _callback.TrySetException(new OpenAiChatGptException(OpenAiChatGptError.CallbackUnavailable));
                return;
            }
            // Browsers also open spare connections, so one must not hold up the next.
            if (Interlocked.Increment(ref _connections) <= MaxConnections) _ = HandleAsync(client);
            else Close(client);
        }
    }

    private void Close(TcpClient client)
    {
        client.Dispose();
        Interlocked.Decrement(ref _connections);
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopped.Token);
        timeout.CancelAfter(RequestTimeout);
        Action? finish = null;
        try
        {
            var stream = client.GetStream();
            if (await ReadRequestLineAsync(stream, timeout.Token) is not { } requestLine) return;
            (var status, var html, finish) = Answer(requestLine);
            var body = Encoding.UTF8.GetBytes(html);
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, timeout.Token);
            await stream.WriteAsync(body, timeout.Token);
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The browser closed the connection or was too slow. A code that arrived still counts.
        }
        finally
        {
            Close(client);
            // Also without the browser: a closed tab does not take back the sign-in.
            finish?.Invoke();
        }
    }

    // The whole header is read first: closing a connection with unread data can cost the browser the answer.
    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var length = 0;
        while (length < buffer.Length && await stream.ReadAsync(buffer.AsMemory(length), ct) is > 0 and var read)
        {
            var searchFrom = Math.Max(0, length - 3);
            length += read;
            if (buffer.AsSpan(searchFrom, length - searchFrom).IndexOf("\r\n\r\n"u8) >= 0)
                return Encoding.ASCII.GetString(buffer, 0, buffer.AsSpan(0, length).IndexOf("\r\n"u8));
        }
        return null;
    }

    private (string Status, string Html, Action? Finish) Answer(string requestLine)
    {
        if (requestLine.Split(' ') is not ["GET", ['/', ..] target, _]
            || !Uri.TryCreate("http://127.0.0.1" + target, UriKind.Absolute, out var uri)
            || uri.AbsolutePath != OpenAiChatGptService.CallbackPath)
            // For example the browser asking for /favicon.ico.
            return ("404 Not Found", "", null);

        var query = HttpUtility.ParseQueryString(uri.Query);
        // OAuth allows each parameter once.
        string? Parameter(string name) => query.GetValues(name) is [{ Length: > 0 } value] ? value : null;

        if (Parameter("state") != _expectedState)
            return ("400 Bad Request", _page(new(OpenAiChatGptError.InvalidState)), null);

        if (Parameter("error") is null && Parameter("code") is { } code && Parameter("iss") is null or OpenAiChatGptService.Issuer)
        {
            var callback = new OpenAiSignInCallback(code, Parameter("client_id"));
            return ("200 OK", _page(null), () => _callback.TrySetResult(callback));
        }
        var failure = new OpenAiChatGptException(Parameter("error") == "access_denied"
            ? OpenAiChatGptError.AccessDenied : OpenAiChatGptError.SignInFailed);
        return ("200 OK", _page(failure), () => _callback.TrySetException(failure));
    }
}

internal static class OpenAiSignInPage
{
    /// <summary>
    /// What the browser shows at the end of the sign-in, in the look of typewhisper.com. It loads nothing from the
    /// network.
    /// </summary>
    public static string Html(string language, string title, string message, bool failed)
    {
        // The app icon's waveform. After an error it stays silent: five dots.
        int[] heights = [48, 80, 112, 80, 48];
        var bars = string.Concat(heights.Select((height, index) =>
            $"""<i style="--height: {(failed ? 16 : height)}px; --delay: {index * 60}ms"></i>"""));
        (int X, int Height)[] iconBars = [(16, 96), (64, 160), (112, 224), (160, 160), (208, 96)];
        var icon = string.Concat(iconBars.Select(bar =>
            $"<rect x='{bar.X}' y='{128 - bar.Height / 2}' width='32' height='{bar.Height}' rx='16' fill='%230078d7'/>"));
        return $$"""
            <!doctype html>
            <html lang="{{language}}">
              <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta name="color-scheme" content="dark light">
                <title>TypeWhisper</title>
                <link rel="icon" href="data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 256 256'>{{icon}}</svg>">
                <style>
                  :root {
                    --background: #000;
                    --foreground: #f5f5f7;
                    --muted: #98989d;
                    --wave: #5cafff;
                  }
                  @media (prefers-color-scheme: light) {
                    :root {
                      --background: #fbfbfd;
                      --foreground: #1d1d1f;
                      --muted: #6e6e73;
                      --wave: #0071e3;
                    }
                  }
                  body {
                    box-sizing: border-box;
                    margin: 0;
                    min-height: 100vh;
                    padding: 32px;
                    display: grid;
                    place-content: center;
                    justify-items: center;
                    text-align: center;
                    font-family: "Segoe UI Variable Display", "Segoe UI", system-ui, sans-serif;
                    background: var(--background);
                    color: var(--foreground);
                  }
                  .wave { display: flex; align-items: center; gap: 8px; height: 112px; margin-bottom: 36px; }
                  .wave i {
                    width: 16px;
                    height: var(--height);
                    border-radius: 8px;
                    background: var(--wave);
                    animation: rise 0.7s cubic-bezier(0.2, 0.8, 0.2, 1) var(--delay) backwards;
                  }
                  .wave.silent { height: 48px; }
                  .wave.silent i { background: var(--muted); }
                  @keyframes rise { from { height: 16px; } }
                  @media (prefers-reduced-motion: reduce) { .wave i { animation: none; } }
                  h1 { margin: 0 0 12px; font-size: 40px; font-weight: 600; line-height: 1.1; letter-spacing: -0.02em; }
                  p { margin: 0; max-width: 440px; font-size: 17px; line-height: 1.5; color: var(--muted); text-wrap: balance; }
                </style>
              </head>
              <body>
                <div class="{{(failed ? "wave silent" : "wave")}}" aria-hidden="true">{{bars}}</div>
                <h1>{{WebUtility.HtmlEncode(title)}}</h1>
                <p>{{WebUtility.HtmlEncode(message)}}</p>
                <script>history.replaceState(null, "", "/")</script>
              </body>
            </html>
            """;
    }
}
