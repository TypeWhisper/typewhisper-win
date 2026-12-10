using System.Net.Http;

namespace TypeWhisper.PluginHost;

/// <summary>How the host downloads plugins that only Premium can download.</summary>
/// <param name="HasAccess">Whether this PC may download them now: with a commercial license or a Premium account.</param>
/// <param name="AuthorizedRequest">
/// A GET request for the URL with the account session or the license, or null without either or for any server other
/// than the account server.
/// </param>
/// <param name="Http">A client that follows no redirects, so the credentials reach no other server.</param>
public sealed record PremiumPluginDownloads(Func<bool> HasAccess, Func<Uri, HttpRequestMessage?> AuthorizedRequest, HttpClient Http)
{
    /// <summary>The headers that prove Premium access: the account session and the commercial license.</summary>
    public static IReadOnlyList<string> CredentialHeaders { get; } =
        ["Authorization", "X-TypeWhisper-License-Key", "X-TypeWhisper-License-Activation"];

    /// <summary>A client for <see cref="Http"/>: no redirects, no cookies, and a timeout long enough for a large archive.</summary>
    public static HttpClient CreateClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };
}

/// <summary>
/// A plugin that only Premium can download could not be downloaded: this PC has no Premium access, or the account
/// server refused it with <see cref="StatusCode"/> 401 (the session ended) or 403 (no Premium).
/// </summary>
public sealed class PremiumPluginDownloadException(int? statusCode)
    : InvalidOperationException(statusCode == 401
        ? "Your Premium account session has ended. Sign in again to install this plugin."
        : "This plugin needs TypeWhisper Premium.")
{
    /// <summary>The account server's answer, or null when the download did not start.</summary>
    public int? StatusCode { get; } = statusCode;

    /// <summary>Whether the account session ended and signing in again would help.</summary>
    public bool SessionEnded => StatusCode == 401;
}
