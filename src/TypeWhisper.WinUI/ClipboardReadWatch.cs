using System.Diagnostics;
using System.Runtime.InteropServices;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

/// <summary>
/// Watches which app has the clipboard open around a paste. Windows only tells who has it open right now and an app holds
/// it for well under a millisecond, so a thread of its own keeps looking until the paste is settled. An app that opens
/// the clipboard without a window stays invisible. Nothing here reads the clipboard.
/// </summary>
internal sealed class ClipboardReadWatch : IDisposable
{
    // Remote desktop tools read every new clipboard content within this time, most of them twice. An app that pastes
    // meanwhile finds the clipboard in use and gives up without a word. Windows Explorer reads it too, about 55 ms after
    // the change, so waiting longer than needed is no better.
    private static readonly TimeSpan ListenerTime = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan SettleLimit = TimeSpan.FromMilliseconds(120);
    // Most apps read within a few milliseconds. After that a short sleep keeps the processor free.
    private static readonly TimeSpan CloseWatch = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WatchLimit = TimeSpan.FromSeconds(4);
    // Windows Explorer, the clipboard history and remote desktop tools read every new content and are done in about one
    // millisecond. An app that keeps the clipboard this long can have kept the target from reading it.
    private static readonly TimeSpan Disturbance = TimeSpan.FromMilliseconds(20);
    private static volatile bool _listenerSeen;
    // Whether an app that was pasted into reads every new content as well. Its read of the new content says nothing about
    // the paste, so it has to be over before Ctrl+V. The first paste into an app waits once to find out.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, bool> TargetListens = [];

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly uint _own = (uint)Environment.ProcessId;
    private readonly HashSet<uint> _targets = [];
    private volatile bool _pasted, _targetRead, _foreignOpen, _targetOpen, _targetOpened, _disturbed, _disposed;
    private readonly uint _target;
    private long _pastedAt;

    internal ClipboardReadWatch(IntPtr target)
    {
        if (target != IntPtr.Zero) NativeMethods.GetWindowThreadProcessId(target, out _target);
        Add(target);
        new Thread(Watch) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Clipboard paste watch" }.Start();
    }

    /// <summary>The target app opened the clipboard after the paste was sent.</summary>
    internal bool TargetRead => _targetRead;

    /// <summary>Another app had the clipboard open when the paste was sent, or kept it open for long after that.</summary>
    internal bool Disturbed => _disturbed;

    /// <summary>Waits until other apps are done with the new content: at once on most PCs, about 20 ms where an app reads
    /// every new content, and once for each app that is pasted into.</summary>
    internal Task SettleAsync()
    {
        var known = TargetListens.TryGetValue(_target, out var listens);
        // A target that listens gets twice the time to begin, because its own read must not pass for the paste.
        var time = known && listens && !_targetOpened ? 2 * ListenerTime : ListenerTime;
        var waits = !known || listens || _listenerSeen;
        if (!_foreignOpen && !_targetOpen && (!waits || Stopwatch.GetElapsedTime(_started) >= time)) return Task.CompletedTask;
        return Task.Run(() =>
        {
            while (Stopwatch.GetElapsedTime(_started) is var elapsed && elapsed < SettleLimit
                && (_foreignOpen || _targetOpen || waits && elapsed < (_targetOpened ? ListenerTime : time))) Thread.SpinWait(200);
            if (_target != 0 && (_targetOpened || !known)) TargetListens[_target] = _targetOpened || listens;
        });
    }

    /// <summary>Counts reads from now on. The focused field can belong to another process than its window.</summary>
    internal void BeginPaste(uint fieldProcess)
    {
        lock (_targets) if (fieldProcess != 0) _targets.Add(fieldProcess);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(0, ref info)) Add(info.Focus);
        if (_targetOpened) TargetListens[_target] = true;
        _pastedAt = Stopwatch.GetTimestamp();
        _disturbed = _foreignOpen;
        _pasted = true;
    }

    internal TimeSpan SincePaste => Stopwatch.GetElapsedTime(_pastedAt);

    private void Add(IntPtr window)
    {
        if (window == IntPtr.Zero) return;
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        lock (_targets) if (process != 0 && process != _own) _targets.Add(process);
    }

    private void Watch()
    {
        var listener = false;
        TimeSpan? foreignSince = null;
        while (true)
        {
            var elapsed = Stopwatch.GetElapsedTime(_started);
            if (_disposed && elapsed >= ListenerTime || elapsed >= WatchLimit) break;
            var window = GetOpenClipboardWindow();
            var (foreign, opened) = (false, false);
            if (window != IntPtr.Zero)
            {
                NativeMethods.GetWindowThreadProcessId(window, out var process);
                if (process != 0 && process != _own)
                {
                    bool target;
                    lock (_targets) target = _targets.Contains(process);
                    if (!target) { foreign = true; listener |= elapsed < ListenerTime; }
                    else if (_pasted) _targetRead = true;
                    else _targetOpened = opened = true;
                }
            }
            _foreignOpen = foreign;
            _targetOpen = opened;
            if (!foreign) foreignSince = null;
            else if (elapsed - (foreignSince ??= elapsed) >= Disturbance && _pasted) _disturbed = true;
            if (elapsed < CloseWatch) Thread.SpinWait(50);
            else Thread.Sleep(1);
        }
        _foreignOpen = false;
        _listenerSeen = listener;
    }

    public void Dispose() => _disposed = true;

    [DllImport("user32.dll")] private static extern IntPtr GetOpenClipboardWindow();
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        internal int Size, Flags;
        internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal int Left, Top, Right, Bottom;
    }
}
