using TypeWhisper.Core.Models;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// Dictating on TypeWhisper's own start page. The speech takes the usual way through the dictionary, formatting,
// workflows and History, and the text then appears on the page instead of being pasted.
internal sealed partial class LocalDictationSession
{
    /// <summary>Asked with a window of TypeWhisper when a dictation starts in it: the page that shows the text, or null
    /// when the window shows another page or a text field has the focus.</summary>
    internal Func<IntPtr, DictationPageOutput?>? PageTarget { get; set; }
    // The page while the model was still loading; the user can have left it when the dictation takes over.
    private DictationPageOutput? _earlyPageOutput;
    private DictationPageOutput? _pageOutputAtStart;

    // The text stays in TypeWhisper, so there is no field of another app to read, lock or paste into.
    private bool StaysInTypeWhisper => _setupOutputAtStart is not null || _pageOutputAtStart is not null;

    // A workflow that sends the text to another app does that from here, too.
    private DictationPageOutput? PageOutput => TargetAppAtStart is null ? _pageOutputAtStart : null;

    private DictationPageOutput? PageOutputFor(IntPtr window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        return process == Environment.ProcessId ? PageTarget?.Invoke(window) : null;
    }

    private Task<DictationOutputResult> DeliverToPageAsync(DictationPageOutput page, DictationOutputDelivery delivery, TranscriptionRecord record, float[] samples)
    {
        AppDiagnostics.Write("delivery.page");
        // After a change of the window during the model's start, a workflow action is skipped as everywhere else.
        return page.DeliverAsync(delivery, record, _outputAtStart, () => OutputPreferences.Current, _operationCancellation.Token, samples, 16000,
            _reviewAfterTargetChange || string.IsNullOrWhiteSpace(_workflowAtStart?.TargetActionPluginId) ? null
                : ct => ExecuteWorkflowActionAsync(_workflowActionAtStart, record.FinalText,
                    new ActionContext(record.AppName, record.AppProcessName, record.AppUrl, record.Language, record.RawText), ct));
    }
}
