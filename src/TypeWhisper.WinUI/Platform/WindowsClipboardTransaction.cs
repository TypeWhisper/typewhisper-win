using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TypeWhisper.WinUI.Platform;

internal interface IClipboardLease : IDisposable
{
}

internal enum ClipboardRestoreResult
{
    Restored,
    ClipboardChanged
}

internal readonly record struct ClipboardTextState(string? Text, uint SequenceNumber, IntPtr OwnerWindow = default, bool IsPrivate = false);

internal sealed class WindowsClipboardTransaction : IDisposable
{
    internal const string ExcludeClipboardContentFromMonitorProcessing =
        "ExcludeClipboardContentFromMonitorProcessing";
    internal const string CanIncludeInClipboardHistory = "CanIncludeInClipboardHistory";
    internal const string EnterpriseDataProtectionId = "EnterpriseDataProtectionId";

    private static readonly TimeSpan ClipboardRetryDelay = TimeSpan.FromMilliseconds(25);
    // Another app can keep the clipboard open for longer than a moment, for example the one of a remote desktop session.
    private static readonly TimeSpan BusyLimit = TimeSpan.FromSeconds(1.5);
    // Nobody waits for the previous content to come back, and giving up would lose it.
    private static readonly TimeSpan RestoreBusyLimit = TimeSpan.FromSeconds(3);
    private const int MaxClipboardRestoreAttempts = 3;

    private readonly Action<uint, IntPtr>? _handleReleaseObserver;
    private readonly IntPtr _ownerHandle;
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    public WindowsClipboardTransaction(IntPtr ownerHandle)
    {
        if (ownerHandle == IntPtr.Zero) throw new ArgumentException("A clipboard owner window is required.", nameof(ownerHandle));
        _ownerHandle = ownerHandle;
        _handleReleaseObserver = null;
    }
    private bool _disposed;


