using Microsoft.UI.Windowing;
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
        window.WhenClosed(() => { Open.Remove(window); ReleaseTitleBar(window); });
    }

    // Windows App SDK keeps the pictures of the title bar buttons when a window goes: about 250 graphics objects each time
    // the large window closes. Windows allows a process 10,000 of them, and the app ends when the next window needs more.
    // Without a title bar and a border there is nothing left to keep. The order matters, and nobody should see it.
    private static void ReleaseTitleBar(Window window)
    {
        try
        {
            window.AppWindow.Hide();
            if (AppWindowTitleBar.IsCustomizationSupported()) window.AppWindow.TitleBar.ResetToDefault();
            if (window.AppWindow.Presenter is OverlappedPresenter presenter) presenter.SetBorderAndTitleBar(false, false);
        }
        catch (Exception ex) { AppDiagnostics.WriteFailure("window.title-bar.release-failed", ex); }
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
