namespace TypeWhisper.Presentation;

/// <summary>
/// Says that a dictation did not start because no other app is in front, until one starts. Pressing the shortcut again
/// neither stacks the hint nor reads it out again.
/// </summary>
/// <param name="show">Shows the hint in place of whatever notice is there, and reads it out.</param>
/// <param name="extend">Lets the visible hint stay longer; false when it is no longer there.</param>
/// <param name="dismiss">Takes the hint away.</param>
public sealed class NoTargetHint(Action<string> show, Func<bool> extend, Action dismiss)
{
    private string? _shown;
    private bool _recording;

    /// <summary>The words of the hint.</summary>
    /// <param name="shortcut">The keys to press, or empty when they are not known.</param>
    public static string Text(string shortcut) => shortcut.Length == 0
        ? Loc.T("Focus a text field in another app, then press your shortcut.")
        : Loc.T("Focus a text field in another app, then press {0}.", shortcut);

    /// <summary>A dictation was asked for, and there is no place for its text.</summary>
    public void Missed(string text)
    {
        if (_shown == text && extend()) return;
        show(text);
        // Last, because showing it replaces the notice before, which can be the hint with other words.
        _shown = text;
    }

    /// <summary>Another notice took the place of the hint.</summary>
    public void Replaced() => _shown = null;

    /// <summary>Follows the recording. The hint ends with the start of one, not while an attempt without a place ends.</summary>
    public void Observe(bool recording)
    {
        var started = recording && !_recording;
        _recording = recording;
        if (!started || _shown is null) return;
        _shown = null;
        dismiss();
    }
}
