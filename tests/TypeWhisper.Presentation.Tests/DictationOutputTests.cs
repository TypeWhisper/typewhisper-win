using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class DictationOutputTests
{
    [Fact]
    public async Task CancelWhileHistoryLoadsPreventsHistoryCommitAndPaste()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.Setup(h => h.EnsureLoadedAsync()).Returns(loaded.Task);
        using var cancellation = new CancellationTokenSource();
        var pasted = false;
        var pending = new DictationOutputDelivery(history.Object).DeliverAsync(Record(), new(), () => new(),
            () => { pasted = true; return Task.FromResult(true); }, cancellation.Token);
        cancellation.Cancel(); loaded.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(pasted);
        history.Verify(h => h.TryAddRecord(It.IsAny<TranscriptionRecord>()), Times.Never());
    }

    [Fact]
    public async Task CancelAfterPasteWasSentStillReportsCommittedInsertion()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        var preferences = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = true };
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), preferences, () => preferences,
            () => { cancellation.Cancel(); return Task.FromResult(true); }, cancellation.Token);
        Assert.True(result.Inserted);
        Assert.True(result.Committed);
        Assert.False(result.NeedsReview);
    }

    // Ctrl+V was sent and nothing showed the text before the user canceled. It may have arrived, so it is not discarded.
    [Fact]
    public async Task CancelWhileThePasteIsUnconfirmedKeepsTheResult()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        var preferences = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = true };
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), preferences, () => preferences,
            () => { cancellation.Cancel(); return Task.FromResult(false); }, cancellation.Token, arrivalUnknown: () => true);
        Assert.True(result.ArrivalUnknown);
        Assert.True(result.Committed);
        Assert.False(result.Inserted);
    }

    [Fact]
    public async Task ReviewWithoutPasteIsNotCommitted()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var preferences = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = true };
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), preferences, () => preferences,
            () => Task.FromResult(false));
        Assert.False(result.Inserted);
        Assert.False(result.Committed);
    }

    [Fact]
    public async Task DisablingHistoryBeforeTheWorkerCommitsSuppressesTheSave()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(h => h.EnsureLoadedAsync()).Returns(Task.CompletedTask);
        var enabled = new DictationOutputPreferences { SaveToHistory = true, AutoPaste = true };
        var reads = 0;
        // The first two reads are the admission checks; the worker's commit-boundary read sees the change.
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), enabled,
            () => ++reads <= 2 ? enabled : enabled with { SaveToHistory = false }, () => Task.FromResult(true));
        Assert.False(result.Saved);
        Assert.True(result.Inserted);
        Assert.False(result.Failed);
        Assert.Null(result.StorageWarning);
        history.Verify(h => h.TryAddRecord(It.IsAny<TranscriptionRecord>()), Times.Never());
    }

    [Fact]
    public async Task PasteIsSentWhileTheHistoryCommitIsStillPending()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(h => h.EnsureLoadedAsync()).Returns(Task.CompletedTask);
        var record = Record();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.Setup(h => h.TryAddRecord(record)).Returns(() =>
        {
            entered.SetResult();
            if (!release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test barrier timed out.");
            return true;
        });
        var pasted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new DictationOutputDelivery(history.Object).DeliverAsync(record, new(), () => new(),
            () => { pasted.SetResult(); return Task.FromResult(true); });
        // The paste goes out while the worker is still inside TryAddRecord; only the result waits for the commit.
        try { await pasted.Task; await entered.Task; Assert.False(delivery.IsCompleted); }
        finally { release.TrySetResult(); }
        var result = await delivery;
        Assert.True(result.Saved); Assert.True(result.Inserted); Assert.False(result.Failed); Assert.Null(result.StorageWarning);
        Assert.Equal("Paste sent. Saved to History.", result.Message);
    }

    [Fact]
    public async Task CanceledPasteDrainsThePendingCommitBeforeItSurfaces()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(h => h.EnsureLoadedAsync()).Returns(Task.CompletedTask);
        var record = Record();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.Setup(h => h.TryAddRecord(record)).Returns(() =>
        {
            entered.SetResult();
            if (!release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test barrier timed out.");
            return true;
        });
        using var cancellation = new CancellationTokenSource();
        // The paste cancels once the worker is inside the commit, so the commit outlives the cancellation.
        var delivery = new DictationOutputDelivery(history.Object).DeliverAsync(record, new(), () => new(), () =>
        {
            if (!entered.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test barrier timed out.");
            cancellation.Cancel();
            return Task.FromCanceled<bool>(cancellation.Token);
        }, cancellation.Token);
        // Not even the cancellation may surface until the commit has been observed.
        try { Assert.False(delivery.IsCompleted); }
        finally { release.TrySetResult(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
        history.Verify(h => h.TryAddRecord(record), Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCommitStillWarnsAfterThePasteWentOut(bool throws)
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(h => h.EnsureLoadedAsync()).Returns(Task.CompletedTask);
        var record = Record();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.Setup(h => h.TryAddRecord(record)).Returns(() =>
        {
            if (!release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test barrier timed out.");
            return throws ? throw new IOException() : false;
        });
        var pasted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new DictationOutputDelivery(history.Object).DeliverAsync(record, new(), () => new(),
            () => { pasted.SetResult(); return Task.FromResult(true); });
        try { await pasted.Task; Assert.False(delivery.IsCompleted); }
        finally { release.TrySetResult(); }
        var result = await delivery;
        Assert.True(result.Inserted); Assert.False(result.Saved); Assert.True(result.Failed); Assert.False(result.NeedsReview);
        Assert.Equal("This dictation could not be saved to History.", result.StorageWarning);
        Assert.Equal("Paste sent. Not saved to History. This dictation could not be saved to History.", result.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelDuringTheCommitOnlyHidesWhatNeverLeft(bool pasteSucceeds)
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(h => h.EnsureLoadedAsync()).Returns(Task.CompletedTask);
        var record = Record();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.Setup(h => h.TryAddRecord(record)).Returns(() =>
        {
            entered.SetResult();
            if (!release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test barrier timed out.");
            return true;
        });
        using var cancellation = new CancellationTokenSource();
        var delivery = new DictationOutputDelivery(history.Object).DeliverAsync(record, new(), () => new(), () =>
        {
            if (!entered.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test barrier timed out.");
            cancellation.Cancel();
            return Task.FromResult(pasteSucceeds);
        }, cancellation.Token);
        try { Assert.False(delivery.IsCompleted); }
        finally { release.TrySetResult(); }
        if (!pasteSucceeds) { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery); return; }
        // Text that left TypeWhisper is reported together with the commit that finished behind it.
        var result = await delivery;
        Assert.True(result.Committed); Assert.True(result.Saved); Assert.False(result.Failed);
        Assert.Equal("Paste sent. Saved to History.", result.Message);
    }

    private static TranscriptionRecord Record() => new() { Id = "output-test", Timestamp = DateTime.UtcNow, RawText = "raw", FinalText = "Reviewed text" };

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HistoryAndPasteAreIndependent(bool save, bool autoPaste)
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var record = Record();
        if (save)
        {
            history.Setup(h => h.EnsureLoadedAsync()).Returns(Task.CompletedTask);
            history.Setup(h => h.TryAddRecord(record)).Returns(true);
        }
        var preferences = new DictationOutputPreferences { SaveToHistory = save, AutoPaste = autoPaste };
        var pasted = 0;
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(record, preferences,
            () => preferences, () => { pasted++; return Task.FromResult(true); });
        Assert.Equal(save, result.Saved);
        Assert.False(result.Failed);
        Assert.Equal(!autoPaste, result.NeedsReview);
        Assert.Equal(autoPaste ? DictationReviewReason.None : DictationReviewReason.AutomaticPasteDisabled, result.ReviewReason);
        Assert.Equal(autoPaste ? 1 : 0, pasted);
        Assert.Same(record, result.Record);
        history.Verify(h => h.EnsureLoadedAsync(), save ? Times.Once() : Times.Never());
        history.Verify(h => h.TryAddRecord(record), save ? Times.Once() : Times.Never());
        history.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryFailureWarnsWithoutInterruptingSuccessfulPaste(bool loadFails)
    {
        var history = new Mock<IHistoryService>();
        history.Setup(h => h.EnsureLoadedAsync()).Returns(loadFails ? Task.FromException(new IOException()) : Task.CompletedTask);
        history.Setup(h => h.TryAddRecord(It.IsAny<TranscriptionRecord>())).Returns(false);
        var pasted = false;
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), new(), () => new(),
            () => { pasted = true; return Task.FromResult(true); });
        Assert.False(result.Saved);
        Assert.False(result.NeedsReview);
        Assert.Equal("Reviewed text", result.Record.FinalText);
        Assert.True(result.Failed);
        Assert.True(pasted);
        Assert.NotNull(result.StorageWarning);
        Assert.Equal(DictationReviewReason.None, result.ReviewReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedOrThrowingPasteRetainsUnsavedReview(bool throws)
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var preferences = new DictationOutputPreferences { SaveToHistory = false };
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), preferences, () => preferences,
            () => throws ? Task.FromException<bool>(new IOException()) : Task.FromResult(false));
        Assert.True(result.NeedsReview);
        Assert.True(result.Failed);
        Assert.False(result.Saved);
        Assert.Equal(DictationReviewReason.PasteFailed, result.ReviewReason);
        Assert.Equal("Text could not be inserted", result.ReviewTitle);
        history.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, true, DictationReviewReason.AutomaticPasteDisabled)]
    [InlineData(true, false, DictationReviewReason.PasteFailed)]
    public async Task HistoryFailureKeepsTextWhenItCannotBeDelivered(bool autoPaste, bool pasteSucceeds, DictationReviewReason reason)
    {
        var history = new Mock<IHistoryService>();
        history.Setup(h => h.EnsureLoadedAsync()).ThrowsAsync(new IOException());
        var prefs = new DictationOutputPreferences { AutoPaste = autoPaste };
        var pasted = 0;
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), prefs, () => prefs,
            () => { pasted++; return Task.FromResult(pasteSucceeds); });
        Assert.True(result.NeedsReview);
        Assert.True(result.Failed);
        Assert.False(result.Saved);
        Assert.NotNull(result.StorageWarning);
        Assert.Equal(reason, result.ReviewReason);
        Assert.Equal("Reviewed text", result.Record.FinalText);
        Assert.Equal(autoPaste ? 1 : 0, pasted);
    }

    [Fact]
    public async Task DisablingWhileHistoryLoadsPreventsBothWritesAndPaste()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        history.Setup(h => h.EnsureLoadedAsync()).Returns(loading.Task);
        var current = new DictationOutputPreferences();
        var pasted = false;
        var delivery = new DictationOutputDelivery(history.Object).DeliverAsync(Record(), current, () => current,
            () => { pasted = true; return Task.FromResult(true); });
        current = new() { SaveToHistory = false, AutoPaste = false };
        loading.SetResult();
        var result = await delivery;
        Assert.True(result.NeedsReview);
        Assert.False(result.Failed);
        Assert.False(result.Saved);
        Assert.False(pasted);
        history.Verify(h => h.EnsureLoadedAsync(), Times.Once);
        history.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnablingDoesNotGrantOldRecordingPermission()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(),
            new() { SaveToHistory = false, AutoPaste = false }, () => new(),
            () => throw new Exception("Must not paste"));
        Assert.True(result.NeedsReview);
        Assert.False(result.Saved);
        history.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ClipboardModeCopiesInsteadOfOpeningAReview()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var prefs = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = false, CopyInsteadOfReview = true };
        var copies = 0;
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), prefs, () => prefs,
            () => throw new Exception("Must not paste"), copy: () => { copies++; return Task.FromResult(true); });
        Assert.Equal(1, copies);
        Assert.False(result.NeedsReview);
        Assert.False(result.Failed);
        Assert.True(result.CopiedToClipboard);
        Assert.True(result.Committed);
        Assert.Equal(DictationReviewReason.None, result.ReviewReason);
        Assert.StartsWith("Copied to clipboard.", result.Message);
    }

    [Fact]
    public async Task CancelAfterTheCopyStillReportsTheCopiedText()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        var prefs = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = false, CopyInsteadOfReview = true };
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), prefs, () => prefs,
            () => Task.FromResult(false), cancellation.Token, copy: () => { cancellation.Cancel(); return Task.FromResult(true); });
        Assert.True(result.CopiedToClipboard);
        Assert.False(result.NeedsReview);
    }

    [Fact]
    public async Task FailedClipboardCopyFallsBackToTheReview()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var prefs = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = false, CopyInsteadOfReview = true };
        foreach (var copy in new Func<Task<bool>>[] { () => Task.FromResult(false), () => throw new InvalidOperationException("Clipboard busy") })
        {
            var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), prefs, () => prefs,
                () => Task.FromResult(false), copy: copy);
            Assert.True(result.NeedsReview);
            Assert.False(result.CopiedToClipboard);
            Assert.Equal(DictationReviewReason.AutomaticPasteDisabled, result.ReviewReason);
        }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    public async Task ClipboardCopyOnlyReplacesAReviewTheUserChose(bool autoPaste, bool copyAtStart, bool copyNow)
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var atStart = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = autoPaste, CopyInsteadOfReview = copyAtStart };
        var current = atStart with { CopyInsteadOfReview = copyNow };
        var copied = false;
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(Record(), atStart, () => current,
            () => Task.FromResult(true), copy: () => Task.FromResult(copied = true));
        Assert.False(copied);
        Assert.False(result.CopiedToClipboard);
    }

    [Fact]
    public async Task FailedProcessingIsReviewedEvenInClipboardMode()
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var prefs = new DictationOutputPreferences { SaveToHistory = false, AutoPaste = false, CopyInsteadOfReview = true };
        var copied = false;
        var result = await new DictationOutputDelivery(history.Object).DeliverAsync(
            Record() with { Status = TranscriptionRecordStatus.WorkflowPostProcessingFailed }, prefs, () => prefs,
            () => Task.FromResult(false), copy: () => Task.FromResult(copied = true));
        Assert.False(copied);
        Assert.Equal(DictationReviewReason.ProcessingFailed, result.ReviewReason);
    }

    [Fact]
    public void PreservingTheClipboardIsTheDefaultAndWinsWhileInProgress()
    {
        Assert.True(new DictationOutputPreferences().PreserveClipboard);
        Assert.False(new DictationOutputPreferences().CopyInsteadOfReview);
        var off = new DictationOutputPreferences { PreserveClipboard = false };
        Assert.True(off.RestrictedBy(new()).PreserveClipboard);
        Assert.True(new DictationOutputPreferences().RestrictedBy(off).PreserveClipboard);
        Assert.False(off.RestrictedBy(off).PreserveClipboard);
    }

    [Fact]
    public void ClipboardChoicesSurviveRestartAndOlderFilesKeepTheClipboard()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "output.json");
            File.WriteAllText(path, "{\"AutoPaste\":false,\"SaveToHistory\":true}");
            var older = new DictationOutputPreferencesStore(path).Current;
            Assert.True(older.PreserveClipboard);
            Assert.False(older.CopyInsteadOfReview);
            var store = new DictationOutputPreferencesStore(path);
            Assert.Null(store.Save(store.Current with { CopyInsteadOfReview = true, PreserveClipboard = false }));
            var restored = new DictationOutputPreferencesStore(path).Current;
            Assert.True(restored.CopyInsteadOfReview);
            Assert.False(restored.PreserveClipboard);
        });
    }

    [Fact]
    public void PreferencesSurviveRestartWithoutWritingOnRead()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "output.json");
            var store = new DictationOutputPreferencesStore(path);
            Assert.False(File.Exists(path));
            Assert.Null(store.Save(new() { AutoPaste = false, SaveToHistory = false }));
            var bytes = File.ReadAllBytes(path);
            var restored = new DictationOutputPreferencesStore(path);
            Assert.False(restored.Current.AutoPaste);
            Assert.False(restored.Current.SaveToHistory);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        });
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"AutoPaste\":true,\"SaveToHistory\":\"invalid\"}")]
    public void CorruptPreferencesCannotSilentlyEnableWrites(string contents)
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "output.json");
            File.WriteAllText(path, contents);
            var store = new DictationOutputPreferencesStore(path);
            Assert.NotNull(store.Error);
            Assert.False(store.Current.AutoPaste);
            Assert.False(store.Current.SaveToHistory);
            Assert.Equal(contents, File.ReadAllText(path));
            Assert.Null(store.Save(new() { AutoPaste = true, SaveToHistory = false }));
            Assert.True(new DictationOutputPreferencesStore(path).Current.AutoPaste);
        });
    }

    [Fact]
    public void FailedSaveKeepsPreviousChoicesAndCleansTemporaryFile()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "output.json");
            var store = new DictationOutputPreferencesStore(path);
            Directory.CreateDirectory(path);
            Assert.NotNull(store.Save(new() { AutoPaste = false, SaveToHistory = false }));
            Assert.True(store.Current.AutoPaste);
            Assert.True(store.Current.SaveToHistory);
            Assert.Empty(Directory.GetFiles(directory));
        });
    }

    [Fact]
    public void UnreadablePathDoesNotEnableOutput()
    {
        WithDirectory(directory =>
        {
            var store = new DictationOutputPreferencesStore(directory);
            Assert.NotNull(store.Error);
            Assert.False(store.Current.AutoPaste);
            Assert.False(store.Current.SaveToHistory);
        });
    }

    private static void WithDirectory(Action<string> action)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TypeWhisper-output-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try { action(directory); }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
