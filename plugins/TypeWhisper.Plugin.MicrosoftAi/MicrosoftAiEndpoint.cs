using System.Text.RegularExpressions;

namespace TypeWhisper.Plugin.MicrosoftAi;

/// <summary>The Azure Speech endpoint a user enters: a full https URL or only the resource name.</summary>
internal static partial class MicrosoftAiEndpoint
{
    internal const string ApiVersion = "2025-10-15";

    /// <summary>
    /// Regions with a check mark under "Transcribe with MAI-Transcribe" in
    /// https://learn.microsoft.com/azure/ai-services/speech-service/regions?tabs=llmspeech (December 3, 2026), the same list
    /// for MAI-Transcribe-2.5 and MAI-Transcribe-2.
    /// </summary>
    internal static readonly IReadOnlyList<string> SupportedRegions =
        ["centralindia", "centralus", "eastus", "northeurope", "southeastasia", "swedencentral", "westeurope", "westus", "westus2"];

    // Public, US government and China clouds: Speech resources, regional endpoints and Foundry resources.
    private static readonly string[] AllowedHostSuffixes =
    [
        ".cognitiveservices.azure.com", ".api.cognitive.microsoft.com", ".services.ai.azure.com", ".openai.azure.com",
        ".cognitiveservices.azure.us", ".api.cognitive.microsoft.us", ".services.ai.azure.us", ".openai.azure.us",
        ".cognitiveservices.azure.cn", ".api.cognitive.azure.cn", ".services.ai.azure.cn", ".openai.azure.cn"
    ];

    private static readonly string[] RegionalHostSuffixes =
        [".api.cognitive.microsoft.com", ".api.cognitive.microsoft.us", ".api.cognitive.azure.cn"];

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?$")]
    private static partial Regex ResourceName();

    /// <summary>
    /// The endpoint's base URL (scheme, host and port) when <paramref name="raw"/> is an https URL of an Azure AI host with
    /// no path, query, fragment or credentials, or a resource name, which becomes <c>https://name.cognitiveservices.azure.com</c>.
    /// </summary>
    internal static Uri? Normalize(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 512) return null;
        if (!value.Contains("://", StringComparison.Ordinal))
        {
            if (!ResourceName().IsMatch(value)) return null;
            value = $"https://{value}.cognitiveservices.azure.com";
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
            return null;
        var host = uri.IdnHost.ToLowerInvariant();
        if (!AllowedHostSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal) && host.Length > suffix.Length)) return null;
        return new Uri(uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant());
    }

    /// <summary>The text stored for an endpoint: the normalized base URL without a trailing slash.</summary>
    internal static string Text(Uri endpoint) => endpoint.GetLeftPart(UriPartial.Authority);

    /// <summary>LLM speech's transcribe operation, which runs MAI Transcribe in enhanced mode.</summary>
    internal static Uri TranscriptionUri(Uri endpoint) =>
        new($"{Text(endpoint)}/speechtotext/transcriptions:transcribe?api-version={ApiVersion}");

    /// <summary>The region of a regional endpoint such as <c>westeurope.api.cognitive.microsoft.com</c>; null for a resource's own host.</summary>
    internal static string? Region(Uri endpoint)
    {
        var host = endpoint.IdnHost.ToLowerInvariant();
        var suffix = RegionalHostSuffixes.FirstOrDefault(s => host.EndsWith(s, StringComparison.Ordinal));
        if (suffix is null) return null;
        var region = host[..^suffix.Length];
        return region.Length == 0 || region.Contains('.') ? null : region;
    }

    /// <summary>The region of a regional endpoint that does not offer MAI Transcribe, or null.</summary>
    internal static string? UnsupportedRegion(Uri endpoint) =>
        Region(endpoint) is { } region && !SupportedRegions.Contains(region) ? region : null;
}
