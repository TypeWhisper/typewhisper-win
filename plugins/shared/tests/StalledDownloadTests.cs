using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TypeWhisper.Plugin.Shared;

namespace PortableMigration.Tests;

// Real connections to a server on this PC that goes silent during a download.
public sealed class StalledDownloadTests : IDisposable
{
    private static readonly byte[] Payload = [1, 2, 3, 4, 5, 6, 7, 8];
    private readonly string _root = Directory.CreateTempSubdirectory("stalled-download-").FullName;
    private string Model => Path.Combine(_root, "model.gguf");
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task ASilentServerEndsTheDownloadAndTheNextOneContinuesIt()
    {
        using var server = new Server(silentAfter: 3);
        using var client = Client(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<IOException>(() => DownloadAsync(client, server));
        Assert.IsType<TimeoutException>(error.InnerException);
        Assert.Contains("no data for 1 seconds", error.Message);
        Assert.False(File.Exists(Model));
        Assert.Equal(Payload[..3], await File.ReadAllBytesAsync(Model + ".download"));

        server.SilentAfter = null;
        await DownloadAsync(client, server);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Model));
        Assert.Equal(["", "bytes=3-"], server.Ranges);
    }

    [Fact]
    public async Task ASilentServerEndsTheDownloadBeforeItsFirstAnswerToo()
    {
        using var server = new Server(silentAfter: -1);
        using var client = Client(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<IOException>(() => DownloadAsync(client, server));
        Assert.IsType<TimeoutException>(error.InnerException);
        Assert.False(File.Exists(Model));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    public async Task CancelingDuringTheSilenceWorksAtOnce(int silentAfter)
    {
        using var server = new Server(silentAfter);
        using var client = Client(TimeSpan.FromMinutes(10));
        using var cancel = new CancellationTokenSource();
        var download = DownloadAsync(client, server, cancel.Token);
        await server.Silent.WaitAsync(TimeSpan.FromSeconds(30));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(File.Exists(Model));

        server.SilentAfter = null;
        await DownloadAsync(client, server);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Model));
    }

    [Fact]
    public async Task ASlowDownloadMayTakeLongerThanTheLimit()
    {
        using var server = new Server(silentAfter: null) { Pause = TimeSpan.FromMilliseconds(400) };
        using var client = Client(TimeSpan.FromSeconds(2.5));
        await DownloadAsync(client, server);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Model));
    }

    private static HttpClient Client(TimeSpan limit) => new(new StalledDownloadHandler(limit)) { Timeout = Timeout.InfiniteTimeSpan };
    private Task DownloadAsync(HttpClient client, Server server, CancellationToken ct = default) =>
        ResumableModelDownloader.DownloadAsync(client, new Fixture(server.Url, Payload.Length, Convert.ToHexString(SHA256.HashData(Payload))), Model, null, ct);
    private sealed record Fixture(string DownloadUrl, long SizeBytes, string Sha256) : IDownloadableModel;

    // Sends that many bytes and then nothing more while the connection stays open; -1: not even the headers.
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _closed = new();
        private readonly TaskCompletionSource _silent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Server(int? silentAfter)
        {
            SilentAfter = silentAfter;
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/model";
            _ = AcceptAsync();
        }
        public string Url { get; }
        public int? SilentAfter { get; set; }
        public TimeSpan Pause { get; init; }
        public List<string> Ranges { get; } = [];
        public Task Silent => _silent.Task;
        public void Dispose() { _closed.Cancel(); _listener.Stop(); _closed.Dispose(); }

        private async Task AcceptAsync()
        {
            try { while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync(_closed.Token)); }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task AnswerAsync(TcpClient connection)
        {
            using var _ = connection;
            var closed = _closed.Token;
            try
            {
                var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var range = "";
                while (await reader.ReadLineAsync(closed) is { Length: > 0 } line)
                    if (line.StartsWith("Range: ", StringComparison.OrdinalIgnoreCase)) range = line[7..];
                Ranges.Add(range);
                var from = range.Length == 0 ? 0 : int.Parse(range["bytes=".Length..^1]);
                var silentAfter = SilentAfter;
                if (silentAfter != -1)
                {
                    var status = from == 0 ? "200 OK" : $"206 Partial Content\r\nContent-Range: bytes {from}-{Payload.Length - 1}/{Payload.Length}";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Length: {Payload.Length - from}\r\nConnection: close\r\n\r\n"), closed);
                    for (var i = from; i < (silentAfter ?? Payload.Length); i++)
                    {
                        await stream.WriteAsync(Payload.AsMemory(i, 1), closed);
                        if (Pause > TimeSpan.Zero) await Task.Delay(Pause, closed);
                    }
                }
                if (silentAfter is null) return;
                _silent.TrySetResult();
                await Task.Delay(Timeout.Infinite, closed);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        }
    }
}
