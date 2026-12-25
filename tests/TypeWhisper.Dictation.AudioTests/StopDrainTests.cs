using TypeWhisper.WinUI.Platform;
using Xunit;

public sealed class StopDrainTests
{
    private const int Block = 480; // 30 ms, as the capture adapter delivers them

    [Fact]
    public async Task AQuietEndStopsOnceTheAudioSpokenBeforeTheReleaseHasArrived()
    {
        using var capture = new Capture();
        capture.Speak(10);
        capture.Pause(5);

        var stop = capture.Stop();
        await capture.AssertStillDrainingAsync(stop); // The end of a word may still be on its way.
        capture.Pause(1);

        Assert.Equal(16 * Block, (await stop.WaitAsync(Capture.Timeout))!.Length);
    }

    [Fact]
    public async Task SpeechAfterTheReleaseIsKept()
    {
        using var capture = new Capture();
        capture.Speak(10);
        capture.Pause(4);

        var stop = capture.Stop();
        capture.Speak(3);
        capture.Pause(4);
        await capture.AssertStillDrainingAsync(stop);
        capture.Pause(1);

        Assert.Equal(22 * Block, (await stop.WaitAsync(Capture.Timeout))!.Length);
    }

    [Theory]
    // Room noise as loud as quiet speech, a pause shorter than the quiet window, and a recording without clear speech.
    [InlineData(3000, 200, 6)]
    [InlineData(3000, 5, 3)]
    [InlineData(200, 5, 6)]
    // A microphone with little gain: this pause is below the fixed level but only 26 dB below the speech.
    [InlineData(400, 20, 6)]
    public async Task AnUncertainEndKeepsTheFullDrain(short speech, short pause, int pauseBlocks)
    {
        using var capture = new Capture();
        capture.Feed(speech, 10);
        capture.Feed(pause, pauseBlocks);

        var stop = capture.Stop();
        capture.Feed(pause, 1);

        await capture.AssertStillDrainingAsync(stop);
    }

    [Fact]
    public async Task TheDrainEndsAtItsLimitWithoutAQuietEnd()
    {
        using var capture = new Capture(limit: Capture.ShortDrain);
        capture.Speak(10);

        Assert.Equal(10 * Block, (await capture.Stop().WaitAsync(Capture.Timeout))!.Length);
    }

    [Fact]
    public async Task SomeoneStillSpeakingFinishesTheWord()
    {
        using var capture = new Capture(limit: Capture.ShortDrain);
        capture.Pause(4);
        capture.Speak(10);

        var stop = capture.Stop();
        capture.Speak(4);
        await capture.AssertStillDrainingAsync(stop);
        capture.Speak(3);
        capture.Pause(4);
        await capture.AssertStillDrainingAsync(stop); // A sound inside the word can be this short of silence.
        capture.Pause(1);

        Assert.Equal(26 * Block, (await stop.WaitAsync(Capture.Timeout))!.Length);
    }

    [Fact]
    public async Task TheWordEndsAboveTheNoiseOfALoudRoom()
    {
        using var capture = new Capture(limit: Capture.ShortDrain);
        capture.Feed(300, 4);
        capture.Speak(10);

        var stop = capture.Stop();
        capture.Speak(4);
        await capture.AssertStillDrainingAsync(stop);
        capture.Feed(320, 5);

        Assert.Equal(23 * Block, (await stop.WaitAsync(Capture.Timeout))!.Length);
    }

    [Theory]
    // Nothing after the release that is clearly speech: a loud room, a breath, a room too loud to tell, and no audio at all.
    [InlineData(3000, 300, 300, 4)]
    [InlineData(3000, 20, 140, 4)]
    [InlineData(3000, 1200, 2000, 4)]
    [InlineData(3000, 20, 20, 0)]
    // Not a recording of speech.
    [InlineData(300, 20, 300, 4)]
    public async Task ASilentSpeakerWaitsNoLongerThanTheShortDrain(short speech, short room, short afterRelease, int blocks)
    {
        using var capture = new Capture(limit: Capture.ShortDrain);
        capture.Feed(room, 4);
        capture.Feed(speech, 10);

        var stop = capture.Stop();
        capture.Feed(afterRelease, blocks);

        Assert.Equal((14 + blocks) * Block, (await stop.WaitAsync(Capture.Timeout))!.Length);
    }

