using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace TypeWhisper.Platform.Tests;

public sealed class AppUpdateDownloadTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("typewhisper-update-").FullName;

    [Fact]
    public async Task ADamagedUpdateIsNamedInTheWordsOfTheAppAndLeavesNoPackage()
    {
        var package = Encoding.UTF8.GetBytes("the package as it was published");
        var manager = Manager(package, arrives: Encoding.UTF8.GetBytes("the package as it got damaged!!"));
        var update = await manager.CheckForUpdatesAsync();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => AppUpdateDownload.RunAsync(() => manager.DownloadUpdatesAsync(update!)));

        Assert.Equal("The update arrived incomplete or damaged. Try again.", DownloadFailure.Text(error));
        Assert.Empty(Directory.GetFiles(_folder, "*.nupkg*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task OtherFailuresKeepTheirCause()
    {
        var error = await Assert.ThrowsAsync<IOException>(() => AppUpdateDownload.RunAsync(() => throw new IOException("full", unchecked((int)0x80070070))));

        Assert.Equal("There is not enough free space on this PC. Make room and try again.", DownloadFailure.Text(error));
    }

    private UpdateManager Manager(byte[] published, byte[] arrives)
    {
        const string file = "TypeWhisper-9.9.9-win-x64-full.nupkg";
        var feed = JsonSerializer.Serialize(new
        {
            Assets = new[]
            {
                new
                {
                    PackageId = "TypeWhisper", Version = "9.9.9", Type = "Full", FileName = file, Size = published.Length,
                    SHA1 = Convert.ToHexString(SHA1.HashData(published)), SHA256 = Convert.ToHexString(SHA256.HashData(published))
                }
            }
        });
        return new(new SimpleWebSource("https://updates.invalid/", new Downloader(feed, arrives)),
            new UpdateOptions { ExplicitChannel = "win-x64" }, new TestVelopackLocator("TypeWhisper", "1.3.1", _folder));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed class Downloader(string feed, byte[] package) : IFileDownloader
    {
        public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30) => Task.FromResult(feed);
        public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30) => Task.FromResult(Encoding.UTF8.GetBytes(feed));
        public Task DownloadFile(string url, string targetFile, Action<int> progress, IDictionary<string, string>? headers = null,
            double timeout = 30, CancellationToken cancelToken = default) => File.WriteAllBytesAsync(targetFile, package, cancelToken);
    }
}
