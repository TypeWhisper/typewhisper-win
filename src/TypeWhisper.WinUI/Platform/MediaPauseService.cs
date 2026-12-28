using System.Runtime.InteropServices;
using TypeWhisper.Core.Interfaces;

namespace TypeWhisper.WinUI.Platform;

/// <summary>
/// Provides media pause service behavior.
/// </summary>
public sealed partial class MediaPauseService : IMediaPauseService
{
    private bool _didPause;

    private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [LibraryImport("user32.dll")]
    private static partial void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    /// <summary>
    /// Pauses media.
    /// </summary>
    public void PauseMedia()
    {
        try
        {
            if (_didPause) return;

            SendMediaPlayPause();
            _didPause = true;
        }
        catch (Exception ex)
        {
            AppDiagnostics.Write("media.pause.failed", ex);
        }
    }

    /// <summary>
    /// Resumes media.
    /// </summary>
    public void ResumeMedia()
    {
        if (!_didPause) return;

        try
        {
            SendMediaPlayPause();
        }
        catch (Exception ex)
        {
            AppDiagnostics.Write("media.resume.failed", ex);
        }
        finally
        {
            _didPause = false;
        }
    }

    private static void SendMediaPlayPause()
    {
        OwnKeyboardInput.Sending(VK_MEDIA_PLAY_PAUSE, SyntheticKeys.HeldModifiers(), InputEventTiming.Now);
        keybd_event(VK_MEDIA_PLAY_PAUSE, 0, KEYEVENTF_EXTENDEDKEY, OwnKeyboardInput.Marker);
        keybd_event(VK_MEDIA_PLAY_PAUSE, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, OwnKeyboardInput.Marker);
    }
}
