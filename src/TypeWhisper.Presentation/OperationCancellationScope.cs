namespace TypeWhisper.Presentation;

/// <summary>Owns cancellation for one serialized operation and permanently rejects work after closing.</summary>
/// <remarks>Call mutations on the owning UI thread. Linked caller cancellation may originate elsewhere. The owner drains work before disposal; cancellation never implies completion.</remarks>
public sealed class OperationCancellationScope : IDisposable
{
    private CancellationTokenSource? _current;
    private bool _closed;
    /// <summary>The current operation token, or a non-cancelable token before the first operation.</summary>
    public CancellationToken Token => _current?.Token ?? CancellationToken.None;
    /// <summary>Why the organization ended the current operation, or null. A cancellation by the user takes its place.</summary>
    public string? Refusal { get; private set; }
    /// <summary>Begins the next serialized operation, optionally linked to caller cancellation.</summary>
    public CancellationToken Begin(CancellationToken caller = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        _current?.Dispose();
        Refusal = null;
        _current = CancellationTokenSource.CreateLinkedTokenSource(caller);
        return _current.Token;
    }
    /// <summary>Requests cancellation immediately, without waiting for the owner's operation gate.</summary>
    public void Cancel() { Refusal = null; _current?.Cancel(); }
    /// <summary>Requests cancellation because the organization refuses the operation. One the user already canceled stays canceled.</summary>
    public void Refuse(string reason)
    {
        if (_current is null || (Token.IsCancellationRequested && Refusal is null)) return;
        Refusal = reason;
        _current.Cancel();
    }
    /// <summary>
    /// Judges a finished recording by the policy that applies now. Refused, its operation ends with that reason. An
    /// operation that an earlier refusal ended begins again once nothing refuses it, so its recording is still used.
    /// </summary>
    public void Judge(string? refusal)
    {
        if (refusal is not null) Refuse(refusal);
        else if (Refusal is not null && !_closed) Begin();
    }
    /// <summary>Rejects future operations and requests cancellation of current work.</summary>
    public void Close() { _closed = true; Cancel(); }
    /// <summary>Releases token registrations after the owner has drained its operation.</summary>
    public void Dispose() { _closed = true; _current?.Dispose(); _current = null; }
}