    /// <summary>Saves the clipboard and replaces it with the text. The app that copied last may hand over its content only
    /// now, and may hang, so this runs on another thread and gives up after a while. A save that ends later changes
    /// nothing.</summary>
    /// <exception cref="TimeoutException">The app that copied last did not hand over its content in time.</exception>
    public async Task<IClipboardLease> BeginTemporaryTextAsync(string text, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        RequireOwnerThread();
        cancellationToken.ThrowIfCancellationRequested();
        var saving = new ClipboardSaving();
        var work = Task.Run<IClipboardLease>(() =>
        {
            var waiting = Stopwatch.StartNew();
            while (true)
            {
                try { return ExecuteWithOpenClipboardCore(() => BeginTemporaryTextCore(text, saving)); }
                catch (ClipboardBusyException) when (waiting.Elapsed < BusyLimit && !saving.Abandoned) { Thread.Sleep(ClipboardRetryDelay); }
            }
        }, CancellationToken.None);
        if (await Task.WhenAny(work, Task.Delay(ClipboardSaving.Limit, cancellationToken)) != work && saving.TryAbandon())
        {
            _ = work.ContinueWith(late => late.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("The app that owns the clipboard did not hand over its content in time.");
        }
        return await work;
    }

    public Task SetPersistentTextAsync(string text, CancellationToken cancellationToken) =>
        WithOpenClipboardAsync<object?>(() =>
        {
            ReplaceClipboardWithTextCore(text, excludeFromHistory: false);
            return null;
        }, cancellationToken);

    public Task<bool> CommitTemporaryTextAsync(
        IClipboardLease lease,
        string text,
        CancellationToken cancellationToken)
    {
        var windowsLease = RequireLease(lease);
        return WithOpenClipboardAsync(() =>
        {
            if (windowsLease.IsCompleted)
                return true;

            if (NativeMethods.GetClipboardSequenceNumber() != windowsLease.ExpectedSequenceNumber)
            {
                windowsLease.CompleteWithoutRestore();
                return false;
            }

            if (!NativeMethods.EmptyClipboard())
                throw LastClipboardError("Could not clear the clipboard for the copy fallback.");

            try
            {
                SetUnicodeTextCore(text);
                windowsLease.CompleteWithoutRestore();
                return true;
            }
            catch
            {
                TryRollbackSnapshotCore(windowsLease);
                throw;
            }
        }, cancellationToken);
    }

    public Task<ClipboardRestoreResult> RestoreAsync(
        IClipboardLease lease,
        CancellationToken cancellationToken)
    {
        var windowsLease = RequireLease(lease);
        return WithOpenClipboardAsync(() =>
        {
            if (windowsLease.IsCompleted)
                return ClipboardRestoreResult.Restored;

            if (NativeMethods.GetClipboardSequenceNumber() != windowsLease.ExpectedSequenceNumber)
            {
                windowsLease.CompleteWithoutRestore();
                return ClipboardRestoreResult.ClipboardChanged;
            }

            RestoreSnapshotCore(windowsLease);
            return ClipboardRestoreResult.Restored;
        }, cancellationToken, RestoreBusyLimit);
    }

    public Task<ClipboardTextState> ReadTextStateAsync(CancellationToken cancellationToken, int? maxCharacters = null) =>
        WithOpenClipboardAsync(() => ReadTextStateCore(maxCharacters), cancellationToken);

    /// <summary>Reads the text on another thread. An app that writes its text only when it is asked for can keep the
    /// reading thread waiting, so this must not be the UI thread. Nothing can stop the read once it runs.</summary>
    internal static Task<ClipboardTextState> ReadTextStateInBackgroundAsync() => Task.Run(() =>
    {
        var waiting = Stopwatch.StartNew();
        while (!NativeMethods.OpenClipboard(IntPtr.Zero))
        {
            if (waiting.Elapsed >= BusyLimit) throw new ClipboardBusyException(Marshal.GetLastPInvokeError());
            // The clipboard belongs to the thread that opens it, so the thread must stay the same.
            Thread.Sleep(ClipboardRetryDelay);
        }
        try { return ReadTextStateCore(null); }
        finally { NativeMethods.CloseClipboard(); }
    });

    private static ClipboardTextState ReadTextStateCore(int? maxCharacters)
    {
        string? text = null;
        var textHandle = NativeMethods.GetClipboardData(NativeMethods.CF_UNICODETEXT);
        if (textHandle != IntPtr.Zero)
        {
            var textPointer = NativeMethods.GlobalLock(textHandle);
            if (textPointer == IntPtr.Zero)
                throw LastClipboardError("Could not read Unicode text from the clipboard.");

            try
            {
                if (maxCharacters is { } maximum)
                {
                    if (maximum <= 0) throw new ArgumentOutOfRangeException(nameof(maxCharacters));
                    var bytes = ClipboardGlobalSize(textHandle).ToUInt64();
                    var available = (int)Math.Min(bytes / 2, (ulong)maximum);
                    var length = 0;
                    while (length < available && Marshal.ReadInt16(textPointer, checked(length * 2)) != 0) length++;
                    text = Marshal.PtrToStringUni(textPointer, length);
                }
                else text = Marshal.PtrToStringUni(textPointer);
            }
            finally
            {
                NativeMethods.GlobalUnlock(textHandle);
            }
        }

        // An app can write a format only when it is asked for, which changes the sequence number.
        var isPrivate = IsPrivateCore();
        return new ClipboardTextState(text, NativeMethods.GetClipboardSequenceNumber(), ClipboardOwner(), isPrivate);
    }

    // Password managers keep their text out of the clipboard history with one of these formats.
    private static bool IsPrivateCore()
    {
        if (NativeMethods.IsClipboardFormatAvailable(NativeMethods.RegisterClipboardFormat(ExcludeClipboardContentFromMonitorProcessing))) return true;
        var history = NativeMethods.RegisterClipboardFormat(CanIncludeInClipboardHistory);
        if (!NativeMethods.IsClipboardFormatAvailable(history)) return false;
        // Only a readable value other than 0 allows the history.
        var handle = NativeMethods.GetClipboardData(history);
        if (handle == IntPtr.Zero || ClipboardGlobalSize(handle).ToUInt64() < sizeof(int)) return true;
        var value = NativeMethods.GlobalLock(handle);
        if (value == IntPtr.Zero) return true;
        try { return Marshal.ReadInt32(value) == 0; }
        finally { NativeMethods.GlobalUnlock(handle); }
    }

    internal uint ExpectedSequence(IClipboardLease lease) => RequireLease(lease).ExpectedSequenceNumber;

    internal Task<bool> TryAcceptCopiedSequenceAsync(IClipboardLease lease, uint sequenceNumber, Func<IntPtr, bool> verifyOwner)
    {
        var current = RequireLease(lease);
        return WithOpenClipboardAsync(() =>
        {
            if (current.IsCompleted || NativeMethods.GetClipboardSequenceNumber() != sequenceNumber
                || !verifyOwner(ClipboardOwner())) return false;
            current.ExpectedSequenceNumber = sequenceNumber;
            return true;
        }, CancellationToken.None);
    }

    [DllImport("kernel32.dll", EntryPoint = "GlobalSize", SetLastError = true)]
    private static extern UIntPtr ClipboardGlobalSize(IntPtr handle);
    [DllImport("user32.dll", EntryPoint = "GetClipboardOwner")]
    private static extern IntPtr ClipboardOwner();

    public void AcceptSequence(IClipboardLease lease, uint sequenceNumber)
    {
        var windowsLease = RequireLease(lease);
        if (!windowsLease.IsCompleted)
            windowsLease.ExpectedSequenceNumber = sequenceNumber;
    }

    internal bool IsCurrent(IClipboardLease lease)
    {
        var current = RequireLease(lease);
        return !current.IsCompleted && current.HasExpectedSequenceNumber
            && NativeMethods.GetClipboardSequenceNumber() == current.ExpectedSequenceNumber;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
    }

    private WindowsClipboardLease BeginTemporaryTextCore(string text, ClipboardSaving saving)
    {
        var excludeFormat = NativeMethods.RegisterClipboardFormat(
            ExcludeClipboardContentFromMonitorProcessing);
        if (excludeFormat == 0)
            throw LastClipboardError("Could not register the clipboard history exclusion format.");

        var enterpriseFormat = NativeMethods.RegisterClipboardFormat(EnterpriseDataProtectionId);
        if (enterpriseFormat == 0)
            throw LastClipboardError("Could not register the enterprise clipboard metadata format.");

        var snapshot = CaptureSnapshotOrEmptyCore(enterpriseFormat);
        var clipboardCleared = false;
        try
        {
            // The caller went on without this text, so the clipboard has to stay as it is.
            if (!saving.TryReplace()) throw new OperationCanceledException("Saving the clipboard took too long.");
            if (!NativeMethods.EmptyClipboard())
                throw LastClipboardError("Could not clear the clipboard for temporary text insertion.");

            clipboardCleared = true;
            SetExclusionMarkerCore(excludeFormat);
            SetUnicodeTextCore(text);

            if (NativeMethods.GetClipboardSequenceNumber() == 0)
                throw new COMException("Could not obtain the clipboard sequence number.");

            return new WindowsClipboardLease(snapshot);
        }
        catch
        {
            if (clipboardCleared)
            {
                try
                {
                    RestoreSnapshotCore(snapshot);
                }
                catch
                {
                    // Preserve the original exception. The caller logs the insertion failure.
                }
            }

            snapshot.Dispose();
            throw;
        }
    }

    private WindowsClipboardSnapshot CaptureSnapshotOrEmptyCore(uint enterpriseFormat)
    {
        // Never replace an unpreservable clipboard in the new host.
        return CaptureSnapshotCore(enterpriseFormat);
    }

    private WindowsClipboardSnapshot CaptureSnapshotCore(uint enterpriseFormat)
    {
        var entries = new List<ClipboardFormatHandle>();
        var unavailableFormats = new List<UnavailableClipboardFormat>();
        var capturedFormats = new HashSet<uint>();
        string? enterpriseId = null;
        var hasFileDrop = false;
        try
        {
            uint currentFormat = 0;
            while (true)
            {
                Marshal.SetLastPInvokeError(0);
                var nextFormat = NativeMethods.EnumClipboardFormats(currentFormat);
                if (nextFormat == 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != 0)
                        throw ClipboardError("Could not enumerate all clipboard formats.", error);
                    break;
                }

                if (nextFormat == NativeMethods.CF_OWNERDISPLAY)
                {
                    throw new InvalidOperationException(
                        "The clipboard contains owner-display data that cannot be restored independently.");
                }

                if (nextFormat is >= NativeMethods.CF_PRIVATEFIRST and <= NativeMethods.CF_PRIVATELAST
                    or >= NativeMethods.CF_GDIOBJFIRST and <= NativeMethods.CF_GDIOBJLAST)
                {
                    throw new InvalidOperationException(
                        $"The clipboard contains owner-managed format {nextFormat} that cannot be restored independently.");
                }

                if (nextFormat == enterpriseFormat)
                {
                    // CFSTR_ENTERPRISE_ID is WIP metadata exposed through the EDP APIs. It may
                    // intentionally enumerate without a clipboard data handle.
                    enterpriseId = ReadEnterpriseIdCore();
                    currentFormat = nextFormat;
                    continue;
                }

                var sourceHandle = NativeMethods.GetClipboardData(nextFormat);
                if (sourceHandle == IntPtr.Zero)
                {
                    unavailableFormats.Add(new UnavailableClipboardFormat(
                        nextFormat,
                        Marshal.GetLastPInvokeError()));
                    currentFormat = nextFormat;
                    continue;
                }

                var duplicateHandle = DuplicateClipboardHandle(nextFormat, sourceHandle);
                if (duplicateHandle == IntPtr.Zero)
                {
                    throw new InvalidOperationException(
                        $"Could not duplicate clipboard format {DescribeFormat(nextFormat)}.");
                }

                entries.Add(new ClipboardFormatHandle(
                    nextFormat,
                    duplicateHandle,
                    _handleReleaseObserver));
                capturedFormats.Add(nextFormat);
                if (nextFormat == NativeMethods.CF_HDROP)
                    hasFileDrop = NativeMethods.DragQueryFileCount(duplicateHandle, uint.MaxValue, IntPtr.Zero, 0) > 0;
                currentFormat = nextFormat;
            }

            foreach (var unavailableFormat in unavailableFormats)
            {
                if (CanSkipUnavailableFormat(unavailableFormat.Format, hasFileDrop)
                    || CanSkipSynthesizedFormat(unavailableFormat.Format, capturedFormats))
                    continue;

                throw ClipboardError(
                    $"Could not materialize clipboard format " +
                    $"{DescribeFormat(unavailableFormat.Format)}.",
                    unavailableFormat.Error);
            }

            return new WindowsClipboardSnapshot(entries, enterpriseId);
        }
        catch
        {
            foreach (var entry in entries)
                entry.Dispose();
            throw;
        }
    }

