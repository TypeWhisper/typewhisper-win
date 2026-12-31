using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
        Assert.Null(ModelDownloadFailure.Describe(new IOException("The model failed its integrity check.")));
        Assert.StartsWith("A file could not be saved.", ModelDownloadFailure.Describe(new UnauthorizedAccessException("denied")));
    }

    [Fact]
    public void APluginSaysWhatThisPcLacks()
    {
        const string reason = "Kirinki requires Windows x64 with AVX2.";
        var thrown = Assert.Throws<PlatformNotSupportedException>((Action)(() => throw new PlatformNotSupportedException(reason)));
        Assert.Equal(reason, ModelDownloadFailure.Describe(thrown));
        Assert.Equal(reason, ModelDownloadFailure.Describe(new InvalidOperationException("wrapped", thrown)));
        // Without words of the plugin the general text is still the better one.
        Assert.Null(ModelDownloadFailure.Describe(new PlatformNotSupportedException()));
        Assert.Null(ModelDownloadFailure.Describe(new PlatformNotSupportedException("CNG is not supported here.") { Source = "System.Security.Cryptography" }));
    }

    [Fact]
    public async Task TheReasonOfThePluginReachesTheModelRow()
    {
        var download = new TypeWhisper.Presentation.ModelDownloadController(ModelDownloadFailure.Describe);
        await download.RunAsync((_, _) => throw new PlatformNotSupportedException("Kirinki requires Windows x64 with AVX2."));
        Assert.Equal("Kirinki requires Windows x64 with AVX2.", download.State.Message);
        Assert.False(download.State.Succeeded);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AConnectionLostDuringTheDownloadIsNamed(bool reset, bool encrypted)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var certificate = encrypted ? Certificate() : null;
        var received = new TaskCompletionSource();
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            Stream stream = connection.GetStream();
            if (certificate is not null)
            {
                var secure = new SslStream(stream);
                await secure.AuthenticateAsServerAsync(certificate);
                stream = secure;
            }
            Assert.True(await stream.ReadAsync(new byte[4096]) > 0);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\n0123456789"));
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // Real downloads break off in the middle of an encrypted record: its header announces 4096 bytes, only a few arrive.
            if (encrypted) await connection.GetStream().WriteAsync(new byte[] { 23, 3, 3, 16, 0, 1, 2, 3 });
            if (reset) connection.LingerState = new LingerOption(true, 0);
        });
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } }) { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await client.GetAsync($"{(encrypted ? "https" : "http")}://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/", HttpCompletionOption.ResponseHeadersRead);
        await using var body = await response.Content.ReadAsStreamAsync();
        await body.ReadExactlyAsync(new byte[10]);
        received.SetResult();
        var lost = await Assert.ThrowsAnyAsync<IOException>(() => body.CopyToAsync(Stream.Null));
        await server;
        Assert.StartsWith("The download stopped because no more data arrived.", ModelDownloadFailure.Describe(lost));
    }

    private static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        using var signed = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows needs a key that is not ephemeral on the server side.
        return X509CertificateLoader.LoadPkcs12(signed.Export(X509ContentType.Pfx), null);
    }
}
