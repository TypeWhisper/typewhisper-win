namespace TypeWhisper.WinUI;

/// <summary>Who has the clipboard open.</summary>
internal enum ClipboardHolder { Nobody, Target, Other }

/// <summary>What was seen of the clipboard around one paste, and what follows from it. One thread reports what it sees,
/// another one asks. All times count from the change of the clipboard.</summary>
internal sealed class ClipboardSightings
{
    /// <summary>Remote desktop tools read every new clipboard content within this time, most of them twice. An app that pastes
    /// meanwhile finds the clipboard in use and gives up without a word. Windows Explorer reads it too, about 55 ms after
    /// the change, so waiting longer than needed is no better.</summary>
    internal static readonly TimeSpan ListenerTime = TimeSpan.FromMilliseconds(20);
    // Most apps read within a few milliseconds after Ctrl+V. Another app that has the clipboard open right then can have
    // kept the target from it, however short that was.
    private static readonly TimeSpan ReadTime = TimeSpan.FromMilliseconds(15);
    // Windows Explorer, the clipboard history and remote desktop tools read every new content and are done in about one
    // millisecond. An app that keeps the clipboard this long can have kept the target from reading it later as well.
    private static readonly TimeSpan Disturbance = TimeSpan.FromMilliseconds(20);
    // An app that reads twice opens the clipboard again right away.
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(5);

    private const long Never = -1;
    private long _pasted = Never, _otherLast = Never, _otherSince = Never;
    private volatile bool _targetRead, _targetOpen, _targetOpened, _otherOpen, _disturbed, _listener;

    /// <summary>The target opened the clipboard after the paste.</summary>
    internal bool TargetRead => _targetRead;
    /// <summary>The target has it open, before the paste.</summary>
    internal bool TargetOpen => _targetOpen;
    /// <summary>The target had it open before the paste, so it reads every new content.</summary>
    internal bool TargetOpened => _targetOpened;
    /// <summary>Another app has it open.</summary>
    internal bool OtherOpen => _otherOpen;
    /// <summary>Another app read the new content at once.</summary>
    internal bool Listener => _listener;
    /// <summary>Another app had it open when the target was about to read, or kept it for long after the paste.</summary>
    internal bool Disturbed => _disturbed;

    /// <summary>No other app has it open, and none is likely to open it again right away.</summary>
    internal bool IsQuiet(TimeSpan now) => !_otherOpen && (Volatile.Read(ref _otherLast) is var last && (last == Never || now.Ticks - last >= Quiet.Ticks));

    internal void BeginPaste(TimeSpan now)
    {
        if (_otherOpen) _disturbed = true;
        Volatile.Write(ref _pasted, now.Ticks);
    }

    internal void Look(ClipboardHolder holder, TimeSpan now)
    {
        var pasted = Volatile.Read(ref _pasted);
        if (holder == ClipboardHolder.Target)
        {
            if (pasted != Never) _targetRead = true;
            else _targetOpened = true;
        }
        _targetOpen = holder == ClipboardHolder.Target && pasted == Never;
        var other = holder == ClipboardHolder.Other;
        if (other)
        {
            if (now < ListenerTime) _listener = true;
            Volatile.Write(ref _otherLast, now.Ticks);
            if (_otherSince == Never) _otherSince = now.Ticks;
            if (pasted != Never && (now.Ticks - pasted <= ReadTime.Ticks || now.Ticks - _otherSince >= Disturbance.Ticks)) _disturbed = true;
        }
        else _otherSince = Never;
        _otherOpen = other;
    }
}
