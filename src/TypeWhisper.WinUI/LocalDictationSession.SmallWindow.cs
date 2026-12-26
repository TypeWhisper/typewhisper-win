using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// The small window of the tray icon can be open while a dictation runs. It never becomes the target of the text.
internal sealed partial class LocalDictationSession
{
    /// <summary>The small window as far as it covers the app the text goes to; null until there is one.</summary>
    internal CoveredDictationTarget? CoveredTarget { get; set; }

    /// <summary>Brings the app of this dictation back to the front if the small window has the focus.</summary>
    /// <returns>False when a key stays down that the app would get, so the text must not go there.</returns>
    internal Task<bool> ReturnToTargetAsync()
    {
        var window = _earlyCapture ? _earlyTarget : _target;
        return CoveredTarget?.ReturnAsync(() => WindowActivation.ActivateAsync(window, ForegroundWindowHistory.ProcessOf(window),
            "delivery.small-window", CancellationToken.None, TimeSpan.FromSeconds(1))) ?? Task.FromResult(true);
    }

    // Opening the small window while the recording is set up is no change of the target. The click on the tray icon
    // brings the taskbar to the front first.
    private nint FrontDuringStart()
    {
        var front = NativeMethods.GetForegroundWindow();
        return ForegroundWindowHistory.IsTaskbar(front) ? _target : CoveredTarget?.Front(_target, front) ?? front;
    }
}