    private static string? ReadEnterpriseIdCore()
    {
        var result = NativeMethods.EdpGetEnterpriseIdForClipboard(out var enterpriseIdPointer);
        if (result < 0)
        {
            throw new COMException(
                "Could not read Windows Information Protection clipboard metadata.",
                result);
        }

        if (enterpriseIdPointer == IntPtr.Zero)
            return null;

        try
        {
            return Marshal.PtrToStringUni(enterpriseIdPointer);
        }
        finally
        {
            NativeMethods.HeapFree(
                NativeMethods.GetProcessHeap(),
                0,
                enterpriseIdPointer);
        }
    }

    private static void SetEnterpriseIdCore(string enterpriseId)
    {
        var result = NativeMethods.EdpSetEnterpriseIdForClipboard(enterpriseId);
        if (result < 0)
        {
            throw new COMException(
                "Could not restore Windows Information Protection clipboard metadata.",
                result);
        }
    }

    private static string DescribeFormat(uint format)
    {
        if (format < 0xC000)
            return format.ToString();

        var name = new StringBuilder(256);
        var length = NativeMethods.GetClipboardFormatName(format, name, name.Capacity);
        return length > 0 ? $"{format} ('{name}')" : format.ToString();
    }

    private static bool CanSkipUnavailableFormat(uint unavailableFormat, bool hasFileDrop)
    {
        // Explorer can additionally advertise indexed OLE FileContents, which
        // GetClipboardData cannot materialize. A captured nonempty CF_HDROP
        // already preserves the filesystem objects. Never apply this exception
        // to virtual files (no CF_HDROP), bitmaps, or arbitrary opaque formats.
        if (!hasFileDrop || unavailableFormat < 0xC000) return false;
        var name = new StringBuilder(256);
        return NativeMethods.GetClipboardFormatName(unavailableFormat, name, name.Capacity) > 0
            && name.ToString() == "FileContents";
    }

