namespace TypeWhisper.PluginHost;

/// <summary>A download ended because the server sent nothing for a while. It is not a cancellation by the user.</summary>
public sealed class DownloadStalledException(Exception reason)
    : IOException("The download stopped because no more data arrived. Check your internet connection and try again.", reason);

/// <summary>Ends a wait for a server that has gone silent. Only the silence counts, so a slow download keeps going.</summary>
internal static class DownloadSilence
{
    /// <summary>The same as for the model downloads of the plugins.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    public static async Task<T> WithinAsync<T>(TimeSpan limit, Func<CancellationToken, Task<T>> wait, CancellationToken ct)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silence.CancelAfter(limit);
        try { return await wait(silence.Token); }
        // HttpClient.Timeout ends in the same exception.
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw new DownloadStalledException(ex); }
    }
}
