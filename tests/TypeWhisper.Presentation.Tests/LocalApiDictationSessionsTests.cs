using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class LocalApiDictationSessionsTests
{
    private static TranscriptionRecord Record(string text) => new()
    { Id = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow, RawText = text, FinalText = text };

    [Fact]
    public void StopReusesGenerationIdAndRetainsProcessingUntilCompletion()
    {
        var sessions = new LocalApiDictationSessions();
        var first = sessions.Register(1);
        Assert.Equal(first.Id, sessions.Register(1).Id);
        sessions.MarkProcessing(first.Id);
        sessions.Refresh(1, true, true, 0, null);
        Assert.Equal("processing", sessions.Find(first.Id)!.Status);
        sessions.Refresh(1, false, true, 0, null);
        Assert.Equal("processing", sessions.Find(first.Id)!.Status);
        var result = Record("first");
        sessions.Refresh(1, false, false, 1, result);
        Assert.Same(result, sessions.Find(first.Id)!.Transcription);
        Assert.Equal("completed", sessions.Find(first.Id)!.Status);
    }

    [Fact]
    public void CancelledApiSessionNeverReceivesLaterGuiTranscript()
    {
        var sessions = new LocalApiDictationSessions();
        var first = sessions.Register(1);
        // No polling happened while GUI canceled A, recorded B, and completed B.
        sessions.Refresh(2, false, false, 2, Record("private second recording"));
        var cancelled = sessions.Find(first.Id)!;
        Assert.Equal("failed", cancelled.Status);
        Assert.Null(cancelled.Transcription);
        Assert.NotEqual(first.Id, sessions.Register(2).Id);
    }

    [Fact]
    public void CompletedApiSessionIsFrozenBeforeFurtherGuiRecordings()
    {
        var sessions = new LocalApiDictationSessions();
        var first = sessions.Register(1);
        var result = Record("first");
        sessions.Refresh(1, false, false, 1, result);
        sessions.Refresh(2, true, false, 1, result);
        sessions.Refresh(2, false, false, 2, Record("second"));
        Assert.Same(result, sessions.Find(first.Id)!.Transcription);
        Assert.Equal("completed", sessions.Find(first.Id)!.Status);
    }

    [Fact]
    public void LaterRecordingGetsDistinctStopIdWithoutPollingPreviousResult()
    {
        var sessions = new LocalApiDictationSessions();
        var first = sessions.Register(1);
        sessions.Refresh(2, true, false, 1, Record("first"));
        var second = sessions.Register(2);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("completed", sessions.Find(first.Id)!.Status);
        Assert.Equal("recording", second.Status);
    }

    [Fact]
    public void FailureCannotBeReplacedWithLaterSuccessfulResult()
    {
        var sessions = new LocalApiDictationSessions();
        var first = sessions.Register(1);
        sessions.Fail(first.Id);
        sessions.Refresh(1, false, false, 1, Record("late result"));
        Assert.Equal("failed", sessions.Find(first.Id)!.Status);
        Assert.Null(sessions.Find(first.Id)!.Transcription);
    }

    [Fact]
    public void HistoryIsBoundedAndAcceptsEquivalentUuidRepresentations()
    {
        var sessions = new LocalApiDictationSessions();
        var first = sessions.Register(1);
        Assert.Equal(first, sessions.Find(Guid.Parse(first.Id).ToString("N")));
        Assert.Null(sessions.Find("invalid"));
        for (var generation = 2; generation <= 33; generation++) sessions.Register(generation);
        Assert.Null(sessions.Find(first.Id));
        Assert.Throws<ArgumentOutOfRangeException>(() => sessions.Register(0));
    }

    [Fact]
    public void EvictionAfterCapacityKeepsNewestSessionsFindable()
    {
        var sessions = new LocalApiDictationSessions();
        var registered = new List<LocalApiDictationSession>();
        for (var generation = 1; generation <= LocalApiDictationSessions.Capacity * 3; generation++)
        {
            registered.Add(sessions.Register(generation));
            // A freed Dictionary slot once received the newest session, which was then evicted as "oldest".
            Assert.NotNull(sessions.Find(registered[^1].Id));
        }
        var retained = registered.TakeLast(LocalApiDictationSessions.Capacity).ToArray();
        Assert.All(retained, session => Assert.Equal(session, sessions.Find(session.Id)));
        Assert.All(registered.SkipLast(LocalApiDictationSessions.Capacity), session => Assert.Null(sessions.Find(session.Id)));
    }

    [Fact]
    public void ARefusedDictationNamesTheReasonOnlyForItsOwnRecording()
    {
        var sessions = new LocalApiDictationSessions();
        var earlier = sessions.Register(1);
        var refused = sessions.Register(2);
        // Refused while the microphone still records: nothing is decided until the recording ends.
        sessions.Refresh(2, true, false, 0, null, "not allowed");
        Assert.Equal("recording", sessions.Find(refused.Id)!.Status);
        Assert.Equal("Dictation did not produce a completed transcript.", sessions.Find(earlier.Id)!.Error);
        sessions.Refresh(2, false, false, 0, null, "not allowed");
        Assert.Equal("failed", sessions.Find(refused.Id)!.Status);
        Assert.Equal("not allowed", sessions.Find(refused.Id)!.Error);
        // A transcript that was already delivered stays completed.
        var delivered = sessions.Register(3);
        sessions.Refresh(3, false, false, 3, Record("done"), "not allowed");
        Assert.Equal("completed", sessions.Find(delivered.Id)!.Status);
        Assert.Null(sessions.Find(delivered.Id)!.Error);
    }
}
