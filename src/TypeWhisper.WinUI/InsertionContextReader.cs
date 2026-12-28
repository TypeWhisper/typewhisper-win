using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// Reads the text next to the selection of the focused field, as the macOS app does through accessibility: right before
// a paste to format it, and, for a cloud engine that asks and is allowed to, when a dictation's live stream opens. A
// field without a UI Automation text pattern or a single selection yields no text, and the dictation is pasted
// unchanged. The text is never stored or logged.
internal static class InsertionContextReader
{
    private const int TextPatternId = 10014;
    // UIA timeouts do not bound every text-range call, so a slow provider must not hold up the paste.
    private static readonly TimeSpan ReadLimit = TimeSpan.FromMilliseconds(500);
    // Callers are serialized by the dictation gate, which the time limit releases before a stalled read ends.
    private static Task<FieldText?>? _pending;

    /// <summary>What a read found: whether the focused field is a search field, and its text if it had readable text.</summary>
    private sealed record FieldText(bool IsSearchField, DictationInsertionContext? Text);

    internal static async Task<DictationInsertionContext?> ReadAsync(IntPtr target) =>
        (await ReadFieldAsync(target, DictationInsertionText.ContextLength, forPlugin: false, CancellationToken.None))?.Text;

    /// <summary>
    /// The field a dictation into <paramref name="target"/> goes into, for a plugin: the app and up to
    /// <paramref name="length"/> characters on each side of the selection. Null when the window is no longer in front
    /// or the read does not finish in time; a field without readable text, such as a password field, gives the app alone.
    /// </summary>
    internal static async Task<DictationFieldContext?> ReadForPluginAsync(IntPtr target, uint processId, int length, CancellationToken ct)
    {
        if (length <= 0) throw new ArgumentOutOfRangeException(nameof(length));
        var read = await ReadFieldAsync(target, length, forPlugin: true, ct);
        if (read is null) return null;
        var (processName, appName) = AppNames(processId);
        AppDiagnostics.Write($"plugin.field-context fieldText={read.Text is not null} search={read.IsSearchField}");
        return new()
        {
            AppName = appName, ProcessName = processName, IsSearchField = read.IsSearchField,
            TextBeforeCursor = read.Text?.Before ?? "", TextAfterCursor = read.Text?.After ?? ""
        };
    }

