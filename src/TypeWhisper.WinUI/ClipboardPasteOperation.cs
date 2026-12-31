using TypeWhisper.Presentation;
using TypeWhisper.Core.Models;

namespace TypeWhisper.WinUI;

internal interface IClipboardPastePlatform
{
    bool CanPaste { get; }
    Task<bool> VerifyFieldAsync() => Task.FromResult(true);
    Task<IDisposable> BeginAsync(string text);
    bool ClipboardIsOwned { get; }
    uint SendPaste();
    /// <summary>Gives the target time after its first read, since an app may open the clipboard more than once. It gets
    /// longer when nobody saw a read, with <paramref name="unseen"/>.</summary>
    Task WaitForPasteAsync(bool unseen);
    /// <summary>Records the focused field, before the clipboard changes. Never throws; returns false when no field could be
    /// recorded.</summary>
    Task<bool> PrepareAsync(bool submit);
    /// <summary>Waits until other apps are done with the new clipboard content. Returns false when one of them still keeps
    /// the clipboard open, so that the target could not read it.</summary>
    Task<bool> SettleAsync();
    /// <summary>Waits for evidence that the paste arrived, or until none can be expected any more.</summary>
    Task<PasteArrival> WaitForArrivalAsync(string text, bool submit);
    /// <summary>Releases what <see cref="PrepareAsync"/> recorded for a paste that was not sent.</summary>
    void Discard();
    /// <summary>Sends Enter down and up, releasing it after a partial send; returns the number of events sent.</summary>
    uint SendSubmit();
    Task RestoreAsync(IDisposable lease);
    /// <summary>Leaves <paramref name="text"/> on the clipboard as ordinary text instead of restoring it. Returns false and
    /// does nothing when the clipboard changed since the paste.</summary>
    Task<bool> KeepAsync(IDisposable lease, string text);
}

/// <summary>Result of a paste. <paramref name="Inserted"/> means that the text arrived, or with <paramref name="Unchecked"/>
/// that the app cannot tell and nothing went wrong. <paramref name="Sent"/> only means that Ctrl+V was sent. <paramref name="Restored"/> completes once the clipboard is settled. <paramref name="Submitted"/>
/// reports a requested Enter that followed the paste, and <paramref name="TextOnClipboard"/> that a paste without
/// evidence left its text there.</summary>
internal readonly record struct ClipboardPasteResult(bool Inserted, Task Restored, bool Submitted = false, bool Sent = false, bool TextOnClipboard = false,
    bool Unchecked = false)
{
    internal ClipboardInsertion Insertion => new(Inserted, Submitted, Sent, TextOnClipboard, Unchecked);
}

/// <summary>Whether the text arrived in the target and whether a requested Enter followed it. Ctrl+V can be
/// <paramref name="Sent"/> without evidence that it arrived; <paramref name="TextOnClipboard"/> tells whether the text
/// then still is on the clipboard. An insertion that is <paramref name="Unchecked"/> counts as inserted, because its app
/// cannot tell and nothing went wrong.</summary>
internal readonly record struct ClipboardInsertion(bool Inserted, bool Submitted, bool Sent, bool TextOnClipboard, bool Unchecked)
{
    internal LastDictationPasteResult Result => Inserted ? LastDictationPasteResult.Pasted
        : !Sent ? LastDictationPasteResult.NotPasted
        : TextOnClipboard ? LastDictationPasteResult.Unconfirmed : LastDictationPasteResult.UnconfirmedClipboardChanged;
}

internal static class ClipboardPasteOperation
{
    /// <summary>Whether Enter may follow a paste that could not be confirmed in its field: only when the user pressed
    /// Enter to end the dictation, not for Enter after every dictation or after a spoken command.</summary>
    internal static bool SubmitsUnconfirmed(WorkflowAutoEnterMode mode) => mode == WorkflowAutoEnterMode.DuringDictation;

