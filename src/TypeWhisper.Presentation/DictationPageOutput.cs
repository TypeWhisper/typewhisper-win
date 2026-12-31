using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>
/// Dictations shown on one of TypeWhisper's own pages instead of being pasted. It belongs to the app and not to the
/// page, so a text that finishes after the user left the page is there when the page comes back.
/// </summary>
public sealed class DictationPageOutput
{
    /// <summary>The last dictation for the page, or null.</summary>
    public TranscriptionRecord? Latest { get; private set; }

    /// <summary>Whether History keeps <see cref="Latest"/>. Without that, the page is the only place that has the text.</summary>
    public bool Saved { get; private set; }

    /// <summary>Raised when <see cref="Latest"/> or <see cref="Saved"/> changed, on the thread that delivers.</summary>
    public event Action? Changed;

    /// <summary>
    /// Delivers a dictation like <see cref="DictationOutputDelivery"/>, but the text goes to the page where otherwise a
    /// paste goes to a field. Whether to paste into other apps does not matter here, and nothing is copied.
    /// </summary>
    public async Task<DictationOutputResult> DeliverAsync(DictationOutputDelivery delivery, TranscriptionRecord record,
        DictationOutputPreferences atStart, Func<DictationOutputPreferences> current, CancellationToken ct = default,
        float[]? samples = null, int sampleRate = 16000, Func<CancellationToken, Task<WorkflowActionResult>>? action = null)
    {
        var result = await delivery.DeliverAsync(record, atStart with { AutoPaste = true }, () => current() with { AutoPaste = true },
            () => { Show(record, saved: false); return Task.FromResult(true); }, ct, samples, sampleRate, action);
        if (!result.Inserted) return result;
        if (result.Saved && Latest?.Id == record.Id) Show(result.Record, saved: true);
        var storage = result.Saved ? Loc.T("Saved to History.") : Loc.T("Not saved to History.");
        if (result.StorageWarning is { } warning) storage += " " + warning;
        return result with { Message = Loc.T("Shown in TypeWhisper.") + " " + storage };
    }

    /// <summary>Takes the text off the page.</summary>
    public void Clear() { if (Latest is not null) Show(null, saved: false); }

    /// <summary>Takes a text off the page that was saved to History and has been deleted there since.</summary>
    public void ClearIfDeleted(IEnumerable<TranscriptionRecord> history)
    {
        if (Saved && Latest is { } latest && history.All(record => record.Id != latest.Id)) Clear();
    }

    private void Show(TranscriptionRecord? record, bool saved)
    {
        Latest = record;
        Saved = saved;
        Changed?.Invoke();
    }
}
