using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class DictationPageOutputTests
{
    private static TranscriptionRecord Record(string id = "page-test", TranscriptionRecordStatus status = TranscriptionRecordStatus.Succeeded) =>
        new() { Id = id, Timestamp = DateTime.UtcNow, RawText = "raw", FinalText = "Text for the page", Status = status };

    private static Mock<IHistoryService> History(bool saves = true)
    {
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(item => item.EnsureLoadedAsync()).Returns(Task.CompletedTask);
        history.Setup(item => item.TryAddRecord(It.IsAny<TranscriptionRecord>())).Returns(saves);
        return history;
    }

    [Fact]
    public async Task TheTextGoesToThePageAndToHistory()
    {
        var page = new DictationPageOutput();
        var history = History();
        var record = Record();
        var result = await page.DeliverAsync(new(history.Object), record, new(), () => new());
        Assert.Equal("Text for the page", page.Latest?.FinalText);
        Assert.True(page.Saved);
        Assert.True(result.Inserted);
        Assert.False(result.NeedsReview);
        Assert.False(result.CopiedToClipboard);
        Assert.Equal("Shown in TypeWhisper. Saved to History.", result.Message);
        history.Verify(item => item.TryAddRecord(record), Times.Once());
    }

    // The choices for pasting into other apps play no part on TypeWhisper's own page.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewFirstAndCopyInsteadDoNotKeepTheTextFromThePage(bool copyInsteadOfReview)
    {
        var page = new DictationPageOutput();
        var preferences = new DictationOutputPreferences { AutoPaste = false, CopyInsteadOfReview = copyInsteadOfReview };
        var result = await page.DeliverAsync(new(History().Object), Record(), preferences, () => preferences);
        Assert.NotNull(page.Latest);
        Assert.False(result.NeedsReview);
        Assert.False(result.CopiedToClipboard);
    }

    [Fact]
    public async Task WithHistoryOffThePageKeepsTheText()
    {
        var page = new DictationPageOutput();
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        var preferences = new DictationOutputPreferences { SaveToHistory = false };
        var result = await page.DeliverAsync(new(history.Object), Record(), preferences, () => preferences);
        Assert.Equal("Text for the page", page.Latest?.FinalText);
        Assert.False(page.Saved);
        Assert.Equal("Shown in TypeWhisper. Not saved to History.", result.Message);
        // It was never in History, so its absence there says nothing.
        page.ClearIfDeleted([]);
        Assert.NotNull(page.Latest);
        page.Clear();
        Assert.Null(page.Latest);
    }

    [Fact]
    public async Task AFailedSaveIsReportedAndThePageKeepsTheText()
    {
        var page = new DictationPageOutput();
        var result = await page.DeliverAsync(new(History(saves: false).Object), Record(), new(), () => new());
        Assert.NotNull(page.Latest);
        Assert.False(page.Saved);
        Assert.NotNull(result.StorageWarning);
        Assert.Contains(result.StorageWarning, result.Message);
    }

    // The page can be left, or its window closed, while the speech is processed: then nobody listens.
    [Fact]
    public async Task ATextThatFinishesAfterThePageWasLeftIsThereWhenItComesBack()
    {
        var page = new DictationPageOutput();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(item => item.EnsureLoadedAsync()).Returns(release.Task);
        history.Setup(item => item.TryAddRecord(It.IsAny<TranscriptionRecord>())).Returns(true);
        var changes = 0;
        void Listen() => changes++;
        page.Changed += Listen;
        var delivery = page.DeliverAsync(new(history.Object), Record(), new(), () => new());
        page.Changed -= Listen;
        release.SetResult();
        await delivery;
        Assert.Equal(0, changes);
        Assert.Equal("Text for the page", page.Latest?.FinalText);
        Assert.True(page.Saved);
    }

    [Fact]
    public async Task ACanceledDictationReachesNeitherThePageNorHistory()
    {
        var page = new DictationPageOutput();
        await page.DeliverAsync(new(History().Object), Record("earlier"), new(), () => new());
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new Mock<IHistoryService>(MockBehavior.Strict);
        history.Setup(item => item.EnsureLoadedAsync()).Returns(loaded.Task);
        using var cancellation = new CancellationTokenSource();
        var delivery = page.DeliverAsync(new(history.Object), Record(), new(), () => new(), cancellation.Token);
        cancellation.Cancel(); loaded.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => delivery);
        Assert.Equal("earlier", page.Latest?.Id);
        history.Verify(item => item.TryAddRecord(It.IsAny<TranscriptionRecord>()), Times.Never());
    }

    [Fact]
    public async Task AWorkflowActionRunsInsteadOfShowingTheText()
    {
        var page = new DictationPageOutput();
        var runs = 0;
        var result = await page.DeliverAsync(new(History().Object), Record(), new(), () => new(),
            action: _ => { runs++; return Task.FromResult(new WorkflowActionResult(true, "Note created.")); });
        Assert.Equal(1, runs);
        Assert.Null(page.Latest);
        Assert.StartsWith("Note created.", result.Message);
    }

    [Fact]
    public async Task AFailedWorkflowGoesToReviewLikeEverywhereElse()
    {
        var page = new DictationPageOutput();
        var result = await page.DeliverAsync(new(History().Object), Record(status: TranscriptionRecordStatus.WorkflowPostProcessingFailed), new(), () => new());
        Assert.True(result.NeedsReview);
        Assert.Equal(DictationReviewReason.ProcessingFailed, result.ReviewReason);
        Assert.Null(page.Latest);
    }

    [Fact]
    public async Task ATextDeletedInHistoryLeavesThePage()
    {
        var page = new DictationPageOutput();
        var record = Record();
        await page.DeliverAsync(new(History().Object), record, new(), () => new());
        page.ClearIfDeleted([Record("other"), record]);
        Assert.NotNull(page.Latest);
        page.ClearIfDeleted([Record("other")]);
        Assert.Null(page.Latest);
        Assert.False(page.Saved);
    }
}