    /// <summary>
    /// Pastes once and returns when the paste arrived, or when no evidence of it came in time. It is never sent again,
    /// since a busy target can still take the first one. Text that arrived restores the previous clipboard, or stays on
    /// it when <paramref name="preserveClipboard"/> returns false at that moment. Without evidence the text stays on the
    /// clipboard, so a late target pastes the right text and the user can paste it. Rejected, partial and failed pastes
    /// restore it.
    /// Enter follows a paste whose field could not be recorded only with <paramref name="submitUnconfirmed"/>, which is
    /// meant for an Enter the user pressed themselves; an automatic Enter could otherwise submit a field it never saw.
    /// Without <paramref name="confirm"/> the result is there as soon as Ctrl+V was sent and the clipboard is restored
    /// either way, for a caller that sends several texts and checks its app itself.
    /// </summary>
    internal static async Task<ClipboardPasteResult> RunAsync(IClipboardPastePlatform platform, string text, bool submit = false,
        Func<bool>? preserveClipboard = null, bool submitUnconfirmed = false, bool confirm = true)
    {
        if (!await platform.VerifyFieldAsync() || !platform.CanPaste)
            return new(false, Task.CompletedTask);
        // Reading the field takes tens of milliseconds, and once the text is on the clipboard every one counts: Windows
        // Explorer and remote desktop tools read it soon after and keep it from the target meanwhile.
        var recorded = await platform.PrepareAsync(submit);
        IDisposable lease;
        try { lease = await platform.BeginAsync(text); }
        catch { platform.Discard(); throw; }
        uint sent = 0;
        try
        {
            // A target that finds the clipboard in use gives up without a word, and Ctrl+V is never sent twice.
            if (await platform.SettleAsync() && await platform.VerifyFieldAsync() && platform.CanPaste && platform.ClipboardIsOwned)
                sent = platform.SendPaste();
        }
        catch
        {
            platform.Discard();
            await RestoreAsync(platform, lease, sent > 0);
            throw;
        }
        if (sent != 4)
        {
            platform.Discard();
            // The app that keeps the clipboard can delay this as well, and the user should hear about the failure before.
            return new(false, RestoreAsync(platform, lease, sent > 0));
        }
        var arriving = ArriveAsync(platform, text, submit);
        var keep = preserveClipboard is null ? null : text;
        if (!confirm) return new(true, RestoreAfterAsync(arriving, platform, lease, keep, preserveClipboard), Sent: true);
        var arrival = await arriving;
        // The clipboard keeps the text until Enter was decided, so a slow target still pastes the dictation.
        // A paste that seems to have failed gets no Enter: it would send an empty message or press what is selected.
        var delivered = arrival.Arrived || arrival.Unchecked;
        var submitted = submit && (delivered && arrival.SameField || !recorded && submitUnconfirmed) && await SubmitAsync(platform);
        if (delivered)
            return new(true, RestoreAsync(platform, lease, true, keep, preserveClipboard, unseen: !arrival.Arrived), submitted, Sent: true, Unchecked: !arrival.Arrived);
        return new(false, Task.CompletedTask, submitted, Sent: true, TextOnClipboard: await LeaveAsync(platform, lease, text, preserveClipboard));
    }

    private static async Task<PasteArrival> ArriveAsync(IClipboardPastePlatform platform, string text, bool submit)
    {
        try { return await platform.WaitForArrivalAsync(text, submit); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return default; }
    }

    // Leaves the clipboard alone, so nothing gets in the way of a target that is only slow. The text is written again only
    // for users who want it in the clipboard history. Something copied meanwhile stays.
    private static async Task<bool> LeaveAsync(IClipboardPastePlatform platform, IDisposable lease, string text, Func<bool>? preserve)
    {
        using (lease)
        {
            if (!platform.ClipboardIsOwned) return false;
            try { return preserve is null || Preserves(preserve) || await platform.KeepAsync(lease, text); }
            // Another app can hold the clipboard open without changing it. The text then still is on it.
            catch (Exception ex) when (ex is not OutOfMemoryException) { return platform.ClipboardIsOwned; }
        }
    }

    private static async Task RestoreAfterAsync(Task arriving, IClipboardPastePlatform platform, IDisposable lease, string? keep, Func<bool>? preserve)
    {
        await arriving;
        await RestoreAsync(platform, lease, true, keep, preserve);
    }

    // Enter follows only once the paste reached the same field, while the clipboard still holds the text. A failed
    // check leaves the pasted text unsent rather than turning the paste into a failure. A sent key-down may already
    // have submitted, so it counts as sent.
    private static async Task<bool> SubmitAsync(IClipboardPastePlatform platform)
    {
        try
        {
            return await platform.VerifyFieldAsync() && platform.CanPaste && platform.SendSubmit() > 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    // Restoring is the protective choice, so an unreadable preference keeps the previous clipboard.
    private static bool Preserves(Func<bool>? preserve)
    {
        try { return preserve?.Invoke() != false; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return true; }
    }

    private static async Task RestoreAsync(IClipboardPastePlatform platform, IDisposable lease, bool sent,
        string? keep = null, Func<bool>? preserve = null, bool unseen = false)
    {
        using (lease)
        {
            // Do not restore before the target has had a chance to consume Ctrl+V.
            try { if (sent) await platform.WaitForPasteAsync(unseen); }
            finally
            {
                if (keep is null || Preserves(preserve)) await platform.RestoreAsync(lease);
                else await platform.KeepAsync(lease, keep);
            }
        }
    }
}
