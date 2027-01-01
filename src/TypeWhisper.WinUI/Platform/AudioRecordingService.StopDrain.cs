using System.Diagnostics;

namespace TypeWhisper.WinUI.Platform;

public sealed partial class AudioRecordingService
{
    // The end of the last word may still be on its way through the microphone when the key is released, so a stop keeps
    // capturing for this long. A recording that already ends quietly only waits until the audio spoken before the
    // release has arrived.
    private static readonly TimeSpan StopDrainDuration = TimeSpan.FromMilliseconds(120);
    private const int StopDrainMinimumSamples = SampleRate * 30 / 1000;
    // Someone who is still speaking after that finishes the word, as in the macOS app. Counted from the stop request.
    private static readonly TimeSpan SpeechDrainDuration = TimeSpan.FromMilliseconds(350);

    /// <summary>The drain without speech after the stop request. Tests replace it so that they do not depend on the runner's timing.</summary>
    internal TimeSpan StopDrainLimit { get; init; } = StopDrainDuration;
    /// <summary>The longest drain, for a speaker who is still heard. Tests replace it like <see cref="StopDrainLimit"/>.</summary>
    internal TimeSpan SpeechDrainLimit { get; init; } = SpeechDrainDuration;

    // Quiet means 150 ms in which every 50 ms stay below this level, as in the macOS app's release tail, and also
    // this many times below the loudest part of the recording. Without the second bound, words from a microphone with
    // little gain would count as quiet.
    private const int QuietWindowSamples = SampleRate * 150 / 1000;
    private const int QuietFrameSamples = SampleRate * 50 / 1000;
    private const float QuietRmsLevel = 0.004f;
    private const float QuietBelowLoudest = 40;

    // Only clear speech since the stop request makes the drain longer: 50 ms of the last 100 this close to the loudest
    // part and this far above the room. In a noisy room, a fixed level would make every stop wait for the longest drain.
    private const int SpeechWindowSamples = 2 * QuietFrameSamples;
    private const float SpeechBelowLoudest = 20;
    private const float SpeechAboveRoom = 3;
    private const float QuietAboveRoom = 2;
    // An input that is still starting delivers digital silence, which says nothing about the room.
    private const float DigitalSilenceRms = 0.00001f;

    // The newest input of the recording before any gain. Guarded by _bufferLock like the fields below.
    private readonly float[] _recentInput = new float[QuietWindowSamples];
    private int _recentInputCount, _recentInputNext;
    private float _frameEnergy;
    private int _frameSamples;
    // The quietest 50 ms of the recording.
    private float _roomRms = float.MaxValue;
    private int _samplesSinceStopRequest;
    private bool _drainsSpeech;
    private TaskCompletionSource? _quietAfterStopRequest;

    // Called under the sample-buffer lock when a recording starts.
    private void ResetStopDrain()
    {
        _recentInputCount = 0;
        _frameEnergy = 0;
        _frameSamples = 0;
        _roomRms = float.MaxValue;
    }

    private async Task DrainAfterStopRequestAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_bufferLock)
        {
            // The microphone is gone, so there is no last word to wait for.
            if (_keptSamples is not null) return;
            _samplesSinceStopRequest = 0;
            _drainsSpeech = false;
            _quietAfterStopRequest = quiet;
        }
        var speech = false;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            // Cancellation also ends the drain; the stop still returns the samples captured so far. Without
            // ConfigureAwait(false) the continuation would be posted back to the caller's synchronization context,
            // which for dictation is the UI thread.
            await Task.WhenAny(quiet.Task, Task.Delay(StopDrainLimit, limit.Token)).ConfigureAwait(false);
            if (!quiet.Task.IsCompleted && !cancellationToken.IsCancellationRequested)
            {
                lock (_bufferLock) speech = _drainsSpeech = SpeakerIsHeard();
                if (speech) await Task.WhenAny(quiet.Task, Task.Delay(RemainingSpeechDrain(started), limit.Token)).ConfigureAwait(false);
            }
            limit.Cancel();
        }
        lock (_bufferLock)
            if (ReferenceEquals(_quietAfterStopRequest, quiet)) _quietAfterStopRequest = null;
        AudioCaptureDiagnostics.Log(
            $"StopDrain sequence={_activeRecordingSequence} quiet={quiet.Task.IsCompleted} speech={speech} ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
    }

    private TimeSpan RemainingSpeechDrain(long started)
    {
        if (SpeechDrainLimit == Timeout.InfiniteTimeSpan) return SpeechDrainLimit;
        var remaining = SpeechDrainLimit - Stopwatch.GetElapsedTime(started);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    /// <summary>
    /// Keeps the newest input and the room's level for the drain. Called under the sample-buffer lock with the input before
    /// the gain, which would lift room noise. Returns the drain to end once these samples have reached everyone who
    /// receives them, or null while it has to go on.
    /// </summary>
    private TaskCompletionSource? ObserveInputForStopDrain(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            _recentInput[_recentInputNext] = sample;
            _recentInputNext = (_recentInputNext + 1) % QuietWindowSamples;
            _frameEnergy += sample * sample;
            if (++_frameSamples < QuietFrameSamples) continue;
            var rms = MathF.Sqrt(_frameEnergy / QuietFrameSamples);
            if (rms > DigitalSilenceRms) _roomRms = Math.Min(_roomRms, rms);
            _frameEnergy = 0;
            _frameSamples = 0;
        }
        _recentInputCount = Math.Min(_recentInputCount + samples.Length, QuietWindowSamples);
        if (_quietAfterStopRequest is null) return null;
        _samplesSinceStopRequest += samples.Length;
        // A recording without clear speech keeps the full drain: whatever it holds is hard to tell from the room.
        if (_samplesSinceStopRequest < StopDrainMinimumSamples || !HasSpeechEnergy) return null;
        var level = Math.Min(QuietRmsLevel, _preGainPeakRms / QuietBelowLoudest);
        if (_drainsSpeech && _roomRms < float.MaxValue) level = Math.Max(level, QuietAboveRoom * _roomRms);
        return LoudestRecentFrame(QuietWindowSamples) < level ? _quietAfterStopRequest : null;
    }

    // Called under the sample-buffer lock.
    private bool SpeakerIsHeard() => HasSpeechEnergy && _samplesSinceStopRequest >= SpeechWindowSamples && _roomRms < float.MaxValue
        && LoudestRecentFrame(SpeechWindowSamples) >= Math.Max(_preGainPeakRms / SpeechBelowLoudest, SpeechAboveRoom * _roomRms);

    /// <summary>The highest RMS level of the 50 ms frames in the newest <paramref name="window"/> samples, infinite before that much arrived.</summary>
    private float LoudestRecentFrame(int window)
    {
        if (_recentInputCount < window) return float.PositiveInfinity;
        float loudest = 0;
        for (var frame = QuietWindowSamples - window; frame < QuietWindowSamples; frame += QuietFrameSamples)
        {
            float energy = 0;
            for (var i = frame; i < frame + QuietFrameSamples; i++)
            {
                var sample = _recentInput[(_recentInputNext + i) % QuietWindowSamples];
                energy += sample * sample;
            }
            loudest = Math.Max(loudest, energy);
        }
        return MathF.Sqrt(loudest / QuietFrameSamples);
    }
}
