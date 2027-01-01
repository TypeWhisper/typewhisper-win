using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecorderSpoolTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "recorder-spool-" + Guid.NewGuid());

    private static TimeSpan Samples(int count) => TimeSpan.FromSeconds(count / (double)RecorderSpool.SampleRate);
    // A mixed sample: the sum of each source's 16-bit value.
    private static float Level(params float[] sources) => sources.Sum(source => (int)(short)(source * short.MaxValue)) / 32767f;

    [Fact]
    public void ARecordingWithoutTextIsStillKnownAfterACrash()
    {
        foreach (var audioOnly in new[] { true, false })
        {
            var spool = new RecorderSpool(_directory, audioOnly);
            spool.Append(RecorderTrack.Microphone, new float[1600]);
            spool.Flush();
            spool.Dispose();
            var found = Assert.Single(RecorderSpool.FindUnpublished(_directory));
            Assert.Equal(audioOnly, found.AudioOnly);
            found.Delete();
            Assert.Empty(Directory.EnumerateFiles(_directory));
        }
    }

    [Fact]
    public void TheFinishedFileIsOnTheDiskBeforeItsTrackFilesCanBeDeleted()
    {
        using var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.Microphone, new float[1600]);
        Directory.CreateDirectory(_directory);
        using var output = new WatchedStream(Path.Combine(_directory, "recording.wav"));
        spool.WriteWave(output);
        Assert.Equal(output.Length, output.OnDisk);
    }

    private sealed class WatchedStream(string path) : FileStream(path, FileMode.Create, FileAccess.Write)
    {
        /// <summary>How much of the file was forced onto the disk.</summary>
        public long OnDisk { get; private set; }
        public override void Flush(bool flushToDisk) { base.Flush(flushToDisk); if (flushToDisk) OnDisk = Length; }
    }

    [Fact]
    public void NoAudioIsWrittenBeforeTheMarkThatKeepsItFromBecomingText()
    {
        // A file in place of the directory: nothing can be written there.
        File.WriteAllText(_directory, "");
        using var spool = new RecorderSpool(_directory, audioOnly: true);
        spool.Append(RecorderTrack.Microphone, new float[1600]);
        Assert.ThrowsAny<IOException>(spool.Flush);
        File.Delete(_directory);
        spool.Flush();
        Assert.Single(Directory.EnumerateFiles(_directory, "*.audio-only"));
        Assert.Single(Directory.EnumerateFiles(_directory, "*" + RecorderSpool.TrackExtension));
    }

    [Fact]
    public void SegmentEndClipsTheLongerSourceAndPadsTheShorterOneBeforeMixing()
    {
        using var spool = new RecorderSpool(_directory);
        // A microphone peak above the normalization target keeps its level.
        spool.Append(RecorderTrack.Microphone, [0.8f, 0, 0, 0, 0.9f]);
        spool.Append(RecorderTrack.System, [0.1f, 0.1f]);
        Assert.Equal(4, spool.EndSegment(Samples(4)));
        Assert.Equal(new[] { Level(0.8f, 0.1f), Level(0.1f), 0, 0 }, TestRecorder.Read(spool));
    }

    [Fact]
    public void QuietMicrophoneIsRaisedToTheNormalizationPeakLikeADictation()
    {
        using var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.Microphone, [0.25f, -0.125f]);
        spool.EndSegment(Samples(2));
        var samples = TestRecorder.Read(spool);
        Assert.InRange(samples[0], 0.70f, 0.71f);
        Assert.InRange(samples[1], -0.36f, -0.35f);
    }

    [Fact]
    public void SourceThatJoinsInALaterSegmentStartsOnTheSharedTimeline()
    {
        using var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.System, [0.1f, 0.1f]);
        spool.EndSegment(Samples(2));
        spool.Flush();
        spool.Append(RecorderTrack.Microphone, [0.8f, 0.8f]);
        spool.Append(RecorderTrack.System, [0.1f, 0.1f]);
        spool.EndSegment(Samples(2));
        Assert.Equal(new[] { Level(0.1f), Level(0.1f), Level(0.8f, 0.1f), Level(0.8f, 0.1f) }, TestRecorder.Read(spool));
    }

    [Fact]
    public void ASourceThatWasMissingContinuesAtItsPlaceInTheRunningSegment()
    {
        using var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.System, [0.1f, 0.1f]);
        spool.EndSegment(Samples(2));
        spool.Append(RecorderTrack.System, [0.1f, 0.1f, 0.1f, 0.1f, 0.1f]);
        spool.Append(RecorderTrack.Microphone, [0.8f]);
        // Away from the second to the fourth sample of this segment.
        spool.AlignTrack(RecorderTrack.Microphone, Samples(4));
        // Already there: nothing is cut or added.
        spool.AlignTrack(RecorderTrack.Microphone, Samples(3));
        spool.Append(RecorderTrack.Microphone, [0.8f]);
        spool.EndSegment(Samples(5));
        Assert.Equal(new[] { Level(0.1f), Level(0.1f), Level(0.8f, 0.1f), Level(0.1f), Level(0.1f), Level(0.1f), Level(0.8f, 0.1f) }, TestRecorder.Read(spool));
    }

    [Fact]
    public void ASourceThatJoinsHoursLaterCostsNoMemoryForTheSilenceBefore()
    {
        using var spool = new RecorderSpool(_directory);
        var before = GC.GetAllocatedBytesForCurrentThread();
        spool.AlignTrack(RecorderTrack.System, TimeSpan.FromHours(4));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1 << 20);
        // Silence alone is no recording.
        Assert.Equal(0, spool.EndSegment(TimeSpan.FromHours(4)));
        spool.Delete();
    }

    [Fact]
    public void SegmentWithoutAudioAddsNothingAndAnEmptyRecordingCannotBePublished()
    {
        using var spool = new RecorderSpool(_directory);
        Assert.Equal(0, spool.EndSegment(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, spool.SampleCount);
        Assert.Throws<InvalidOperationException>(() => TestRecorder.Read(spool));
        Assert.False(Directory.Exists(_directory) && Directory.EnumerateFiles(_directory).Any());
    }

    [Fact]
    public void LimitCountsActiveTimeAcrossSegmentsWithoutWritingThePaddingFirst()
    {
        var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.System, [0.1f]);
        Assert.Equal(RecorderSpool.SampleRate * 60 * 60 * 3, spool.EndSegment(TimeSpan.FromHours(3)));
        Assert.False(spool.Full);
        spool.Append(RecorderTrack.System, [0.1f]);
        spool.EndSegment(TimeSpan.FromHours(3));
        Assert.Equal(RecorderSpool.MaximumSamples, spool.SampleCount);
        Assert.Equal(TimeSpan.FromHours(5), spool.Duration);
        Assert.True(spool.Full);
        spool.Delete();
        Assert.False(Directory.Exists(_directory) && Directory.EnumerateFiles(_directory).Any());
    }

    [Fact]
    public void FailedWriteKeepsTheAudioQueuedUntilTheDiskWorksAgain()
    {
        File.WriteAllText(_directory, "blocks the spool directory");
        using var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.System, [0.1f, 0.2f]);
        Assert.ThrowsAny<IOException>(spool.Flush);
        spool.Append(RecorderTrack.System, [0.3f]);
        spool.EndSegment(Samples(3));
        File.Delete(_directory);
        spool.Flush();
        Assert.Equal(TestRecorder.Quantize(0.1f, 0.2f, 0.3f), TestRecorder.Read(spool));
    }

    [Fact]
    public void TrackThatCannotBeWrittenDoesNotHoldBackTheOtherTrack()
    {
        using var spool = new RecorderSpool(_directory);
        // A folder where the microphone track belongs makes only that track fail.
        var microphone = Path.Combine(_directory, $"{spool.Id}-microphone{RecorderSpool.TrackExtension}");
        Directory.CreateDirectory(microphone);
        spool.Append(RecorderTrack.Microphone, [0.8f, 0.8f]);
        spool.Append(RecorderTrack.System, [0.1f, 0.1f]);
        Assert.ThrowsAny<Exception>(spool.Flush);
        Assert.Equal(4, new FileInfo(Path.Combine(_directory, $"{spool.Id}-system{RecorderSpool.TrackExtension}")).Length);
        spool.EndSegment(Samples(2));
        Directory.Delete(microphone);
        spool.Flush();
        Assert.Equal(new[] { Level(0.8f, 0.1f), Level(0.8f, 0.1f) }, TestRecorder.Read(spool));
    }

    [Fact]
    public async Task RecordingThatWasNeverPublishedIsFoundAndCanStillBeSaved()
    {
        var recordings = Path.Combine(_directory, "published");
        var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.Microphone, [0.8f, 0.8f, 0.8f]);
        spool.Append(RecorderTrack.System, [0.1f, 0.1f]);
        spool.Flush();
        // The app ended mid-recording: the files stay, the open segment was never ended.
        spool.Dispose();
        File.WriteAllText(Path.Combine(_directory, "notes.pcm"), "not a track");

        var found = Assert.Single(RecorderSpool.FindUnpublished(_directory));
        Assert.Equal(3, found.SampleCount);
        var path = await RecorderWavStore.SaveAsync(recordings, found, "recovered");
        found.Delete();

        Assert.Equal(new[] { Level(0.8f, 0.1f), Level(0.8f, 0.1f), Level(0.8f) }, TestRecorder.Samples(File.ReadAllBytes(path)));
        Assert.StartsWith("recording-recovered-", Path.GetFileName(path));
        Assert.Empty(RecorderSpool.FindUnpublished(_directory));
    }

    [Fact]
    public async Task PublishingKeepsTheTrackFilesUntilTheRecorderDiscardsThem()
    {
        var recordings = Path.Combine(_directory, "published");
        var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.System, [0.1f]);
        spool.EndSegment(Samples(1));
        Assert.False(RecorderWavStore.IsPublished(recordings, spool));
        var path = await RecorderWavStore.SaveAsync(recordings, spool);
        Assert.EndsWith($"-{spool.Id}.wav", path);
        // The app ended before the track files were removed: recovery sees that the recording was published.
        var leftover = Assert.Single(RecorderSpool.FindUnpublished(_directory));
        Assert.Equal(spool.Id, leftover.Id);
        Assert.True(RecorderWavStore.IsPublished(recordings, leftover));
        spool.Delete();
        Assert.Empty(RecorderSpool.FindUnpublished(_directory));
    }

    // Somebody spoke before and says nothing now. The noise of the microphone must not become as loud as the voice was.
    [Fact]
    public void APauseIsReadAsQuietAsInTheSavedRecording()
    {
        using var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.Microphone, [.. Enumerable.Repeat(0.5f, 100), .. Enumerable.Repeat(0.02f, 100)]);
        spool.Flush();
        Assert.InRange(spool.Read(0, 100).Max(), 0.70f, 0.71f);
        Assert.InRange(spool.Read(100, 100).Max(), 0.02f, 0.03f);
    }

    [Fact]
    public async Task ALongTitleKeepsWhatTheRecordingSaysAboutItself()
    {
        var recordings = Path.Combine(_directory, "published");
        var spool = new RecorderSpool(_directory);
        spool.Append(RecorderTrack.Microphone, [0.5f]);
        spool.EndSegment(Samples(1));
        var path = await RecorderWavStore.SaveAsync(recordings, spool, new string('a', 511) + string.Concat(Enumerable.Repeat("\U0001F399", 3000)));
        spool.Delete();
        var saved = Assert.Single(await new RecorderLibraryStore(recordings).ReadAsync());
        Assert.Equal(path, saved.FilePath);
        Assert.Equal((new string('a', 511), true, false), (saved.Info!.Title, saved.Info.Microphone, saved.Info.ComputerSound));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        else if (File.Exists(_directory)) File.Delete(_directory);
    }
}