    // Windows synthesizes these legacy formats from a captured source on restore, so a failed
    // on-demand conversion (typically CF_DIB, #359) loses nothing and must not block insertion.
    // Richer formats (Unicode text, DIBV5 alpha/color profiles, enhanced metafiles) cannot be
    // recreated from their legacy forms and still stop insertion when unavailable.
    private static readonly Dictionary<uint, uint[]> SynthesizedFrom = new()
    {
        [NativeMethods.CF_TEXT] = [NativeMethods.CF_UNICODETEXT, NativeMethods.CF_OEMTEXT],
        [NativeMethods.CF_OEMTEXT] = [NativeMethods.CF_UNICODETEXT, NativeMethods.CF_TEXT],
        [NativeMethods.CF_DIB] = [NativeMethods.CF_DIBV5, NativeMethods.CF_BITMAP],
        [NativeMethods.CF_BITMAP] = [NativeMethods.CF_DIBV5, NativeMethods.CF_DIB],
        [NativeMethods.CF_METAFILEPICT] = [NativeMethods.CF_ENHMETAFILE]
    };

    private static bool CanSkipSynthesizedFormat(uint unavailableFormat, IReadOnlySet<uint> capturedFormats) =>
        SynthesizedFrom.TryGetValue(unavailableFormat, out var sources) && sources.Any(capturedFormats.Contains);

