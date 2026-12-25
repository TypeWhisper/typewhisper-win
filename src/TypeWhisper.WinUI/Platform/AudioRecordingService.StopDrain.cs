using System.Diagnostics;

namespace TypeWhisper.WinUI.Platform;

public sealed partial class AudioRecordingService
{
    // The end of the last word may still be on its way through the microphone when the key is released, so a stop keeps
    // capturing: for this long while the speaker is still heard, and only until the audio spoken before the release has
    // arrived when the recording already ends quietly.
    private static readonly TimeSpan StopDrainDuration = TimeSpan.FromMilliseconds(120);
    private const int StopDrainMinimumSamples = SampleRate * 30 / 1000;

    /// <summary>The longest drain. Tests replace it so that they do not depend on the runner's timing.</summary>
    internal TimeSpan StopDrainLimit { get; init; } = StopDrainDuration;

    // Quiet means 150 ms in which every 50 ms stay below this level, as in the macOS app's release tail, and also
    // this many times below the loudest part of the recording. Without the second bound, words from a microphone with
    // little gain would count as quiet.
    private const int QuietWindowSamples = SampleRate * 150 / 1000;
    private const int QuietFrameSamples = SampleRate * 50 / 1000;
    private const float QuietRmsLevel = 0.004f;
    private const float QuietBelowLoudest = 40;

    // The newest input of the recording before any gain, for the quiet check. Guarded by _bufferLock like the fields below.
    private readonly float[] _recentInput = new float[QuietWindowSamples];
    private int _recentInputCount, _recentInputNext;
    private int _samplesSinceStopRequest;
    private TaskCompletionSource? _quietAfterStopRequest;

    private async Task DrainAfterStopRequestAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_bufferLock)
        {
            _samplesSinceStopRequest = 0;
            _quietAfterStopRequest = quiet;
        }
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            // Cancellation also ends the drain; the stop still returns the samples captured so far. Without
            // ConfigureAwait(false) the continuation would be posted back to the caller's synchronization context,
            // which for dictation is the UI thread.
            await Task.WhenAny(quiet.Task, Task.Delay(StopDrainLimit, limit.Token)).ConfigureAwait(false);
            limit.Cancel();
        }
        lock (_bufferLock)
            if (ReferenceEquals(_quietAfterStopRequest, quiet)) _quietAfterStopRequest = null;
        AudioCaptureDiagnostics.Log(
            $"StopDrain sequence={_activeRecordingSequence} quiet={quiet.Task.IsCompleted} ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
    }

    /// <summary>
    /// Keeps the newest input for the quiet check. Called under the sample-buffer lock with the input before the gain,
    /// which would lift room noise above the level. Returns the drain to end once these samples have reached everyone who
    /// receives them, or null while it has to go on.
    /// </summary>
    private TaskCompletionSource? ObserveInputForStopDrain(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples[Math.Max(0, samples.Length - QuietWindowSamples)..])
        {
            _recentInput[_recentInputNext] = sample;
            _recentInputNext = (_recentInputNext + 1) % QuietWindowSamples;
        }
        _recentInputCount = Math.Min(_recentInputCount + samples.Length, QuietWindowSamples);
        if (_quietAfterStopRequest is null) return null;
        _samplesSinceStopRequest += samples.Length;
        // A recording without clear speech keeps the full drain: whatever it holds is hard to tell from the room.
        return _samplesSinceStopRequest >= StopDrainMinimumSamples && HasSpeechEnergy && RecentInputIsQuiet() ? _quietAfterStopRequest : null;
    }

    private bool RecentInputIsQuiet()
    {
        if (_recentInputCount < QuietWindowSamples) return false;
        var level = Math.Min(QuietRmsLevel, _preGainPeakRms / QuietBelowLoudest);
        for (var frame = 0; frame < QuietWindowSamples; frame += QuietFrameSamples)
        {
            float energy = 0;
            for (var i = frame; i < frame + QuietFrameSamples; i++)
            {
                var sample = _recentInput[(_recentInputNext + i) % QuietWindowSamples];
                energy += sample * sample;
            }
            if (MathF.Sqrt(energy / QuietFrameSamples) >= level) return false;
        }
        return true;
    }
}
