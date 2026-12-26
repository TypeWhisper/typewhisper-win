using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

public sealed record PortableCatalogEntry
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string MinHostVersion { get; init; } = "1.1.0";
    public string Author { get; init; } = "";
    public string Description { get; init; } = "";
    public string[] Categories { get; init; } = [];
    public required string DownloadUrl { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public string[] Platforms { get; init; } = ["windows"];
    public string[] SupportedArchitectures { get; init; } = [];
    /// <summary>Where the package processes content: local, cloud or configurable. Older feeds leave it null.</summary>
    public string? Locality { get; init; }
    /// <summary>
    /// True for a plugin that only Premium can download. The catalog lists it under <c>premiumPlugins</c>, which hosts
    /// before 1.4 do not read, and the account server hands out its archive to a Premium account or a commercial
    /// license.
    /// </summary>
    public bool RequiresPremium { get; init; }

    /// <summary>The declared locality; null and unknown values are <see cref="PluginLocality.Unknown"/>.</summary>
    public PluginLocality ResolvedLocality => PluginLocalityValues.Parse(Locality);

    public void Validate()
    {
        ValidateId(Id);
        if (Categories is null || Categories.Any(id => string.IsNullOrWhiteSpace(id) || id == "all"))
            throw new InvalidDataException("Invalid plugin categories.");
        if (Locality is not null && PluginLocalityValues.Parse(Locality) == PluginLocality.Unknown)
            throw new InvalidDataException("The catalog declares an unknown locality for " + Id + ".");
        if (string.IsNullOrWhiteSpace(Name) || !System.Version.TryParse(Version, out _) ||
            !System.Version.TryParse(MinHostVersion, out _) || !Regex.IsMatch(Sha256 ?? "", "^[a-fA-F0-9]{64}$") ||
            Size <= 0 || Size > PortablePluginStore.MaximumPackageBytes)
            throw new InvalidDataException("The catalog contains invalid package metadata for " + Id + ".");
        if (RequiresPremium ? !IsPremiumDownload(DownloadUrl, Id, Version) : !IsReleaseDownload(DownloadUrl))
            throw new InvalidDataException("The catalog points " + Id + " to a download outside the TypeWhisper releases.");
    }

    /// <summary>Where the account server hands out plugins that only Premium can download.</summary>
    public const string PremiumDownloadPrefix = "https://app.typewhisper.com/v1/plugins/";

    // A Premium plugin may only name its own archive on the account server, as <prefix><id>/<version>/<file>.zip. The
    // server answers without a redirect, and the account session or license goes nowhere else.
    internal static bool IsPremiumDownload(string? url, string id, string version)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith(PremiumDownloadPrefix, StringComparison.Ordinal) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || !string.Equals(uri.Host, "app.typewhisper.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            !uri.AbsoluteUri.StartsWith(PremiumDownloadPrefix, StringComparison.Ordinal))
            return false;
        var rest = url[PremiumDownloadPrefix.Length..].Split('/');
        return rest.Length == 3 && rest[0] == id && rest[1] == version &&
            Regex.IsMatch(rest[2], "^[A-Za-z0-9][A-Za-z0-9_-]*(?:\\.[A-Za-z0-9_-]+)*\\.zip$");
    }

    /// <summary>Where every catalog package is published: an asset of a release in this repository.</summary>
    public const string ReleaseDownloadPrefix = "https://github.com/TypeWhisper/typewhisper-win/releases/download/";

    // A catalog entry may only name a release asset of this repository, as <prefix><tag>/<file>. GitHub answers such a
    // request with a redirect to its own asset storage; that redirect is followed as usual and only has to stay on HTTPS.
    internal static bool IsReleaseDownload(string? url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith(ReleaseDownloadPrefix, StringComparison.Ordinal) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.UserInfo.Length > 0 || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            !uri.AbsoluteUri.StartsWith(ReleaseDownloadPrefix, StringComparison.Ordinal))
            return false;
        var rest = url[ReleaseDownloadPrefix.Length..].Split('/');
        return rest.Length == 2 && rest.All(segment => Regex.IsMatch(segment, "^[A-Za-z0-9_+-][A-Za-z0-9._+-]*$") && !segment.Contains(".."));
    }

    public bool Supports(Version host, string architecture) => System.Version.Parse(MinHostVersion) <= host &&
        Platforms.Contains("windows", StringComparer.OrdinalIgnoreCase) &&
        SupportedArchitectures.Contains(architecture, StringComparer.OrdinalIgnoreCase);

    internal static void ValidateId(string id)
    {
        if (!Regex.IsMatch(id ?? "", "^[a-z0-9]+(?:[.-][a-z0-9]+)+$"))
            throw new InvalidDataException("Invalid plugin identity.");
    }
}

public sealed class PortablePluginCatalog(HttpClient http, Uri? feed = null, Func<string?>? refusal = null)
{
    // Hosts from 1.3 (plugin API 1.3.0, .NET 11) read plugins-v3.json. plugins-v2.json stays frozen for 1.1 and 1.2
    // hosts, which run on .NET 10 and cannot load packages built for .NET 11.
    public const string FeedUrl = "https://typewhisper.github.io/typewhisper-win/plugins-v3.json";
    public Uri Feed { get; } = feed ?? new(FeedUrl);
    /// <summary>Why machine policy refuses loading the catalog, also for a user who asks for it, or null.</summary>
    public string? Refusal => refusal?.Invoke();
    internal static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    internal TimeSpan SilenceLimit { get; init; } = DownloadSilence.Limit;

    public async Task<IReadOnlyList<PortableCatalogEntry>> FetchAsync(CancellationToken ct = default)
    {
        if (Refusal is { } refused) throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("plugin-download", refused);
        if (Feed.Scheme != "https") throw new InvalidDataException("The plugin feed must use HTTPS.");
        using var response = await DownloadSilence.WithinAsync(SilenceLimit, token => http.GetAsync(Feed, HttpCompletionOption.ResponseHeadersRead, token), ct);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != "https") throw new InvalidDataException("The plugin feed redirected outside HTTPS.");
        // The catalog is small, so the whole of it has to arrive within the limit.
        await DownloadSilence.WithinAsync(SilenceLimit, async token => { await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, token); return true; }, ct);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var entries = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("plugins");
        var plugins = entries.Deserialize<PortableCatalogEntry[]>(Json) ?? throw new InvalidDataException("Empty plugin catalog.");
        // A Premium plugin in the plain list would make hosts before 1.4 reject the whole catalog for its download.
        if (plugins.FirstOrDefault(entry => entry.RequiresPremium) is { } misplaced)
            throw new InvalidDataException("The catalog lists " + misplaced.Id + " with the plugins anyone can download.");
        var premium = doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("premiumPlugins", out var premiumEntries) && premiumEntries.ValueKind != JsonValueKind.Null
            ? premiumEntries.Deserialize<PortableCatalogEntry[]>(Json) ?? [] : [];
        PortableCatalogEntry[] result = [.. plugins, .. premium.Select(entry => entry with { RequiresPremium = true })];
        foreach (var entry in result) entry.Validate();
        if (result.GroupBy(e => e.Id).Any(g => g.Count() > 1)) throw new InvalidDataException("Duplicate plugin identities in catalog.");
        return result;
    }
    public static string Architecture => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
}
