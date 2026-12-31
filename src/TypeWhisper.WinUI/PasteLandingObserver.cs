using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// Finds out whether a paste reached the focused field, as the macOS app verifies the paste through accessibility. It
// records the focused field and the text before its caret right before Ctrl+V, then waits until the pasted text shows
// there or the target app took it from the clipboard. The text is only compared and never stored or logged.
internal sealed class PasteLandingObserver : IDisposable
{
    private const int TextPatternId = 10014;
    private const int ContextLength = 64;
    // UIA timeouts do not bound every text-range call, so each read has its own limit.
    private static readonly TimeSpan ReadLimit = TimeSpan.FromMilliseconds(300);
    // Ctrl+V waits for the capture, so without an Enter that depends on it a slow provider gets less time.
    private static readonly TimeSpan QuickReadLimit = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(15);
    private static readonly TimeSpan LandingLimit = TimeSpan.FromMilliseconds(1500);
    // A field without readable text can only show that the target took the text, which takes a fraction of this.
    private static readonly TimeSpan UnreadableLimit = TimeSpan.FromMilliseconds(1000);
    // Elements that never hold typed text. Chat apps still move a paste on a button into their message field, and
    // spreadsheets paste into cells, which are data items.
    private static readonly HashSet<int> WithoutText =
    [
        50000 /* Button */, 50002 /* CheckBox */, 50005 /* Hyperlink */, 50006 /* Image */, 50007 /* ListItem */, 50008 /* List */,
        50009 /* Menu */, 50010 /* MenuBar */, 50011 /* MenuItem */, 50013 /* RadioButton */, 50018 /* Tab */, 50019 /* TabItem */,
        50023 /* Tree */, 50024 /* TreeItem */, 50031 /* SplitButton */
    ];
    private const int DocumentControl = 50030, ValueReadOnlyProperty = 30046;
    private readonly IUIAutomation2 _automation;
    private readonly IUIAutomationElement _field;
    private readonly string? _before;
    private readonly IUIAutomationTextRange? _caret;
    private readonly IntPtr _target;
    private readonly bool _followRedirect, _takesText;
    private readonly (uint Process, int Control, string Class) _kind;
    // The kinds of fields that showed a pasted text since TypeWhisper started.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(uint, int, string), bool> ShowsPastes = new();
    private static readonly TimeSpan TimeToShow = TimeSpan.FromMilliseconds(300);
    private Task? _pending;
    private int _disposed;

    private PasteLandingObserver(IUIAutomation2 automation, IUIAutomationElement field, string? before, IUIAutomationTextRange? caret, IntPtr target,
        bool followRedirect, bool takesText, (uint Process, int Control, string Class) kind)
    {
        _automation = automation; _field = field; _before = before; _caret = caret; _target = target; _followRedirect = followRedirect;
        _takesText = takesText; _kind = kind;
    }

    /// <summary>The process of the field, which reads the clipboard and can differ from the one of its window.</summary>
    internal uint ProcessId => _kind.Process;

    /// <summary>Records the focused field of the target window, or returns null when it cannot be identified. With
    /// <paramref name="followRedirect"/>, Enter may also follow a paste that the app moved into another text field of
    /// the same window. Chat apps do that with text pasted while their message field was not focused.</summary>
    internal static async Task<PasteLandingObserver?> CaptureAsync(IntPtr target, bool followRedirect, bool submit)
    {
        var capture = Task.Run(() => Capture(target, followRedirect));
        if (await Task.WhenAny(capture, Task.Delay(submit ? ReadLimit : QuickReadLimit)) == capture) return await capture;
        AppDiagnostics.Write("paste.landing.capture-timeout");
        _ = capture.ContinueWith(done => done.Result?.Dispose(), TaskScheduler.Default);
        return null;
    }