    private static async Task<FieldText?> ReadFieldAsync(IntPtr target, int length, bool forPlugin, CancellationToken ct)
    {
        // A read past its time limit still holds a worker; never queue another one behind a stalled provider.
        if (_pending is { IsCompleted: false }) { AppDiagnostics.Write("insertion.context.skipped-pending"); return null; }
        var timing = new ReadTiming(forPlugin);
        var read = _pending = Task.Run(() => Read(target, length, forPlugin, timing));
        // The result holds text from another app's field; do not keep it reachable once the read is over.
        _ = read.ContinueWith(done => Interlocked.CompareExchange(ref _pending, null, done), TaskScheduler.Default);
        try
        {
            if (await Task.WhenAny(read, Task.Delay(ReadLimit, ct)) == read) return await read;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        if (ct.IsCancellationRequested) return null;
        AppDiagnostics.Write("insertion.context.timeout");
        return null;
    }

    /// <summary>The process name without ".exe" and the app's display name from its file description.</summary>
    private static (string? ProcessName, string? AppName) AppNames(uint processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            var name = process.ProcessName;
            string? description = null;
            // An elevated or protected process does not let us read its module.
            try { description = process.MainModule?.FileVersionInfo.FileDescription?.Trim(); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            return (name, string.IsNullOrWhiteSpace(description) ? name : description);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return (null, null); }
    }

    // Durations of the steps of one read for the local diagnostic log, so a slow insertion shows which step it waited
    // for. A read past its time limit is written when it ends. The total also covers a step that failed.
    private sealed class ReadTiming(bool forPlugin)
    {
        private readonly AppDiagnostics.DictationContext _dictation = AppDiagnostics.CurrentDictation;
        private readonly System.Text.StringBuilder _steps = new();
        private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
        private long _last = System.Diagnostics.Stopwatch.GetTimestamp();

        internal void Step(string key)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            _steps.Append(' ').Append(key).Append('=').Append((long)System.Diagnostics.Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds);
            _last = now;
        }

        internal void Write() => AppDiagnostics.Write(_dictation, (forPlugin ? "plugin.field-context.read" : "insertion.context.read")
            + _steps + " delayMs=" + (long)System.Diagnostics.Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
    }

    private static FieldText? Read(IntPtr target, int length, bool forPlugin, ReadTiming timing)
    {
        timing.Step("queueMs");
        IUIAutomation2? automation = null;
        IUIAutomationElement? element = null;
        object? pattern = null;
        IUIAutomationTextRangeArray? selections = null;
        IUIAutomationTextRange? selection = null, before = null, after = null;
        try
        {
            if (NativeMethods.GetForegroundWindow() != target) return null;
            NativeMethods.GetWindowThreadProcessId(target, out var process);
            if (process == Environment.ProcessId) return null;
            automation = (IUIAutomation2)new CUIAutomation8();
            automation.ConnectionTimeout = 200; automation.TransactionTimeout = 200;
            element = automation.GetFocusedElement();
            timing.Step("focusMs");
            // Focus can lag behind a foreground change; never read another window's field.
            if (element is null || !BelongsTo(automation, element, target)) return new(false, null);
            // Only a plugin asks what kind of field it is; the paste needs the text alone.
            var isSearch = forPlugin && IsSearchField(element);
            timing.Step("windowMs");
            if (element.CurrentIsPassword != 0) return new(isSearch, null);
            pattern = element.GetCurrentPattern(TextPatternId);
            if (pattern is not IUIAutomationTextPattern text) return new(isSearch, null);
            selections = text.GetSelection();
            if (selections is null || selections.Length != 1) return new(isSearch, null);
            selection = selections.GetElement(0);
            timing.Step("fieldMs");
            before = selection.Clone();
            before.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, selection,
                TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);
            before.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start, TextUnit.TextUnit_Character, -length);
            after = selection.Clone();
            after.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start, selection,
                TextPatternRangeEndpoint.TextPatternRangeEndpoint_End);
            after.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, TextUnit.TextUnit_Character, length);
            var beforeText = before.GetText(-1) ?? "";
            var afterText = after.GetText(-1) ?? "";
            timing.Step("textMs");
            // Providers may count characters differently; never look further than the caller asked for.
            if (beforeText.Length > length) beforeText = TrimStart(beforeText, beforeText.Length - length);
            if (afterText.Length > length) afterText = TrimEnd(afterText, length);
            // Focus may move to another control during the read. Its text says nothing about the field that
            // receives the paste, so the paste then goes ahead unformatted.
            var focused = automation.GetFocusedElement();
            try { if (focused is null || automation.CompareElements(element, focused) == 0) return new(isSearch, null); }
            finally { Release(focused); timing.Step("recheckMs"); }
            return new(isSearch, new(beforeText, afterText));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("insertion.context.failed", ex);
            return null;
        }
        finally
        {
            Release(after); Release(before); Release(selection); Release(selections);
            Release(pattern); Release(element); Release(automation);
            timing.Write();
        }
    }

    // Cuts never split a surrogate pair.
    private static string TrimStart(string text, int start) =>
        text[(start < text.Length && char.IsLowSurrogate(text[start]) ? start + 1 : start)..];

    private static string TrimEnd(string text, int length) =>
        text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];

    // Browsers report <input type="search"> and role="searchbox" as the ARIA role searchbox.
    private static bool IsSearchField(IUIAutomationElement element)
    {
        try { return string.Equals(element.CurrentAriaRole, "searchbox", StringComparison.OrdinalIgnoreCase); }
        catch (COMException) { return false; }
    }

    private static bool BelongsTo(IUIAutomation2 automation, IUIAutomationElement element, IntPtr target)
    {
        var walker = automation.RawViewWalker;
        IUIAutomationElement? parent = null;
        try
        {
            var current = element;
            for (var depth = 0; depth < 64; depth++)
            {
                if ((IntPtr)current.CurrentNativeWindowHandle == target) return true;
                var next = walker.GetParentElement(current); Release(parent); parent = next;
                if (next is null) return false;
                current = next;
            }
            return false;
        }
        finally { Release(parent); Release(walker); }
    }

    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
}
