using System.Net;
using System.Net.Sockets;
using System.Text;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.PluginSDK.Portable.Tests;

public sealed class ModelDownloadFailureTests
{
    [Fact]
    public void AStalledDownloadIsNamedAndAFullDiskKeepsItsOwnText()
    {
        var stalled = new IOException("The server has sent no data for 60 seconds.", new TimeoutException());
        Assert.StartsWith("The download stopped because no more data arrived.", ModelDownloadFailure.Describe(stalled));
        Assert.StartsWith("The download stopped because no more data arrived.", ModelDownloadFailure.Describe(new InvalidOperationException("wrapped", stalled)));

        var full = new InsufficientModelStorageException("Model", @"C:\", 2, 1);
        Assert.Equal(full.Message, ModelDownloadFailure.Describe(full));
        Assert.Null(ModelDownloadFailure.Describe(null));
    }

    [Fact]
    public void AnUnreachableOrFailingServerIsNamed()
    {
        Assert.StartsWith("The server could not be reached.", ModelDownloadFailure.Describe(new HttpRequestException("offline")));
        Assert.Contains("(HTTP 503)", ModelDownloadFailure.Describe(new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable)));
        // The general text about requirements fits a model that needs a token or a license, and every failure without a known reason.
        Assert.Null(ModelDownloadFailure.Describe(new HttpRequestException("gated", null, HttpStatusCode.Unauthorized)));
        Assert.Null(ModelDownloadFailure.Describe(new HttpRequestException("gated", null, HttpStatusCode.Forbidden)));
        Assert.Null(ModelDownloadFailure.Describe(new InvalidDataException("Model asset verification failed.")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnectionLostDuringTheDownloadIsNamed(bool reset)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = new TaskCompletionSource();
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            var stream = connection.GetStream();
            Assert.True(await stream.ReadAsync(new byte[4096]) > 0);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n0123456789"));
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (reset) connection.LingerState = new LingerOption(true, 0);
        });
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await client.GetAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/", HttpCompletionOption.ResponseHeadersRead);
        await using var body = await response.Content.ReadAsStreamAsync();
        await body.ReadExactlyAsync(new byte[10]);
        received.SetResult();
        var lost = await Assert.ThrowsAnyAsync<IOException>(() => body.CopyToAsync(Stream.Null));
        await server;
        Assert.StartsWith("The download stopped because no more data arrived.", ModelDownloadFailure.Describe(lost));
        Assert.StartsWith("The download stopped because no more data arrived.", ModelDownloadFailure.DescribeStall(lost));
    }

    // The pages for voices and speaker detection keep their own text for every other failure.
    [Fact]
    public void OnlyAStalledDownloadHasTheStallText()
    {
        var stalled = new IOException("The server has sent no data for 60 seconds.", new TimeoutException());
        Assert.Equal(ModelDownloadFailure.Describe(stalled), ModelDownloadFailure.DescribeStall(stalled));
        Assert.Null(ModelDownloadFailure.DescribeStall(new InsufficientModelStorageException("Model", @"C:\", 2, 1)));
        Assert.Null(ModelDownloadFailure.DescribeStall(new HttpRequestException("offline")));
        Assert.Null(ModelDownloadFailure.DescribeStall(new InvalidDataException("Model asset verification failed.")));
        Assert.Null(ModelDownloadFailure.DescribeStall(null));
    }
}
