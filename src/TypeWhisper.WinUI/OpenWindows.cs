namespace TypeWhisper.WinUI;

/// <summary>What is open, in the order it opened. WinUI itself does not say which windows an app has.</summary>
internal sealed class OpenWindows<T>(Action<T> close, Action<Exception> failed) where T : class
{
    private readonly List<T> _open = [];

    internal void Add(T window) => _open.Add(window);
    internal void Remove(T window) => _open.Remove(window);

    /// <summary>Closes the newest first. A window that closes another one with it, or opens one, is no problem.</summary>
    internal void CloseAll()
    {
        while (_open.Count > 0)
        {
            var window = _open[^1];
            _open.RemoveAt(_open.Count - 1);
            try { close(window); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { failed(ex); }
        }
    }
}
