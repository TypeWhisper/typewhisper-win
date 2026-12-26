using Microsoft.UI.Xaml;
using global::Windows.Foundation;

namespace TypeWhisper.WinUI;

/// <summary>Handlers that leave with the window. WinUI does not let go of the handlers of a closed window, and one that
/// uses the window keeps it in memory with everything in it.</summary>
internal static class WindowEvents
{
    private static readonly OpenWindows<Window> Open = new(window => window.Close(), ex => AppDiagnostics.WriteFailure("window.close.failed", ex));

    /// <summary>Every window calls this first, so that <see cref="CloseAll"/> knows it.</summary>
    internal static void Track(this Window window)
    {
        Open.Add(window);
        window.WhenClosed(() => Open.Remove(window));
    }

    internal static void CloseAll() => Open.CloseAll();

    internal static void WhenActivated(this Window window, TypedEventHandler<object, WindowActivatedEventArgs> handler)
    {
        window.Activated += handler;
        window.WhenClosed(() => window.Activated -= handler);
    }

    internal static void WhenClosed(this Window window, Action handler)
    {
        window.Closed += Closed;
        void Closed(object sender, WindowEventArgs args)
        {
            window.Closed -= Closed;
            handler();
        }
    }
}
