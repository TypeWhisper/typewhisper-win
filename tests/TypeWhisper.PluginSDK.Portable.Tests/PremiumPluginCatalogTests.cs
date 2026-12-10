using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.PluginSDK.Portable.Tests;

public sealed class PremiumPluginCatalogTests
{
    private const string Id = "com.typewhisper.premium-engine";
    private const string Premium = PortableCatalogEntry.PremiumDownloadPrefix + Id + "/1.0.0/";
    private const string Release = "https://github.com/TypeWhisper/typewhisper-win/releases/download/";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void APremiumPluginMayNameItsOwnArchiveOnTheAccountServer()
    {
        Assert.True(PortableCatalogEntry.IsPremiumDownload(Premium + Id + "-1.0.0-win-x64.zip", Id, "1.0.0"));
        PremiumEntry(Premium + Id + "-1.0.0-win-x64.zip").Validate();
    }

    [Theory]
    [InlineData("http://app.typewhisper.com/v1/plugins/" + Id + "/1.0.0/plugin.zip")]
    [InlineData("https://app.typewhisper.com.example.com/v1/plugins/" + Id + "/1.0.0/plugin.zip")]
    [InlineData("https://app.typewhisper.com:8443/v1/plugins/" + Id + "/1.0.0/plugin.zip")]
    [InlineData("https://user@app.typewhisper.com/v1/plugins/" + Id + "/1.0.0/plugin.zip")]
    [InlineData("https://app.typewhisper.com/v1/files/" + Id + "/1.0.0/plugin.zip")]
    [InlineData(Premium + "plugin.zip?key=1")]
    [InlineData(Premium + "plugin.zip#part")]
    [InlineData(Premium + "plugin.exe")]
    [InlineData(Premium + "sub/plugin.zip")]
    [InlineData(Premium + "../plugin.zip")]
    [InlineData(PortableCatalogEntry.PremiumDownloadPrefix + "com.typewhisper.other/1.0.0/plugin.zip")]
    [InlineData(PortableCatalogEntry.PremiumDownloadPrefix + Id + "/1.0.1/plugin.zip")]
    [InlineData(Release + "plugin-premium-v1.0.0/plugin.zip")]
    [InlineData("")]
    public void APremiumPluginNamesNoOtherDownload(string url)
    {
        Assert.False(PortableCatalogEntry.IsPremiumDownload(url, Id, "1.0.0"));
        Assert.Throws<InvalidDataException>(PremiumEntry(url).Validate);
    }

    [Fact]
    public void APluginAnyoneCanDownloadMayNotNameTheAccountServer() =>
        Assert.Throws<InvalidDataException>((PremiumEntry(Premium + "plugin.zip") with { RequiresPremium = false }).Validate);

    [Fact]
    public async Task TheCatalogReadsPremiumPluginsBesideThePlugins()
    {
        var entries = await Fetch(new
        {
            plugins = new[] { Entry("com.typewhisper.free-engine", Release + "plugin-free-v1.0.0/free.zip") },
            premiumPlugins = new[] { Entry(Id, Premium + "premium.zip") }
        });
        Assert.False(entries.Single(entry => entry.Id == "com.typewhisper.free-engine").RequiresPremium);
        Assert.True(entries.Single(entry => entry.Id == Id).RequiresPremium);
    }

    [Fact]
    public async Task ACatalogWithoutPremiumPluginsReadsAsBefore()
    {
        var entries = await Fetch(new { plugins = new[] { Entry("com.typewhisper.free-engine", Release + "plugin-free-v1.0.0/free.zip") }, premiumPlugins = (object?)null });
        Assert.False(Assert.Single(entries).RequiresPremium);
    }

    [Fact]
    public async Task APremiumPluginAmongThePluginsRejectsTheCatalog() =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Fetch(new
        {
            plugins = new[] { PremiumEntry(Premium + "premium.zip") }
        }));

    [Fact]
    public async Task APremiumPluginOnGitHubRejectsTheCatalog() =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Fetch(new
        {
            plugins = Array.Empty<PortableCatalogEntry>(),
            premiumPlugins = new[] { Entry(Id, Release + "plugin-premium-v1.0.0/premium.zip") }
        }));

    [Fact]
    public async Task AnIdInBothListsRejectsTheCatalog() =>
        await Assert.ThrowsAsync<InvalidDataException>(() => Fetch(new
        {
            plugins = new[] { Entry(Id, Release + "plugin-premium-v1.0.0/premium.zip") },
            premiumPlugins = new[] { Entry(Id, Premium + "premium.zip") }
        }));

    [Fact]
    public void PluginsReadPremiumAccessThroughTheirServicesUntilTheirPackageIsReleased()
    {
        var access = new TestAccess { HasPremiumAccess = true, SignedAccountEntitlement = "claims.signature" };
        var shared = new VocabularyHostServices(Path.Combine(Path.GetTempPath(), "premium-" + Guid.NewGuid().ToString("N")), premiumAccess: access);
        var package = new RuntimePluginHostServices(shared, () => { });
        Assert.True(package.HasPremiumAccess);
        Assert.False(package.HasCommercialLicense);
        Assert.Equal("claims.signature", package.SignedPremiumAccountEntitlement);
        package.ShowPremiumAccess();
        Assert.Equal(1, access.Shown);

        var calls = 0;
        package.PremiumAccessChanged += () => throw new InvalidOperationException("A plugin handler failed.");
        package.PremiumAccessChanged += () => calls++;
        access.Raise();
        Assert.Equal(1, calls);

        package.Dispose();
        access.Raise();
        Assert.Equal(1, calls);
        Assert.Equal(0, access.Subscribers);
    }

    [Fact]
    public void ServicesWithoutPremiumReportNoAccess()
    {
        IPluginHostServices services = new VocabularyHostServices(Path.Combine(Path.GetTempPath(), "premium-" + Guid.NewGuid().ToString("N")));
        Assert.False(services.HasPremiumAccess);
        Assert.False(services.HasCommercialLicense);
        Assert.Null(services.SignedPremiumAccountEntitlement);
        services.ShowPremiumAccess();
        services.PremiumAccessChanged += () => { };
    }

    private static async Task<IReadOnlyList<PortableCatalogEntry>> Fetch(object feed)
    {
        using var http = new HttpClient(new Handler(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(feed, Web))));
        return await new PortablePluginCatalog(http).FetchAsync();
    }

    private static PortableCatalogEntry Entry(string id, string url) => new()
    {
        Id = id, Name = id, Version = "1.0.0", DownloadUrl = url, Sha256 = new string('a', 64), Size = 3,
        SupportedArchitectures = [PortablePluginCatalog.Architecture]
    };

    private static PortableCatalogEntry PremiumEntry(string url) => Entry(Id, url) with { RequiresPremium = true };

    private sealed class TestAccess : IPluginPremiumAccess
    {
        private Action? _changed;
        public bool HasPremiumAccess { get; init; }
        public bool HasCommercialLicense { get; init; }
        public string? SignedAccountEntitlement { get; init; }
        public int Shown { get; private set; }
        public int Subscribers => _changed?.GetInvocationList().Length ?? 0;
        public void ShowPremiumAccess() => Shown++;
        public event Action? Changed { add => _changed += value; remove => _changed -= value; }
        public void Raise() => _changed?.Invoke();
    }

    private sealed class Handler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(body) });
    }
}
