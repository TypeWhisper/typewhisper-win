namespace TypeWhisper.Core.Services.Sync;

/// <summary>Runs the file work of a pass away from the caller, who can stop waiting for a folder that does not answer.</summary>
internal static class CloudFolderSyncWork
{
    /// <summary>How long a canceled pass may take to end on its own.</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Returns the result, or throws once <paramref name="ct"/> is canceled. Work that still hangs then is left behind.
    /// It must check <paramref name="ct"/> before everything it writes, because it can go on much later.
    /// </summary>
    internal static async Task<T> RunAsync<T>(Func<T> work, CancellationToken ct)
    {
        var running = Task.Run(work, ct);
        try { return await running.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!running.IsCompleted)
        {
            await Task.WhenAny(running, Task.Delay(Grace, CancellationToken.None)).ConfigureAwait(false);
            // Nobody waits for it any more, so its error is taken note of here.
            _ = running.ContinueWith(ended => ended.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            throw;
        }
    }
}
