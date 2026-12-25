namespace TypeWhisper.Plugin.Shared;

/// <summary>Opens a provider connection before the audio is ready, so the transcription does not wait for DNS, TCP and TLS.</summary>
internal static class ConnectionWarmup
{
    /// <summary>
    /// Asks the root of <paramref name="endpoint"/>'s server for its headers through the client that sends the
    /// transcription, which leaves the open connection in that client's pool. The request carries no key, audio, text,
    /// path or query. A failure is dropped: the transcription then opens its own connection and reports what is wrong.
    /// </summary>
    internal static async Task OpenAsync(HttpClient http, string endpoint, CancellationToken ct)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, new Uri(uri, "/"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}