    private static IntPtr DuplicateClipboardHandle(uint format, IntPtr sourceHandle)
    {
        if (format is NativeMethods.CF_ENHMETAFILE or NativeMethods.CF_DSPENHMETAFILE)
            return NativeMethods.CopyEnhMetaFile(sourceHandle, null);

        var duplicationFormat = format switch
        {
            NativeMethods.CF_DSPBITMAP => NativeMethods.CF_BITMAP,
            NativeMethods.CF_DSPMETAFILEPICT => NativeMethods.CF_METAFILEPICT,
            _ => format
        };

        if (duplicationFormat > ushort.MaxValue)
            return IntPtr.Zero;

        return NativeMethods.OleDuplicateData(
            sourceHandle,
            (ushort)duplicationFormat,
            NativeMethods.GMEM_MOVEABLE);
    }

    private static void ReplaceClipboardWithTextCore(string text, bool excludeFromHistory)
    {
        var exclusionFormat = 0u;
        if (excludeFromHistory)
        {
            exclusionFormat = NativeMethods.RegisterClipboardFormat(
                ExcludeClipboardContentFromMonitorProcessing);
            if (exclusionFormat == 0)
                throw LastClipboardError("Could not register the clipboard history exclusion format.");
        }

        if (!NativeMethods.EmptyClipboard())
            throw LastClipboardError("Could not clear the clipboard.");

        SetUnicodeTextCore(text);
        if (excludeFromHistory)
            SetExclusionMarkerCore(exclusionFormat);
    }

    private static void SetUnicodeTextCore(string text)
    {
        var byteCount = checked((nuint)((text.Length + 1) * sizeof(char)));
        var textHandle = NativeMethods.GlobalAlloc(
            NativeMethods.GMEM_MOVEABLE | NativeMethods.GMEM_ZEROINIT,
            byteCount);
        if (textHandle == IntPtr.Zero)
            throw LastClipboardError("Could not allocate clipboard text memory.");

        try
        {
            var textPointer = NativeMethods.GlobalLock(textHandle);
            if (textPointer == IntPtr.Zero)
                throw LastClipboardError("Could not lock clipboard text memory.");

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, textPointer, text.Length);
            }
            finally
            {
                NativeMethods.GlobalUnlock(textHandle);
            }

            if (NativeMethods.SetClipboardData(NativeMethods.CF_UNICODETEXT, textHandle) == IntPtr.Zero)
                throw LastClipboardError("Could not set Unicode clipboard text.");

