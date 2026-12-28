using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecordingLiveTextTests
{
    private const int Rate = RecorderSpool.SampleRate;
    private long _length;
    private readonly List<int> _decoded = [];
    private readonly List<(long Start, int Count)> _read = [];
    private Func<int, string?> _answer = samples => $"{samples / Rate}s";
    private readonly Clock _clock = new();

    private RecordingLiveText Create(bool local = true) => new(() => _length,
        (start, count) => { _read.Add((start, count)); return Enumerable.Repeat(0.1f, count).ToArray(); },
        (samples, _) => { _decoded.Add(samples.Length); return Task.FromResult(_answer(samples.Length)); }, local, _clock);

    [Fact]
    public async Task TheNewestTextFollowsAndSettlesAfterAPart()
    {
        var text = Create();
        _length = 3 * Rate;
        Assert.False(await text.StepAsync(true, default));
        Assert.Equal(("", "3s"), (text.Earlier, text.Latest));
        // Nothing new was said, so nothing is transcribed again.
        await text.StepAsync(true, default);
        Assert.Single(_decoded);

        _length = 16 * Rate;
        Assert.True(await text.StepAsync(true, default));
        Assert.Equal("", text.Earlier);
        var settled = text.Latest;
        _length = 40 * Rate;
        await text.StepAsync(true, default);
        Assert.Equal(settled, text.Earlier);
    }

    [Fact]
    public async Task AServiceGetsEverySecondOnlyOnce()
    {
        var text = Create(local: false);
        for (_length = Rate; _length <= 45 * Rate; _length += Rate) await text.StepAsync(true, default);
        Assert.InRange(_decoded.Sum(count => (long)count), 1, 45 * Rate);
        Assert.InRange(_decoded.Count, 2, 6);
        // Each part begins where the one before ended.
        long next = 0;
        foreach (var (part, count) in _read.Where(read => read.Count > 0).Zip(_decoded)) { Assert.Equal(next, part.Start); next += count; }
    }

    [Fact]
    public async Task ItEndsWhenTheEngineIsTooFarBehind()
    {
        var text = Create();
        _length = RecordingLiveText.MostBehind + Rate;
        await text.StepAsync(true, default);
        Assert.True(text is { Ended: true, TooSlow: true });
        Assert.Empty(_decoded);
    }

    [Fact]
    public async Task NothingIsTranscribedWithoutAReaderAndItGoesOnNearTheEnd()
    {
        var text = Create();
        _length = 3 * Rate;
        await text.StepAsync(true, default);
        for (; _length < 600 * Rate; _length += 30 * Rate) await text.StepAsync(false, default);
        Assert.Single(_decoded);
        await text.StepAsync(true, default);
        Assert.False(text.Ended);
        Assert.Equal(("", "10s"), (text.Earlier, text.Latest));
    }

    [Fact]
    public async Task ABusyEngineIsAskedAgainAndAFailingOneIsLeftAlone()
    {
        var text = Create();
        _length = 3 * Rate;
        _answer = _ => null;
        for (var index = 0; index < 5; index++) await text.StepAsync(true, default);
        Assert.False(text.Ended);
        Assert.Equal("", text.Latest);

        var failures = 0;
        text.Failed += _ => failures++;
        _answer = _ => throw new HttpRequestException("away");
        for (var index = 0; index < 3; index++) await text.StepAsync(true, default);
        Assert.True(text is { Ended: true, TooSlow: false });
        Assert.Equal(3, failures);
    }

    [Fact]
    public async Task ASlowEngineRestsTwiceAsLongAsItWorked()
    {
        var text = Create();
        _length = 3 * Rate;
        _answer = _ => { _clock.Now += TimeSpan.FromSeconds(4); return "slow"; };
        await text.StepAsync(true, default);
        _length = 8 * Rate;
        _clock.Now += TimeSpan.FromSeconds(7);
        await text.StepAsync(true, default);
        Assert.Single(_decoded);
        _clock.Now += TimeSpan.FromSeconds(1);
        await text.StepAsync(true, default);
        Assert.Equal(2, _decoded.Count);
    }

    [Fact]
    public async Task ASlowEngineRestsAlsoWhenItIsBehindAndThenGivesUp()
    {
        var text = Create();
        _answer = _ => { _clock.Now += TimeSpan.FromSeconds(10); return "slow"; };
        _length = 20 * Rate;
        Assert.True(await text.StepAsync(true, default));
        _length = 40 * Rate;
        Assert.False(await text.StepAsync(true, default));
        Assert.Single(_decoded);
        // Ten seconds of work for fifteen of sound is more than its share, so it falls back until it ends.
        for (; !text.Ended && _length < 600 * Rate; _length += Rate) { _clock.Now += TimeSpan.FromSeconds(1); await text.StepAsync(true, default); }
        Assert.True(text.TooSlow);
        Assert.True(_decoded.Count * 10 * 3 <= _length / Rate + 60);
    }

    [Fact]
    public void ARunningRecordingCanBeReadWhileItGrows()
    {
        var folder = Directory.CreateTempSubdirectory("live").FullName;
        try
        {
            using var spool = new RecorderSpool(folder);
            Assert.Equal(0, spool.ReadableSamples);
            spool.Append(RecorderTrack.System, Enumerable.Repeat(0.25f, 3 * Rate).ToArray());
            spool.Append(RecorderTrack.Microphone, Enumerable.Repeat(0.5f, 2 * Rate).ToArray());
            Assert.Equal(0, spool.ReadableSamples);
            spool.Flush();
            Assert.Equal(2 * Rate, spool.ReadableSamples);
            var both = spool.Read(Rate, 2 * Rate);
            Assert.Equal(2 * Rate, both.Length);
            Assert.Equal(0.957f, both[0], 0.002f);
            // The microphone has nothing there yet.
            Assert.Equal(0.25f, both[^1], 0.002f);
            spool.Append(RecorderTrack.System, new float[Rate]);
            spool.Flush();
            Assert.Equal(3 * Rate, spool.ReadableSamples);
            spool.Delete();
            Assert.Empty(spool.Read(0, Rate));
            Assert.Equal(0, spool.ReadableSamples);
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed class Clock : TimeProvider
    {
        internal TimeSpan Now { get; set; } = TimeSpan.FromHours(1);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }
}