    [Fact]
    public async Task TheLongestDrainEndsWhileSpeechGoesOn()
    {
        using var capture = new Capture(limit: Capture.ShortDrain, speechLimit: 2 * Capture.ShortDrain);
        capture.Pause(4);
        capture.Speak(10);

        var stop = capture.Stop();
        capture.Speak(4);

        Assert.Equal(18 * Block, (await stop.WaitAsync(Capture.Timeout))!.Length);
    }

    [Fact]
    public async Task AGainDoesNotTurnRoomNoiseIntoSpeech()
    {
        using var capture = new Capture();
        capture.Audio.WhisperModeEnabled = true;
        capture.Speak(10);
        capture.Pause(5);

        var stop = capture.Stop();
        capture.Pause(1);

        await stop.WaitAsync(Capture.Timeout);
    }

    [Fact]
    public async Task TheStopWaitsUntilTheLastSamplesReachedTheLiveStream()
    {
        using var capture = new Capture();
        capture.Speak(10);
        capture.Pause(5);
        Task<float[]?>? stop = null;
        var streamed = 0;
        var finishedBeforeDelivery = false;
        capture.Audio.SamplesAvailable += (_, e) =>
        {
            finishedBeforeDelivery = stop!.Wait(50);
            streamed += e.Samples.Length;
        };

        stop = capture.Stop();
        capture.Pause(1);

        await stop.WaitAsync(Capture.Timeout);
        Assert.False(finishedBeforeDelivery);
        Assert.Equal(Block, streamed);
    }

    [Fact]
    public async Task TheQuietEndOfOneRecordingDoesNotShortenTheNext()
    {
        using var capture = new Capture();
        capture.Speak(10);
        capture.Pause(5);
        var first = capture.Stop();
        capture.Pause(1);
        await first.WaitAsync(Capture.Timeout);

        capture.Audio.StartRecording(enableRecovery: false);
        capture.Speak(1);
        capture.Pause(3); // With the block after the release still less than the quiet window.
        var second = capture.Stop();
        capture.Pause(1);

        await capture.AssertStillDrainingAsync(second);
    }

    [Fact]
    public async Task CancelingEndsTheDrainAndReturnsTheAudio()
    {
        using var capture = new Capture();
        capture.Speak(10);
        var stop = capture.Stop();
        await capture.AssertStillDrainingAsync(stop);

        await capture.CancelAsync();

        Assert.Equal(10 * Block, (await stop.WaitAsync(Capture.Timeout))!.Length);
    }

    private sealed class Capture : IDisposable
    {
        // Only a drain that never ends reaches this.
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
        // Long enough to feed audio on a busy runner before it is over; a stop that is still draining is checked later.
        internal static readonly TimeSpan ShortDrain = TimeSpan.FromMilliseconds(150);
        private readonly ImmediateAudioTests.ReplayInput _input = new();
        private readonly CancellationTokenSource _cancel = new();
        internal AudioRecordingService Audio { get; }

        // Without a limit of its own, only a quiet end or a cancellation finishes a stop.
        internal Capture(TimeSpan? limit = null, TimeSpan? speechLimit = null)
        {
            Audio = new(new ImmediateAudioTests.ReplayDevice(), _input, System.Threading.Timeout.InfiniteTimeSpan)
            {
                NormalizationEnabled = false,
                StopDrainLimit = limit ?? System.Threading.Timeout.InfiniteTimeSpan,
                SpeechDrainLimit = speechLimit ?? System.Threading.Timeout.InfiniteTimeSpan
            };
            Assert.True(Audio.WarmUp());
            Audio.StartRecording(enableRecovery: false);
        }

        internal Task<float[]?> Stop() => Audio.StopRecordingAsync(_cancel.Token);
        internal Task CancelAsync() => _cancel.CancelAsync();
        internal async Task AssertStillDrainingAsync(Task stop)
        {
            await Task.WhenAny(stop, Task.Delay(2 * ShortDrain));
            Assert.False(stop.IsCompleted);
        }

        internal void Speak(int blocks) => Feed(3000, blocks);
        internal void Pause(int blocks) => Feed(20, blocks);
        // A square wave: its RMS level is the amplitude.
        internal void Feed(short amplitude, int blocks)
        {
            for (var block = 0; block < blocks; block++)
                _input.Feed(Enumerable.Range(0, Block).Select(i => i % 2 == 0 ? amplitude : (short)-amplitude).ToArray());
        }

        public void Dispose()
        {
            _cancel.Cancel();
            Audio.Dispose();
            _cancel.Dispose();
        }
    }
}
