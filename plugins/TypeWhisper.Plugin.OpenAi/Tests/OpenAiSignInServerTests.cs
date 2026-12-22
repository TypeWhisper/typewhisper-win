using System.Net;
using System.Net.Sockets;
using System.Text;
using TypeWhisper.Plugin.OpenAi;

namespace TypeWhisper.PluginSystem.Tests;

public sealed class OpenAiSignInServerTests : IDisposable
{
    private const string ValidCallback = "GET /auth/callback?state=expected&code=code-1&client_id=client-1 HTTP/1.1\r\n\r\n";
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));
    private readonly OpenAiSignInServer _server = new("expected", failure => failure?.Message ?? "Done");

    public void Dispose()
    {
        _server.Dispose();
        _timeout.Dispose();
    }

    private async Task<string> SendAsync(string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _server.Port, _timeout.Token);
        await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request), _timeout.Token);
        using var reader = new StreamReader(client.GetStream());
        return await reader.ReadToEndAsync(_timeout.Token);
    }

    [Fact]
    public async Task ValidCallbackEndsTheSignInAndReleasesThePort()
    {
        var callback = _server.WaitAsync(_timeout.Token);
        var page = await SendAsync(ValidCallback);
        Assert.StartsWith("HTTP/1.1 200 OK", page);
        Assert.EndsWith("Done", page);
        Assert.Equal(new("code-1", "client-1"), await callback);
        _server.Dispose();
        using var listener = new TcpListener(IPAddress.Loopback, _server.Port);
        listener.Start();
    }

    [Theory]
    [InlineData("GET /auth/callback?state=wrong&code=forged HTTP/1.1\r\n\r\n", "400")]
    [InlineData("GET /auth/callback?state=wrong&error=access_denied HTTP/1.1\r\n\r\n", "400")]
    [InlineData("GET /auth/callback?state=expected&state=expected&code=forged HTTP/1.1\r\n\r\n", "400")]
    [InlineData("GET /auth/callback?code=forged HTTP/1.1\r\n\r\n", "400")]
    [InlineData("GET /favicon.ico HTTP/1.1\r\n\r\n", "404")]
    [InlineData("POST /auth/callback?state=expected&code=forged HTTP/1.1\r\n\r\n", "404")]
    [InlineData("GET @example.com/auth/callback?state=expected&code=forged HTTP/1.1\r\n\r\n", "404")]
    [InlineData("nonsense\r\n\r\n", "404")]
    public async Task OtherRequestsAreAnsweredAndIgnored(string request, string status)
    {
        var callback = _server.WaitAsync(_timeout.Token);
        Assert.StartsWith("HTTP/1.1 " + status, await SendAsync(request));
        Assert.False(callback.IsCompleted);
        await SendAsync(ValidCallback);
        Assert.Equal("code-1", (await callback).Code);
    }

    [Theory]
    [InlineData("error=access_denied", "AccessDenied")]
    [InlineData("error=server_error", "SignInFailed")]
    [InlineData("error=server_error&code=code-1", "SignInFailed")]
    [InlineData("code=code-1&iss=https%3A%2F%2Fexample.com", "SignInFailed")]
    [InlineData("client_id=client-1", "SignInFailed")]
    public async Task RedirectWithoutAUsableCodeEndsTheSignIn(string query, string error)
    {
        var callback = _server.WaitAsync(_timeout.Token);
        await SendAsync($"GET /auth/callback?state=expected&{query} HTTP/1.1\r\n\r\n");
        Assert.Equal(error, (await Assert.ThrowsAsync<OpenAiChatGptException>(() => callback)).Error.ToString());
    }

    [Fact]
    public async Task IdleConnectionDoesNotHoldUpTheRedirect()
    {
        using var idle = new TcpClient();
        await idle.ConnectAsync(IPAddress.Loopback, _server.Port, _timeout.Token);
        using var partial = new TcpClient();
        await partial.ConnectAsync(IPAddress.Loopback, _server.Port, _timeout.Token);
        await partial.GetStream().WriteAsync("GET /auth"u8.ToArray(), _timeout.Token);
        var callback = _server.WaitAsync(_timeout.Token);
        await SendAsync(ValidCallback);
        Assert.Equal("code-1", (await callback.WaitAsync(TimeSpan.FromSeconds(5))).Code);
    }

    [Fact]
    public async Task RequestInPartsWithLargeCookiesIsRead()
    {
        var callback = _server.WaitAsync(_timeout.Token);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _server.Port, _timeout.Token);
        var stream = client.GetStream();
        foreach (var part in new[] { "GET /auth/callback?state=expected", "&code=code-1 HTTP/1.1\r\nCookie: " + new string('x', 40_000) + "\r\n\r", "\n" })
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(part), _timeout.Token);
            await Task.Delay(50, _timeout.Token);
        }
        Assert.Equal("code-1", (await callback).Code);
    }

    [Fact]
    public async Task CancellationEndsTheWait()
    {
        using var cancel = new CancellationTokenSource();
        var callback = _server.WaitAsync(cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callback);
    }

    [Fact]
    public void PageShowsItsTextsAsText()
    {
        var page = OpenAiSignInPage.Html("de", "Zurück zu TypeWhisper", "<script>alert(1)</script>", failed: true);
        Assert.Contains("lang=\"de\"", page);
        Assert.Contains("&lt;script&gt;", page);
        Assert.DoesNotContain("https://", page);
        Assert.Contains("history.replaceState", page);
    }
}