    /// <summary>Waits until the pasted text shows or <paramref name="targetRead"/> reports that the target took it.
    /// <paramref name="disturbed"/> tells whether another app kept the clipboard open meanwhile, and
    /// <paramref name="keysRefused"/> whether Windows kept Ctrl+V from the app, and <paramref name="readExpected"/> whether
    /// earlier pastes into this app were seen being read.</summary>
    internal async Task<PasteArrival> WaitAsync(string pasted, bool submit, Func<bool> targetRead, Func<bool> disturbed, bool keysRefused, bool readExpected)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var limit = _before is null ? UnreadableLimit : LandingLimit;
        TimeSpan? readAt = null;
        var repeats = PasteEvidence.Shows(null, _before, pasted);
        while (true)
        {
            var state = await ReadAsync();
            var last = clock.Elapsed >= limit;
            var taken = targetRead();
            if (taken) readAt ??= clock.Elapsed;
            // Nobody knows what stood in the field the focus moved to, so the target app has to have taken the text as well.
            var moved = taken && state.FocusText is not null && PasteEvidence.Shows(null, state.FocusText, pasted);
            var look = new PasteEvidence.Look(_before is not null, _takesText, moved || _before is not null && PasteEvidence.Shows(_before, state.Text, pasted, state.Added),
                !string.IsNullOrEmpty(state.Added) || state.Text is not null && state.Text != _before, taken,
                !repeats && ShowsPastes.ContainsKey(_kind), clock.Elapsed - readAt >= TimeToShow, state.Known, state.SameField, disturbed(), keysRefused, readExpected);
            if (PasteEvidence.Decide(look, submit, last) is { } arrival)
            {
                if (look.Shown && !moved) ShowsPastes.TryAdd(_kind, true);
                AppDiagnostics.Write(arrival.Unchecked ? "paste.landing.unchecked" : !arrival.Arrived ? look.TargetRead ? "paste.landing.read-without-text" : "paste.landing.unconfirmed"
                    : !look.Shown ? "paste.landing.taken" : moved ? "paste.landing.redirected" : "paste.landing.shown");
                // An app that moves a paste on a button into its message field keeps the focus there, so Enter reaches it.
                return moved && _followRedirect ? arrival with { SameField = true } : arrival;
            }
            await Task.Delay(PollInterval);
        }
    }

    private readonly record struct FieldState(bool Known, bool SameField, string? Text, string? FocusText, string? Added);

    // A read past its limit still holds a worker; the next poll waits for it instead of starting another, so Dispose
    // releases the COM objects only after the last one ended.
    private async Task<FieldState> ReadAsync()
    {
        if (_pending is { IsCompleted: false } stalled && await Task.WhenAny(stalled, Task.Delay(ReadLimit)) != stalled) return default;
        var read = Task.Run(Read);
        _pending = read;
        return await Task.WhenAny(read, Task.Delay(ReadLimit)) == read ? await read : default;
    }

    private FieldState Read()
    {
        if (Volatile.Read(ref _disposed) != 0) return default;
        IUIAutomationElement? focused = null;
        try
        {
            // The recorded field shows the text even when the focus has moved on.
            string? added = null;
            var text = _before is null ? null : BeforeCaret(_field, selection => added = Added(selection));
            focused = _automation.GetFocusedElement();
            if (focused is null) return new(false, false, text, null, added);
            if (_automation.CompareElements(_field, focused) != 0) return new(true, true, text, null, added);
            // Web apps can replace their field for a paste, and chat apps move the focus into their message field.
            return new(true, false, text, focused.CurrentIsPassword == 0 && AutomationElementWindow.Contains(_automation, focused, _target)
                ? BeforeCaret(focused) : null, added);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return default; }
        finally { Release(focused); }
    }

    // The end of what stands between the caret before the paste and the caret now.
    private string? Added(IUIAutomationTextRange selection)
    {
        const TextPatternRangeEndpoint start = TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start;
        if (_caret is null || selection.CompareEndpoints(start, _caret, start) <= 0) return null;
        var range = selection.Clone();
        try
        {
            range.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, selection, start);
            range.MoveEndpointByUnit(start, TextUnit.TextUnit_Character, -ContextLength);
            if (range.CompareEndpoints(start, _caret, start) < 0) range.MoveEndpointByRange(start, _caret, start);
            return range.GetText(-1);
        }
        finally { Release(range); }
    }

    // A page that is only read has a document with the focus. It gets Ctrl+V too, and nothing is inserted.
    private static bool TakesText(IUIAutomationElement element)
    {
        var type = element.CurrentControlType;
        return !WithoutText.Contains(type)
            && !(type == DocumentControl && element.GetCurrentPropertyValueEx(ValueReadOnlyProperty, 1) is true);
    }

    private static PasteLandingObserver? Capture(IntPtr target, bool followRedirect)
    {
        IUIAutomation2? automation = null;
        IUIAutomationElement? element = null;
        IUIAutomationTextRange? caret = null;
        try
        {
            if (NativeMethods.GetForegroundWindow() != target) return null;
            automation = (IUIAutomation2)new CUIAutomation8();
            automation.ConnectionTimeout = 200; automation.TransactionTimeout = 200;
            element = automation.GetFocusedElement();
            if (element is null || element.CurrentIsPassword != 0 || !AutomationElementWindow.Contains(automation, element, target)) return null;
            var observer = new PasteLandingObserver(automation, element, BeforeCaret(element, selection => caret = selection.Clone()), caret, target, followRedirect, TakesText(element),
                ((uint)element.CurrentProcessId, element.CurrentControlType, element.CurrentClassName ?? ""));
            automation = null; element = null; caret = null;
            return observer;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.Write("paste.landing.capture-failed", ex);
            return null;
        }
        finally { Release(caret); Release(element); Release(automation); }
    }

    // The text right before the single caret or selection, or null when the field exposes none.
    private static string? BeforeCaret(IUIAutomationElement element, Action<IUIAutomationTextRange>? caret = null)
    {
        object? pattern = null;
        IUIAutomationTextRangeArray? selections = null;
        IUIAutomationTextRange? selection = null, before = null;
        try
        {
            pattern = element.GetCurrentPattern(TextPatternId);
            if (pattern is not IUIAutomationTextPattern text) return null;
            selections = text.GetSelection();
            if (selections is null || selections.Length != 1) return null;
            selection = selections.GetElement(0);
            // A provider that cannot compare or copy its caret still shows its text.
            try { caret?.Invoke(selection); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            before = selection.Clone();
            before.MoveEndpointByRange(TextPatternRangeEndpoint.TextPatternRangeEndpoint_End, selection,
                TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start);
            before.MoveEndpointByUnit(TextPatternRangeEndpoint.TextPatternRangeEndpoint_Start, TextUnit.TextUnit_Character, -ContextLength);
            var value = before.GetText(-1) ?? "";
            return value.Length > ContextLength ? value[^ContextLength..] : value;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
        finally { Release(before); Release(selection); Release(selections); Release(pattern); }
    }

    // A read still running keeps the COM objects until it ends.
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        void Free() { Release(_caret); Release(_field); Release(_automation); }
        if (_pending is { IsCompleted: false } pending) _ = pending.ContinueWith(_ => Free(), TaskScheduler.Default);
        else Free();
    }

    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
}
