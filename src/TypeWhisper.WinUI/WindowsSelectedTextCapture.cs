using System.Diagnostics;
using System.Runtime.InteropServices;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// Capture and all clipboard continuations belong to the owning WinUI thread. The caller captures
// HWND/PID at shortcut admission; this adapter never activates a window or uses existing clipboard text.
internal sealed class WindowsSelectedTextCapture(IntPtr ownerHandle)
{
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;

    /// <summary>Whether the app marked its last copied selection as private.</summary>
    internal bool SelectionIsPrivate { get; private set; }

    /// <summary>How long the workflow palette waits for the clipboard, once for its turn and once for the text.</summary>
    internal static readonly TimeSpan ClipboardTimeout = TimeSpan.FromSeconds(3);

    /// <param name="turn">How long to wait for the clipboard while a paste or another read uses it, or null for as long as it takes.</param>
    /// <exception cref="TimeoutException">The clipboard was still in use.</exception>
    internal async Task<string> CaptureAsync(IntPtr originalWindow, uint originalProcessId, CancellationToken ct = default, TimeSpan? turn = null)
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("Selected-text capture must run on the owning UI thread.");
        if (originalWindow == IntPtr.Zero || originalProcessId == 0 || originalProcessId == (uint)Environment.ProcessId)
            throw new InvalidOperationException(Loc.T("Select text in another application before running this workflow."));
        await WaitForTurnAsync(turn ?? Timeout.InfiniteTimeSpan, ct);
        try
        {
            using var clipboard = new WindowsClipboardTransaction(ownerHandle);
            return await SelectedTextCaptureOperation.RunAsync(new Platform(clipboard, originalWindow, originalProcessId, isPrivate => SelectionIsPrivate = isPrivate), ct);
        }
        finally { ClipboardTextInserter.TransactionGate.Release(); }
    }

    // A read whose app hangs keeps its turn, so the next one must not wait for it without end.
    private static async Task WaitForTurnAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (!await ClipboardTextInserter.TransactionGate.WaitAsync(timeout, ct)) throw new TimeoutException("The clipboard is still in use.");
    }

    /// <summary>Reads the text that is already in the clipboard, without copying anything. The app that copied it can hang,
    /// so the caller waits only for a while. The clipboard stays reserved until the read has ended.</summary>
    /// <exception cref="TimeoutException">The clipboard was still in use, or the app did not hand over its text in time.</exception>
    internal static async Task<ClipboardTextState> ReadClipboardAsync(CancellationToken ct = default)
    {
        await WaitForTurnAsync(ClipboardTimeout, ct);
        return await ReadAsync().WaitAsync(ClipboardTimeout, ct);

        static async Task<ClipboardTextState> ReadAsync()
        {
            try { return await WindowsClipboardTransaction.ReadTextStateInBackgroundAsync().ConfigureAwait(false); }
            finally { ClipboardTextInserter.TransactionGate.Release(); }
        }
    }

    private sealed class Lease(IClipboardLease inner, uint markerSequence) : ISelectedTextCaptureLease
    {
        internal IClipboardLease Inner { get; } = inner;
        public uint MarkerSequenceNumber => markerSequence;
        public void Dispose() => Inner.Dispose();
    }

    private sealed class Platform(WindowsClipboardTransaction clipboard, IntPtr target, uint processId, Action<bool> reportPrivate) : ISelectedTextCapturePlatform
    {
        private static bool ModifiersReleased => !new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }
            .Any(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0);
        private bool SameTarget
        {
            get
            {
                if (NativeMethods.GetForegroundWindow() != target || !NativeMethods.IsWindow(target)) return false;
                NativeMethods.GetWindowThreadProcessId(target, out var currentProcess);
                return currentProcess == processId;
            }
        }
        public bool TargetStillCurrent => SameTarget && ModifiersReleased;
        public async Task<bool> WaitModifiersReleasedAsync(TimeSpan timeout, CancellationToken ct)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < timeout)
            {
                ct.ThrowIfCancellationRequested();
                if (!SameTarget) return false;
                if (ModifiersReleased) return true;
                await Task.Delay(25, ct);
            }
            return false;
        }
        public async Task<ISelectedTextCaptureLease> BeginTemporaryAsync(string marker, CancellationToken ct)
        {
            var inner = await clipboard.BeginTemporaryTextAsync(marker, ct);
            return new Lease(inner, clipboard.ExpectedSequence(inner));
        }
        public bool OwnsMarker(ISelectedTextCaptureLease lease) => clipboard.IsCurrent(((Lease)lease).Inner);
        public uint SendCopy()
        {
            if (!TargetStillCurrent) return 0;
            var keys = new SyntheticKeys(NativeMethods.GetWindowThreadProcessId(target, out _));
            NativeMethods.Input[] inputs = keys.Press(0x11, 0x43);
            var sent = NativeMethods.SendInput(4, inputs, Marshal.SizeOf<NativeMethods.Input>());
            if (sent is > 0 and < 4)
            {
                NativeMethods.Input[] release = [keys.Up(0x43), keys.Up(0x11)];
                NativeMethods.SendInput(2, release, Marshal.SizeOf<NativeMethods.Input>());
            }
            return sent;
        }
        public uint ClipboardSequenceNumber => NativeMethods.GetClipboardSequenceNumber();
        private bool VerifyOwner(IntPtr window)
        {
            if (!TargetStillCurrent || window == IntPtr.Zero) return false;
            NativeMethods.GetWindowThreadProcessId(window, out var ownerProcess);
            // Standard editors may publish through a hidden same-process OLE clipboard broker.
            // Bind ownership to the original process and unchanged foreground HWND/PID; this
            // does not lock a particular field or tab within that process.
            return ownerProcess == processId;
        }
        public async Task<SelectedClipboardState> ReadClipboardAsync(CancellationToken ct)
        {
            var state = await clipboard.ReadTextStateAsync(ct, SelectedTextCaptureOperation.MaxInputCharacters + 1);
            reportPrivate(state.IsPrivate);
            return new(state.Text, state.SequenceNumber, VerifyOwner(state.OwnerWindow));
        }
        public async Task<bool> AcceptCopiedSequenceAsync(ISelectedTextCaptureLease lease, SelectedClipboardState state) =>
            state.SourceOwnerVerified && state.SequenceNumber != lease.MarkerSequenceNumber
            && await clipboard.TryAcceptCopiedSequenceAsync(((Lease)lease).Inner, state.SequenceNumber, VerifyOwner);
        public async Task RestoreAsync(ISelectedTextCaptureLease lease) =>
            _ = await clipboard.RestoreAsync(((Lease)lease).Inner, CancellationToken.None);
        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
    }
}
