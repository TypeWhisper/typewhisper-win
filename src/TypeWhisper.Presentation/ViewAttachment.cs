namespace TypeWhisper.Presentation;

/// <summary>
/// Keeps what a view needs while it is in the visual tree. When a view moves to another parent in one step, WinUI
/// raises Unloaded for the old place after the view is loaded in the new one. Such an Unloaded must not take away what
/// the view still uses, so <see cref="OnUnloaded"/> first asks <paramref name="isLoaded"/>.
/// </summary>
public sealed class ViewAttachment(Func<bool> isLoaded, Action attach, Action detach)
{
    private bool _attached;

    /// <summary>Attaches once, however often the view reports that it is loaded.</summary>
    public void OnLoaded()
    {
        if (_attached) return;
        _attached = true;
        try { attach(); }
        catch { _attached = false; detach(); throw; }
    }

    /// <summary>Detaches when the view has left the visual tree.</summary>
    public void OnUnloaded()
    {
        if (!_attached || isLoaded()) return;
        _attached = false;
        detach();
    }
}
