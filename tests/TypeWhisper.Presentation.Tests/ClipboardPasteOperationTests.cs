using TypeWhisper.Presentation;
using TypeWhisper.Core.Models;
using TypeWhisper.WinUI;
using Xunit;

public class ClipboardPasteOperationTests
{
    private sealed class Fake : IClipboardPastePlatform, IDisposable
    {
        public bool CanPaste { get; set; } = true;
        public Func<Task<bool>>? VerifyField;
        public Task<bool> VerifyFieldAsync() => VerifyField?.Invoke() ?? Task.FromResult(true);
        public bool ClipboardIsOwned { get; set; } = true;
        public bool FailCapture, LoseFocusAfterCapture, ThrowOnSend;
        public uint Sent = 4;
        public List<string> Calls = [];
        public string? Text;
        public Task<IDisposable> BeginAsync(string text)
        {
            Calls.Add("capture"); Text = text;
            if (FailCapture) throw new InvalidOperationException("Unmaterializable bitmap");
            if (LoseFocusAfterCapture) CanPaste = false;
            return Task.FromResult<IDisposable>(this);
        }
        public uint SendPaste() { Calls.Add("paste"); if (ThrowOnSend) throw new InvalidOperationException(); return Sent; }
        public TaskCompletionSource? PendingWait;
        public Task WaitForPasteAsync(bool unseen) { Calls.Add(unseen ? "wait longer" : "wait"); return PendingWait?.Task ?? Task.CompletedTask; }
        public Task RestoreAsync(IDisposable lease) { Calls.Add("restore"); return Restoring ?? Task.CompletedTask; }
        public string? Kept;
        public bool ReplacedWhileKeeping;
        public bool KeepFails;
        public Task<bool> KeepAsync(IDisposable lease, string text) { Calls.Add("keep"); Kept = text; return KeepFails ? Task.FromException<bool>(new InvalidOperationException("held open")) : Task.FromResult(!ReplacedWhileKeeping); }
        public bool LoseFocusBeforeSubmit;
        public uint SubmitSent = 2;
        public Task<PasteArrival>? Arrival;
        public bool Unrecorded;
        public Task<bool> PrepareAsync(bool submit) { Calls.Add("prepare"); return Task.FromResult(!Unrecorded); }
        public bool StaysBusy;
        public Task<bool> SettleAsync() { Calls.Add("settle"); return Task.FromResult(!StaysBusy); }
        public Task? Restoring;
        public void Discard() => Calls.Add("discard");
        public Task<PasteArrival> WaitForArrivalAsync(string text, bool submit)
        {
            Calls.Add("arrive");
            if (LoseFocusBeforeSubmit) CanPaste = false;
            return Arrival ?? Task.FromResult(new PasteArrival(true, SameField: !Unrecorded));
        }
        public uint SendSubmit() { Calls.Add("enter"); return SubmitSent; }
        public void Dispose() => Calls.Add("dispose");
    }
    [Fact]
    public async Task PastesWholeTextOnceThenRestores()
    {
        var platform = new Fake();
        var text = "Grüße 👋\n" + new string('x', 10000);
        var result = await ClipboardPasteOperation.RunAsync(platform, text);
        Assert.Equal(LastDictationPasteResult.Pasted, result.Insertion.Result);
        Assert.True(result.Inserted);
        await result.Restored;
        Assert.Equal(text, platform.Text);
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "wait", "restore", "dispose" }, platform.Calls);
    }
    [Fact]
    public async Task WithoutPreservingTheClipboardKeepsTheTextAfterThePaste()
    {
        var platform = new Fake();
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true, preserveClipboard: () => false);
        Assert.True(result.Inserted);
        await result.Restored;
        Assert.Equal("text", platform.Kept);
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "enter", "wait", "keep", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task TurningPreservationOnDuringThePasteStillRestoresTheClipboard()
    {
        var consumed = new TaskCompletionSource();
        var platform = new Fake { PendingWait = consumed };
        var preserve = false;
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", preserveClipboard: () => preserve);
        Assert.True(result.Inserted);
        preserve = true;
        consumed.SetResult();
        await result.Restored;
        Assert.Contains("restore", platform.Calls);
        Assert.DoesNotContain("keep", platform.Calls);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(2u)]
    public async Task UnsentPasteRestoresTheClipboardEvenWithoutPreserving(uint sent)
    {
        var platform = new Fake { Sent = sent };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", preserveClipboard: () => false);
        Assert.False(result.Inserted);
        Assert.Contains("restore", platform.Calls);
        Assert.DoesNotContain("keep", platform.Calls);
    }

    [Fact]
    public async Task ReportsSentPasteBeforeDeferredRestore()
    {
        var consumed = new TaskCompletionSource();
        var platform = new Fake { PendingWait = consumed };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text");
        Assert.True(result.Inserted);
        Assert.False(result.Restored.IsCompleted);
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "wait" }, platform.Calls);
        consumed.SetResult();
        await result.Restored;
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "wait", "restore", "dispose" }, platform.Calls);
    }
    [Fact]
    public async Task SubmitPressesEnterAfterPasteBeforeRestore()
    {
        var consumed = new TaskCompletionSource();
        var platform = new Fake { PendingWait = consumed };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.True(result.Inserted);
        Assert.True(result.Submitted);
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "enter", "wait" }, platform.Calls);
        consumed.SetResult();
        await result.Restored;
        Assert.Equal("restore", platform.Calls[^2]);
    }

    [Fact]
    public async Task UnrecordedFieldSkipsAutomaticEnterButKeepsThePaste()
    {
        var platform = new Fake { Unrecorded = true };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.True(result.Inserted);
        Assert.False(result.Submitted);
        Assert.Contains("paste", platform.Calls);
        Assert.DoesNotContain("enter", platform.Calls);
        await result.Restored;
        Assert.Equal("restore", platform.Calls[^2]);
    }

    [Fact]
    public async Task UnrecordedFieldStillSubmitsAnEnterTheUserPressed()
    {
        var platform = new Fake { Unrecorded = true };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true, submitUnconfirmed: true);
        Assert.True(result.Submitted);
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "enter", "wait" }, platform.Calls.Take(7));
    }

    [Theory]
    [InlineData(WorkflowAutoEnterMode.DuringDictation, true)]
    [InlineData(WorkflowAutoEnterMode.Always, false)]
    [InlineData(WorkflowAutoEnterMode.SpokenCommand, false)]
    [InlineData(WorkflowAutoEnterMode.Never, false)]
    public void OnlyAnEnterTheUserPressedFollowsAnUnconfirmedPaste(WorkflowAutoEnterMode mode, bool submits) =>
        Assert.Equal(submits, ClipboardPasteOperation.SubmitsUnconfirmed(mode));

    // The same field still has the focus, but something suggests that the paste failed.
    [Fact]
    public async Task APasteThatSeemsLostGetsNoEnter()
    {
        var platform = new Fake { Arrival = Task.FromResult(new PasteArrival(false, SameField: true)) };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.False(result.Inserted);
        Assert.False(result.Submitted);
        Assert.DoesNotContain("enter", platform.Calls);
    }

    [Fact]
    public async Task PasteWithoutEvidenceIsNoSuccessAndLeavesTheTextOnTheClipboard()
    {
        var platform = new Fake { Arrival = Task.FromResult(default(PasteArrival)) };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true, preserveClipboard: () => true);
        Assert.Equal(LastDictationPasteResult.Unconfirmed, result.Insertion.Result);
        Assert.False(result.Inserted);
        Assert.True(result.Sent);
        Assert.True(result.TextOnClipboard);
        Assert.False(result.Submitted);
        await result.Restored;
        // Sent once, never repeated, and the clipboard is not touched again.
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "dispose" }, platform.Calls);
    }

    [Theory]
    [InlineData(true, "restore")]
    [InlineData(false, "keep")]
    public async Task UncheckedPasteCountsAsInsertedAndGivesTheAppLongerBeforeTheClipboardReturns(bool preserve, string end)
    {
        var platform = new Fake { Arrival = Task.FromResult(new PasteArrival(false, SameField: true, Unchecked: true)) };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true, preserveClipboard: () => preserve);
        Assert.True(result.Inserted);
        Assert.True(result.Unchecked);
        Assert.True(result.Submitted);
        Assert.False(result.TextOnClipboard);
        await result.Restored;
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "enter", "wait longer", end, "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task PasteWithoutEvidenceEntersTheClipboardHistoryOnlyWhenTheClipboardIsNotPreserved()
    {
        var platform = new Fake { Arrival = Task.FromResult(default(PasteArrival)) };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", preserveClipboard: () => false);
        Assert.True(result.TextOnClipboard);
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "keep", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task SomethingCopiedWhileWaitingForEvidenceStays()
    {
        var arrival = new TaskCompletionSource<PasteArrival>(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new Fake { Arrival = arrival.Task };
        var paste = ClipboardPasteOperation.RunAsync(platform, "text", preserveClipboard: () => false);
        platform.ClipboardIsOwned = false;
        arrival.SetResult(default);
        var result = await paste;
        Assert.Equal(LastDictationPasteResult.UnconfirmedClipboardChanged, result.Insertion.Result);
        Assert.True(result.Sent);
        Assert.False(result.TextOnClipboard);
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task ClipboardReplacedWhileTheTextIsLeftOnItIsNotCalledACopy()
    {
        var platform = new Fake { Arrival = Task.FromResult(default(PasteArrival)), ReplacedWhileKeeping = true };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", preserveClipboard: () => false);
        Assert.Equal(LastDictationPasteResult.UnconfirmedClipboardChanged, result.Insertion.Result);
        Assert.False(result.TextOnClipboard);
    }

    [Fact]
    public async Task ClipboardHeldOpenByAnotherAppIsNotCalledACopy()
    {
        var platform = new Fake { Arrival = Task.FromResult(default(PasteArrival)), KeepFails = true };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", preserveClipboard: () => false);
        Assert.Equal(LastDictationPasteResult.Unconfirmed, result.Insertion.Result);
    }

    [Fact]
    public async Task FailedCheckForEvidenceIsNoSuccess()
    {
        var platform = new Fake { Arrival = Task.FromException<PasteArrival>(new InvalidOperationException("UI Automation")) };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text");
        Assert.False(result.Inserted);
        Assert.True(result.TextOnClipboard);
        Assert.DoesNotContain("restore", platform.Calls);
    }

    [Fact]
    public async Task CallerThatChecksItsAppItselfGetsTheResultRightAfterThePaste()
    {
        var arrival = new TaskCompletionSource<PasteArrival>(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new Fake { Arrival = arrival.Task };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", confirm: false);
        Assert.True(result.Inserted);
        Assert.False(result.Restored.IsCompleted);
        Assert.DoesNotContain("restore", platform.Calls);
        arrival.SetResult(default);
        await result.Restored;
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "wait", "restore", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task ArrivalInAnotherFieldKeepsThePasteButSkipsEnter()
    {
        var platform = new Fake { Arrival = Task.FromResult(new PasteArrival(true, SameField: false)) };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true, submitUnconfirmed: true);
        Assert.True(result.Inserted);
        Assert.False(result.Submitted);
        Assert.DoesNotContain("enter", platform.Calls);
    }

    [Fact]
    public async Task ClipboardIsRestoredOnlyAfterThePasteArrived()
    {
        var arrival = new TaskCompletionSource<PasteArrival>(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new Fake { Arrival = arrival.Task };
        var paste = ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        await Task.Delay(50);
        Assert.False(paste.IsCompleted);
        Assert.DoesNotContain("restore", platform.Calls);
        arrival.SetResult(new(true, SameField: true));
        await (await paste).Restored;
        Assert.Equal(new[] { "prepare", "capture", "settle", "paste", "arrive", "enter", "wait", "restore", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task PasteWithoutSubmitNeverPressesEnter()
    {
        var platform = new Fake();
        var result = await ClipboardPasteOperation.RunAsync(platform, "text");
        Assert.False(result.Submitted);
        Assert.DoesNotContain("enter", platform.Calls);
    }

    [Fact]
    public async Task ChangedFocusAfterPasteKeepsTextButSkipsEnter()
    {
        var platform = new Fake { LoseFocusBeforeSubmit = true };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.True(result.Inserted);
        Assert.False(result.Submitted);
        Assert.DoesNotContain("enter", platform.Calls);
    }

    [Fact]
    public async Task ChangedFieldAfterPasteSkipsEnter()
    {
        var checks = 0;
        var platform = new Fake { VerifyField = () => Task.FromResult(++checks <= 2) };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.True(result.Inserted);
        Assert.False(result.Submitted);
        Assert.DoesNotContain("enter", platform.Calls);
    }

    [Fact]
    public async Task FailedFieldCheckBeforeEnterDoesNotFailThePaste()
    {
        var checks = 0;
        var platform = new Fake { VerifyField = () => ++checks <= 2 ? Task.FromResult(true) : throw new InvalidOperationException("UI Automation") };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.True(result.Inserted);
        Assert.False(result.Submitted);
        await result.Restored;
        Assert.Contains("restore", platform.Calls);
    }

    [Theory]
    [InlineData(0u, false)]
    [InlineData(1u, true)]
    public async Task SentEnterKeyDownCountsAsSubmitted(uint sent, bool submitted)
    {
        var platform = new Fake { SubmitSent = sent };
        Assert.Equal(submitted, (await ClipboardPasteOperation.RunAsync(platform, "text", submit: true)).Submitted);
    }

    [Fact]
    public async Task RejectedPasteNeverPressesEnter()
    {
        var platform = new Fake { LoseFocusAfterCapture = true };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.False(result.Inserted);
        Assert.False(result.Submitted);
        Assert.DoesNotContain("arrive", platform.Calls);
        Assert.Equal(new[] { "prepare", "capture", "settle", "discard", "restore", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task FailedPasteReleasesTheRecordedField()
    {
        var platform = new Fake { ThrowOnSend = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => ClipboardPasteOperation.RunAsync(platform, "text", submit: true));
        Assert.Contains("discard", platform.Calls);
    }

    [Fact]
    public async Task UnsafeSnapshotDoesNotPaste()
    {
        var platform = new Fake { FailCapture = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => ClipboardPasteOperation.RunAsync(platform, "text"));
        Assert.Equal(new[] { "prepare", "capture", "discard" }, platform.Calls);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedFocusOrClipboardDoesNotPaste(bool focus)
    {
        var platform = new Fake { LoseFocusAfterCapture = focus, ClipboardIsOwned = focus };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text");
        Assert.False(result.Inserted);
        Assert.True(result.Restored.IsCompleted);
        Assert.Equal(new[] { "prepare", "capture", "settle", "discard", "restore", "dispose" }, platform.Calls);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task PartialInputDoesNotRetry(int sent)
    {
        var platform = new Fake { Sent = (uint)sent };
        Assert.False((await ClipboardPasteOperation.RunAsync(platform, "text")).Inserted);
        Assert.Equal(1, platform.Calls.Count(c => c == "paste"));
        Assert.Contains("restore", platform.Calls);
    }
    [Fact]
    public async Task LosingPermissionWhileFieldVerificationIsPendingRestoresWithoutPasting()
    {
        var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verified = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var platform = new Fake
        {
            VerifyField = () =>
            {
                if (++checks == 1) return Task.FromResult(true);
                checking.SetResult();
                return verified.Task;
            }
        };
        var paste = ClipboardPasteOperation.RunAsync(platform, "text");
        await checking.Task.WaitAsync(TimeSpan.FromSeconds(5));
        platform.CanPaste = false;
        verified.SetResult(true);

        Assert.False((await paste).Inserted);
        Assert.Equal(new[] { "prepare", "capture", "settle", "discard", "restore", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task FailedAsyncFieldCheckAfterClipboardCaptureRestoresIt()
    {
        var checks = 0;
        var platform = new Fake { VerifyField = () => Task.FromResult(++checks == 1) };
        Assert.False((await ClipboardPasteOperation.RunAsync(platform, "text")).Inserted);
        Assert.Equal(new[] { "prepare", "capture", "settle", "discard", "restore", "dispose" }, platform.Calls);
    }

    // The target would find the clipboard in use and give up without a word.
    [Fact]
    public async Task NothingIsPastedWhileAnotherAppKeepsTheClipboard()
    {
        var platform = new Fake { StaysBusy = true };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text", submit: true);
        Assert.Equal(LastDictationPasteResult.NotPasted, result.Insertion.Result);
        Assert.False(result.Sent);
        await result.Restored;
        Assert.Equal(new[] { "prepare", "capture", "settle", "discard", "restore", "dispose" }, platform.Calls);
    }

    [Fact]
    public async Task AFailedPasteIsReportedBeforeABusyClipboardIsRestored()
    {
        var restoring = new TaskCompletionSource();
        var platform = new Fake { StaysBusy = true, Restoring = restoring.Task };
        var result = await ClipboardPasteOperation.RunAsync(platform, "text").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Inserted);
        Assert.False(result.Restored.IsCompleted);
        restoring.SetResult();
        await result.Restored;
        Assert.Equal("dispose", platform.Calls[^1]);
    }

    [Fact]
    public async Task SendExceptionStillRestores()
    {
        var platform = new Fake { ThrowOnSend = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => ClipboardPasteOperation.RunAsync(platform, "text"));
        Assert.Contains("restore", platform.Calls);
    }
}