            textHandle = IntPtr.Zero;
        }
        finally
        {
            if (textHandle != IntPtr.Zero)
                NativeMethods.GlobalFree(textHandle);
        }
    }

    private static void SetExclusionMarkerCore(uint exclusionFormat)
    {
        var markerHandle = NativeMethods.GlobalAlloc(
            NativeMethods.GMEM_MOVEABLE | NativeMethods.GMEM_ZEROINIT,
            4);
        if (markerHandle == IntPtr.Zero)
            throw LastClipboardError("Could not allocate the clipboard history exclusion marker.");

        try
        {
            if (NativeMethods.SetClipboardData(exclusionFormat, markerHandle) == IntPtr.Zero)
                throw LastClipboardError("Could not set the clipboard history exclusion marker.");

            markerHandle = IntPtr.Zero;
        }
        finally
        {
            if (markerHandle != IntPtr.Zero)
                NativeMethods.GlobalFree(markerHandle);
        }
    }

    private static void RestoreSnapshotCore(WindowsClipboardLease lease)
    {
        RestoreSnapshotCore(lease.Snapshot);
        lease.CompleteAfterRestore();
    }

    private static void RestoreSnapshotCore(WindowsClipboardSnapshot snapshot)
    {
        for (var attempt = 0; attempt < MaxClipboardRestoreAttempts; attempt++)
        {
            try
            {
                using var transferSnapshot = snapshot.DuplicateForTransfer();
                if (!NativeMethods.EmptyClipboard())
                {
                    throw LastClipboardError(
                        "Could not clear the clipboard before restoring its contents.");
                }

                transferSnapshot.TransferToClipboard();
                return;
            }
            catch (ExternalException) when (attempt < MaxClipboardRestoreAttempts - 1)
            {
                // A fresh set of transfer handles is used for every retry. Handles already
                // accepted by SetClipboardData remain owned by Windows.
            }
            catch
            {
                // The restore is all or nothing. Some formats without the others could leave text
                // without the marker that keeps it out of clipboard history, or without the
                // enterprise metadata that restricts where it may be pasted; an empty clipboard
                // is the safer state.
                NativeMethods.EmptyClipboard();
                throw;
            }
        }
    }

    private static void TryRollbackSnapshotCore(WindowsClipboardLease lease)
    {
        try
        {
            RestoreSnapshotCore(lease);
        }
        catch
        {
            // Preserve the copy-fallback exception.
        }
    }

    private void RequireOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("Clipboard operations must run on the owning UI thread.");
    }

    private async Task<T> WithOpenClipboardAsync<T>(
        Func<T> action,
        CancellationToken cancellationToken,
        TimeSpan? busyLimit = null)
    {
        ThrowIfDisposed();

        var waiting = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                RequireOwnerThread();
                return ExecuteWithOpenClipboardCore(action);
            }
            catch (ClipboardBusyException) when (waiting.Elapsed < (busyLimit ?? BusyLimit))
            {
                await Task.Delay(ClipboardRetryDelay, cancellationToken);
            }
        }
    }

    private T ExecuteWithOpenClipboardCore<T>(Func<T> action)
    {
        var ownerHandle = _ownerHandle;
        if (!NativeMethods.OpenClipboard(ownerHandle))
            throw new ClipboardBusyException(Marshal.GetLastPInvokeError());

        T result;
        try
        {
            result = action();
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }

        if (result is WindowsClipboardLease lease && !lease.HasExpectedSequenceNumber)
        {
            var sequenceNumber = NativeMethods.GetClipboardSequenceNumber();
            if (sequenceNumber == 0 || NativeMethods.GetClipboardOwner() != ownerHandle)
            {
                lease.CompleteWithoutRestore();
                throw new InvalidOperationException(
                    "The clipboard changed before the temporary write could be confirmed.");
            }

            lease.ExpectedSequenceNumber = sequenceNumber;
            lease.HasExpectedSequenceNumber = true;
        }

        return result;
    }


    private static WindowsClipboardLease RequireLease(IClipboardLease lease) =>
        lease as WindowsClipboardLease
        ?? throw new ArgumentException("The clipboard lease belongs to a different platform.", nameof(lease));

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private static COMException LastClipboardError(string message) =>
        ClipboardError(message, Marshal.GetLastPInvokeError());

    private static COMException ClipboardError(string message, int error) =>
        new($"{message} Win32 error: {error}.", HResultFromWin32(error));

    private static int HResultFromWin32(int error) =>
        error <= 0 ? error : unchecked((int)(0x80070000u | (uint)error));

    private sealed class ClipboardBusyException(int error)
        : ExternalException("The clipboard is currently in use.", HResultFromWin32(error));

    private readonly record struct UnavailableClipboardFormat(uint Format, int Error);

    private sealed class WindowsClipboardLease(WindowsClipboardSnapshot snapshot) : IClipboardLease
    {
        public WindowsClipboardSnapshot Snapshot { get; } = snapshot;
        public uint ExpectedSequenceNumber { get; set; }
        public bool HasExpectedSequenceNumber { get; set; }
        public bool IsCompleted { get; private set; }

        public void CompleteAfterRestore()
        {
            IsCompleted = true;
            Snapshot.Dispose();
        }

        public void CompleteWithoutRestore()
        {
            IsCompleted = true;
            Snapshot.Dispose();
        }

        public void Dispose() => CompleteWithoutRestore();
    }

    private sealed class WindowsClipboardSnapshot(
        List<ClipboardFormatHandle> entries,
        string? enterpriseId = null) : IDisposable
    {
        private readonly List<ClipboardFormatHandle> _entries = entries;
        private readonly string? _enterpriseId = enterpriseId;
        private bool _disposed;

        public WindowsClipboardSnapshot DuplicateForTransfer()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var duplicates = new List<ClipboardFormatHandle>(_entries.Count);
            try
            {
                foreach (var entry in _entries)
                    duplicates.Add(entry.Duplicate());

                return new WindowsClipboardSnapshot(duplicates, _enterpriseId);
            }
            catch
            {
                foreach (var duplicate in duplicates)
                    duplicate.Dispose();
                throw;
            }
        }

        public void TransferToClipboard()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var entry in _entries)
                entry.TransferToClipboard();

            if (_enterpriseId is not null)
                SetEnterpriseIdCore(_enterpriseId);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            foreach (var entry in _entries)
                entry.Dispose();
        }
    }

    private sealed class ClipboardFormatHandle(
        uint format,
        IntPtr handle,
        Action<uint, IntPtr>? releaseObserver) : IDisposable
    {
        private IntPtr _handle = handle;

        public ClipboardFormatHandle Duplicate()
        {
            ObjectDisposedException.ThrowIf(_handle == IntPtr.Zero, this);
            var duplicateHandle = DuplicateClipboardHandle(format, _handle);
            if (duplicateHandle == IntPtr.Zero)
            {
                throw new COMException(
                    $"Could not duplicate clipboard format {DescribeFormat(format)} for restoration.");
            }

            return new ClipboardFormatHandle(format, duplicateHandle, releaseObserver);
        }

        public void TransferToClipboard()
        {
            if (_handle == IntPtr.Zero)
                return;

            if (NativeMethods.SetClipboardData(format, _handle) == IntPtr.Zero)
            {
                throw LastClipboardError(
                    $"Could not restore clipboard format {DescribeFormat(format)}.");
            }

            _handle = IntPtr.Zero;
        }

        public void Dispose()
        {
            var handleToRelease = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (handleToRelease == IntPtr.Zero)
                return;

            try
            {
                ReleaseClipboardHandle(format, handleToRelease);
            }
            finally
            {
                releaseObserver?.Invoke(format, handleToRelease);
            }
        }

        private static void ReleaseClipboardHandle(uint clipboardFormat, IntPtr clipboardHandle)
        {
            switch (clipboardFormat)
            {
                case NativeMethods.CF_BITMAP:
                case NativeMethods.CF_DSPBITMAP:
                case NativeMethods.CF_PALETTE:
                    NativeMethods.DeleteObject(clipboardHandle);
                    return;

                case NativeMethods.CF_ENHMETAFILE:
                case NativeMethods.CF_DSPENHMETAFILE:
                    NativeMethods.DeleteEnhMetaFile(clipboardHandle);
                    return;

                case NativeMethods.CF_METAFILEPICT:
                case NativeMethods.CF_DSPMETAFILEPICT:
                    ReleaseMetafilePict(clipboardHandle);
                    return;

                default:
                    NativeMethods.GlobalFree(clipboardHandle);
                    return;
            }
        }

        private static void ReleaseMetafilePict(IntPtr clipboardHandle)
        {
            var dataPointer = NativeMethods.GlobalLock(clipboardHandle);
            if (dataPointer != IntPtr.Zero)
            {
                try
                {
                    var metafile = Marshal.PtrToStructure<NativeMethods.METAFILEPICT>(dataPointer);
                    if (metafile.Metafile != IntPtr.Zero)
                        NativeMethods.DeleteMetaFile(metafile.Metafile);
                }
                finally
                {
                    NativeMethods.GlobalUnlock(clipboardHandle);
                }
            }

            NativeMethods.GlobalFree(clipboardHandle);
        }
    }
}
