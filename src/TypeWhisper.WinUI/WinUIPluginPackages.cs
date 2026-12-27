using System.Net.Http;
using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

internal sealed class WinUIPluginPackages
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, VocabularyHostServices> Services = new(StringComparer.Ordinal);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    internal PortablePluginStore Store { get; } = new(WinUIProfile.DataPath("PluginPackages"), LocalCtcVocabulary.HostVersion, Http, CreateServices,
        () => TypeWhisper.Core.Models.ManagedProviderPolicy.From(WinUIManagedPolicy.Current));
    internal PortablePluginCatalog Catalog { get; } = CreateCatalog();

    private static PortablePluginCatalog CreateCatalog()
    {
#if DEBUG
        // Development builds read the catalog from the file TYPEWHISPER_PLUGIN_FEED names, to try entries before they
        // are published. Downloads still go to the addresses the entries name.
        if (Environment.GetEnvironmentVariable("TYPEWHISPER_PLUGIN_FEED") is { Length: > 0 } feed && File.Exists(feed))
            return new(new HttpClient(new LocalCatalogHandler(Path.GetFullPath(feed))), refusal: DownloadRefusal);
#endif
        return new(Http, refusal: DownloadRefusal);
    }

    // Without plugin downloads the catalog has nothing to offer, so it is not loaded either, also not by a click.
    private static string? DownloadRefusal() =>
        TypeWhisper.Core.Models.ManagedProviderPolicy.From(WinUIManagedPolicy.Current).PluginDownloadRefusal();

#if DEBUG
    private sealed class LocalCatalogHandler(string path) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StreamContent(File.OpenRead(path))
            });
        }
    }
#endif
    internal PortablePluginUpdates Updates { get; }
    internal WinUIPluginPackages()
    {
        Updates = new(Store, Catalog, LocalCtcVocabulary.HostVersion, PortablePluginCatalog.Architecture,
            () => WinUIManagedPolicy.AutomaticOnlineChecksAllowed);
        Store.PremiumDownloads = new(HasPremiumDownloadAccess, PremiumDownloadRequest, PremiumPluginDownloads.CreateClient());
    }

    // The account server accepts a Premium account or a commercial license, so development access does not count here.
    private static bool HasPremiumDownloadAccess() => WinUIPremiumAccount.Premium || WinUILicensing.Service.HasCommercialLicense;

    // The account session when it grants Premium, otherwise the commercial license and this PC's activation.
    private static HttpRequestMessage? PremiumDownloadRequest(Uri url) => WinUIPremiumAccount.AuthorizedDownloadRequest(url)
        ?? (WinUILicensing.Service.TryGetCommercialAccountProof(out var key, out var activation)
            ? TypeWhisper.Presentation.PremiumAccountClient.LicenseDownloadRequest(url, key!, activation!) : null);
    internal Task InitializeAsync() => Task.Run(() => Store.InitializeAsync());
    internal static VocabularyHostServices CreateServices(string id) => Services.GetOrAdd(id, BuildServices);
    /// <summary>The shared workflow LLM plugins may read, set once the dictation session exists.</summary>
    internal static Func<TypeWhisper.PluginSDK.Models.PluginLlmStatus?>? DefaultLlm { get; set; }
    private static VocabularyHostServices BuildServices(string id)
    {
        var data = WinUIProfile.DataPath("PluginData", id);
        return new(data, secrets: new WindowsPluginSecretStore(data), assetDirectory: id == LocalTranscriptionPlugin.PluginId
            ? WinUIProfile.PluginAssetPath(id) : data, defaultLlm: () => DefaultLlm?.Invoke(), premiumAccess: WinUIPluginPremiumAccess.Shared,
            modelDownloadRefusal: LocalDictationSession.ModelDownloadRefusal);
    }
}
