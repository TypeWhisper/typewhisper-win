using System.Runtime.InteropServices;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal sealed class ClipboardTextInserter(IntPtr owner) : IDisposable
{
    private readonly WindowsClipboardTransaction _clipboard = new(owner);
    private Task _restored = Task.CompletedTask;
    internal static SemaphoreSlim TransactionGate { get; } = new(1, 1);
    /// <summary>Completes once the latest paste restored the previous clipboard. Never faults.</summary>
    internal Task Restored => _restored;
    /// <summary>Returns once the text arrived, or no evidence of it came in time, and with <paramref name="submit"/> once
    /// Enter followed it. Without <paramref name="confirm"/> it returns once Ctrl+V was sent.
    /// The clipboard stays gated until <see cref="Restored"/> completes.</summary>
    internal async Task<ClipboardInsertion> InsertAsync(string text, IntPtr target, Func<bool>? verifyField = null, Func<Task<bool>>? verifyFieldAsync = null,
        bool submit = false, Func<bool>? preserveClipboard = null, bool followPasteRedirect = false, bool submitUnconfirmed = false,
        bool confirm = true)
    {
        var dictation = AppDiagnostics.CurrentDictation;
        await TransactionGate.WaitAsync();
        var releaseNow = true;
        try
        {
            var result = await ClipboardPasteOperation.RunAsync(new Platform(_clipboard, target, verifyField, verifyFieldAsync, followPasteRedirect), text, submit,
                preserveClipboard, submitUnconfirmed, confirm);
            AppDiagnostics.Write(!result.Sent ? "clipboard.paste.rejected" : result.Unchecked ? "clipboard.paste.unchecked" : result.Inserted ? "clipboard.paste.sent"
                : result.TextOnClipboard ? "clipboard.paste.unconfirmed" : "clipboard.paste.unconfirmed-replaced");
            if (result.Sent && submit) AppDiagnostics.Write(result.Submitted ? "clipboard.submit.sent" : "clipboard.submit.skipped");
            _restored = ReleaseAfterRestoreAsync(result.Restored, dictation);
            releaseNow = false;
            return result.Insertion;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppDiagnostics.Write("clipboard.paste.exception", ex); throw; }
        finally { if (releaseNow) TransactionGate.Release(); }
    }
    private static async Task ReleaseAfterRestoreAsync(Task restored, AppDiagnostics.DictationContext dictation)
    {
        try { await restored; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The paste was already sent; a failed restore must not turn it into a delivery failure.
            // The restore usually ends after the dictation, so log it under the dictation that pasted.
            AppDiagnostics.Write(dictation, "clipboard.restore.exception", ex);
        }
        finally { TransactionGate.Release(); }
    }
    public void Dispose() => _clipboard.Dispose();

    private sealed class Platform(WindowsClipboardTransaction clipboard, IntPtr target, Func<bool>? verifyField, Func<Task<bool>>? verifyFieldAsync,
        bool followPasteRedirect) : IClipboardPastePlatform
    {
        private static readonly TimeSpan MinimumHold = TimeSpan.FromMilliseconds(100), UnrecordedLimit = TimeSpan.FromSeconds(1),
            Hold = TimeSpan.FromMilliseconds(500), UnseenHold = TimeSpan.FromSeconds(3);
        private IClipboardLease? _lease;
        private PasteLandingObserver? _landing;
        private ClipboardReadWatch? _watch;
        private bool _keysRefused;
        public Task<bool> VerifyFieldAsync() => verifyFieldAsync?.Invoke() ?? Task.FromResult(true);
        public bool CanPaste => target != IntPtr.Zero && NativeMethods.GetForegroundWindow() == target && (verifyField?.Invoke() ?? true)
            && !new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0);
        public bool ClipboardIsOwned => _lease is not null && clipboard.IsCurrent(_lease);
        public async Task<IDisposable> BeginAsync(string text)
        {
            var lease = await clipboard.BeginTemporaryTextAsync(text, CancellationToken.None);
            _lease = lease;
            _watch = new(target);
            return lease;
        }
        public Task RestoreAsync(IDisposable lease) => clipboard.RestoreAsync((IClipboardLease)lease, CancellationToken.None);
        // Replaces the temporary text, which clipboard history skips, with ordinary text, so it also appears in Win+V.
        public Task<bool> KeepAsync(IDisposable lease, string text) => clipboard.CommitTemporaryTextAsync((IClipboardLease)lease, text, CancellationToken.None);
        // The old clipboard comes back half a second after Ctrl+V at the earliest, and a moment after a late read. An app
        // whose read nobody saw may still be busy, and would paste the old content.
        public Task WaitForPasteAsync(bool unseen)
        {
            var rest = (unseen ? UnseenHold : Hold) - (_watch?.SincePaste ?? TimeSpan.Zero);
            return Task.Delay(rest > MinimumHold ? rest : MinimumHold);
        }
        public async Task<bool> PrepareAsync(bool submit)
        {
            _landing = await PasteLandingObserver.CaptureAsync(target, followPasteRedirect, submit);
            if (_landing is null) AppDiagnostics.Write("paste.landing.unavailable");
            return _landing is not null;
        }
        public async Task<bool> SettleAsync()
        {
            if (_watch is not { } watch || await watch.SettleAsync()) return true;
            AppDiagnostics.Write("clipboard.paste.clipboard-busy");
            return false;
        }
        public void Discard()
        {
            _landing?.Dispose(); _landing = null;
            _watch?.Dispose(); _watch = null;
        }
        public async Task<PasteArrival> WaitForArrivalAsync(string text, bool submit)
        {
            if (_watch is not { } watch) return default;
            using (watch)
            {
                if (_landing is { } landing)
                {
                    _landing = null;
                    using (landing) return await landing.WaitAsync(text, submit, () => watch.TargetRead, () => watch.Disturbed, _keysRefused, watch.ReadExpected);
                }
                // Without a field only the read by the target tells that the text was taken.
                while (!watch.TargetRead && watch.SincePaste < UnrecordedLimit) await Task.Delay(15);
                var taken = watch.TargetRead;
                var unproven = !taken && PasteEvidence.Unchecked(canTell: false, watch.Disturbed, _keysRefused, watch.ReadExpected);
                AppDiagnostics.Write(taken ? "paste.landing.taken" : unproven ? "paste.landing.unchecked" : "paste.landing.unconfirmed");
                return new(taken, SameField: false, unproven);
            }
        }
        private SyntheticKeys Keys => new(NativeMethods.GetWindowThreadProcessId(target, out _));
        public uint SendSubmit()
        {
            var keys = Keys;
            NativeMethods.Input[] inputs = keys.Press(0x0D);
            var sent = NativeMethods.SendInput(2, inputs, Marshal.SizeOf<NativeMethods.Input>());
            if (sent == 1)
            {
                NativeMethods.Input[] release = [keys.Up(0x0D)];
                NativeMethods.SendInput(1, release, Marshal.SizeOf<NativeMethods.Input>());
            }
            return sent;
        }
        public uint SendPaste()
        {
            var keys = Keys;
            NativeMethods.Input[] inputs = keys.Press(0x11, 0x56);
            _watch?.BeginPaste(_landing?.ProcessId ?? 0);
            var sent = NativeMethods.SendInput(4, inputs, Marshal.SizeOf<NativeMethods.Input>());
            // Windows reports keys it kept from an app with higher rights as sent. It hides the key states as well.
            if (_keysRefused = DictationHotkeyRegistration.KeysUnreadable()) AppDiagnostics.Write("clipboard.paste.keys-refused");
            if (sent is > 0 and < 4)
            {
                NativeMethods.Input[] release = [keys.Up(0x56), keys.Up(0x11)];
                NativeMethods.SendInput(2, release, Marshal.SizeOf<NativeMethods.Input>());
            }
            return sent;
        }
    }
}
