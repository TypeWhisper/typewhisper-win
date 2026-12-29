namespace TypeWhisper.WinUI.Platform;

/// <summary>Decides once whether a clipboard that is being saved may still be replaced, or whether the caller gave up.</summary>
internal sealed class ClipboardSaving
{
    /// <summary>How long an app may take to hand over what it copied. Longer than any app needs that still answers.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private const int Undecided = 0, Replacing = 1, GivenUp = 2;
    private int _state;

    internal bool Abandoned => Volatile.Read(ref _state) == GivenUp;
    internal bool TryReplace() => Interlocked.CompareExchange(ref _state, Replacing, Undecided) == Undecided;
    internal bool TryAbandon() => Interlocked.CompareExchange(ref _state, GivenUp, Undecided) == Undecided;
}
