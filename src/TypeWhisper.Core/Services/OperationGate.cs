namespace TypeWhisper.Core.Services;

/// <summary>
/// Lets one operation in at a time, like a <see cref="SemaphoreSlim"/> of one, and says when it is free again. An
/// operation reports its result while it still holds the gate, so whoever draws a button by <see cref="CurrentCount"/>
/// has to look again on <see cref="Released"/>.
/// </summary>
public sealed class OperationGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>Raised after the gate became free, on the thread that freed it.</summary>
    public event Action? Released;

    /// <summary>1 while nothing holds the gate, otherwise 0.</summary>
    public int CurrentCount => _semaphore.CurrentCount;

    /// <inheritdoc cref="SemaphoreSlim.Wait(int)"/>
    public bool Wait(int millisecondsTimeout) => _semaphore.Wait(millisecondsTimeout);

    /// <inheritdoc cref="SemaphoreSlim.WaitAsync(CancellationToken)"/>
    public Task WaitAsync(CancellationToken cancellationToken = default) => _semaphore.WaitAsync(cancellationToken);

    /// <inheritdoc cref="SemaphoreSlim.WaitAsync(int, CancellationToken)"/>
    public Task<bool> WaitAsync(int millisecondsTimeout, CancellationToken cancellationToken = default) => _semaphore.WaitAsync(millisecondsTimeout, cancellationToken);

    /// <summary>Frees the gate. A listener that throws does not keep the others from hearing it.</summary>
    public void Release()
    {
        _semaphore.Release();
        foreach (var listener in Released?.GetInvocationList() ?? [])
            try { ((Action)listener)(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Trace.WriteLine("Gate listener failed: " + ex.GetType().Name); }
    }
}
