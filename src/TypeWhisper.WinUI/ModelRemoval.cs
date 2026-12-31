namespace TypeWhisper.WinUI;

/// <summary>The removal of a model that the user can stop as long as nothing is deleted yet.</summary>
internal sealed class ModelRemoval
{
    private volatile CancellationTokenSource? _request;

    /// <summary>Removes a model. A removal that was stopped ends with <see cref="OperationCanceledException"/>.</summary>
    internal async Task RunAsync(Func<CancellationToken, Task> remove)
    {
        // Never disposed: a recording that starts can still cancel it from another thread while it ends.
        var request = new CancellationTokenSource();
        _request = request;
        try { await remove(request.Token); }
        finally { _request = null; }
    }

    /// <summary>Stops the running removal. Without one, nothing happens.</summary>
    internal void Cancel() => _request?.Cancel();
}
