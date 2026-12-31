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
    private static readonly TimeSpan SettleLimit = TimeSpan.FromMilliseconds(120);
    // Ctrl+V would be lost while another app keeps the clipboard, so it waits for that longer.
    private static readonly TimeSpan BusyLimit = TimeSpan.FromSeconds(1);
    // Most apps read within a few milliseconds. After that a short sleep keeps the processor free.
    private static readonly TimeSpan CloseWatch = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan WatchLimit = TimeSpan.FromSeconds(4);
    private static volatile bool _listenerSeen;
    // Whether an app that was pasted into reads every new content as well. Its read of the new content says nothing about
    // the paste, so it has to be over before Ctrl+V. The first paste into an app waits once to find out.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, bool> TargetListens = [];
    // Apps whose read after a paste was seen. Some open the clipboard without a window, and theirs never is.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, bool> TargetReads = [];

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly uint _own = (uint)Environment.ProcessId;
    private readonly HashSet<uint> _targets = [];
    private readonly ClipboardSightings _seen = new();
    private volatile bool _disposed;
    private readonly uint _target;
    private long _pastedAt;

    internal ClipboardReadWatch(IntPtr target)
    {
        if (target != IntPtr.Zero) NativeMethods.GetWindowThreadProcessId(target, out _target);
        Add(target);
        new Thread(Watch) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Clipboard paste watch" }.Start();
    }

    /// <summary>The target app opened the clipboard after the paste was sent.</summary>
    internal bool TargetRead => _seen.TargetRead;

    /// <summary>Another app had the clipboard open when the target was about to read it, or kept it open for long after that.</summary>
    internal bool Disturbed => _seen.Disturbed;

    /// <summary>An earlier paste into the target was seen being read, so this one should be as well.</summary>
    internal bool ReadExpected { get; private set; }

    /// <summary>Waits until other apps are done with the new content: at once on most PCs, about 20 ms where an app reads
    /// every new content, and once for each app that is pasted into. Returns false when another app still has the clipboard
    /// open after a second.</summary>
    internal Task<bool> SettleAsync()
    {
        var known = TargetListens.TryGetValue(_target, out var listens);
        // A target that listens gets twice the time to begin, because its own read must not pass for the paste.
        var time = known && listens && !_seen.TargetOpened ? 2 * ClipboardSightings.ListenerTime : ClipboardSightings.ListenerTime;
        var waits = !known || listens || _listenerSeen;
        if (_seen.IsQuiet(Elapsed) && !_seen.TargetOpen && (!waits || Elapsed >= time)) return Task.FromResult(true);
        return Task.Run(() =>
        {
            while (Elapsed is var elapsed && elapsed < BusyLimit)
            {
                var early = elapsed < SettleLimit;
                if (_seen.IsQuiet(elapsed) && !(early && (_seen.TargetOpen || waits && elapsed < (_seen.TargetOpened ? ClipboardSightings.ListenerTime : time)))) break;
                if (early) Thread.SpinWait(200);
                else Thread.Sleep(1);
            }
            if (_target != 0 && (_seen.TargetOpened || !known)) TargetListens[_target] = _seen.TargetOpened || listens;
            return !_seen.OtherOpen;
        });
    }

    /// <summary>Counts reads from now on. The focused field can belong to another process than its window.</summary>
    internal void BeginPaste(uint fieldProcess)
    {
        lock (_targets) if (fieldProcess != 0) _targets.Add(fieldProcess);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(0, ref info)) Add(info.Focus);
        if (_seen.TargetOpened) TargetListens[_target] = true;
        lock (_targets) ReadExpected = _targets.Any(TargetReads.ContainsKey);
        _pastedAt = Stopwatch.GetTimestamp();
        _seen.BeginPaste(Elapsed);
    }

    internal TimeSpan SincePaste => Stopwatch.GetElapsedTime(_pastedAt);

    private TimeSpan Elapsed => Stopwatch.GetElapsedTime(_started);

    private void Add(IntPtr window)
    {
        if (window == IntPtr.Zero) return;
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        lock (_targets) if (process != 0 && process != _own) _targets.Add(process);
    }

    private void Watch()
    {
        while (true)
        {
            var elapsed = Elapsed;
            if (_disposed && elapsed >= ClipboardSightings.ListenerTime || elapsed >= WatchLimit) break;
            var holder = ClipboardHolder.Nobody;
            var window = GetOpenClipboardWindow();
            if (window != IntPtr.Zero)
            {
                NativeMethods.GetWindowThreadProcessId(window, out var process);
                if (process != 0 && process != _own)
                {
                    lock (_targets) holder = _targets.Contains(process) ? ClipboardHolder.Target : ClipboardHolder.Other;
                    // A slow app is looked at less often, so its next read could be missed.
                    if (holder == ClipboardHolder.Target && !_seen.TargetRead && _pastedAt != 0 && SincePaste < CloseWatch) TargetReads[process] = true;
                }
            }
            _seen.Look(holder, elapsed);
            if (elapsed < CloseWatch || _pastedAt != 0 && SincePaste < CloseWatch) Thread.SpinWait(50);
            else Thread.Sleep(1);
        }
        _seen.Look(ClipboardHolder.Nobody, Elapsed);
        _listenerSeen = _seen.Listener;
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
