using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>What an engine recognized in a part of a recording, with times from the start of that part.</summary>
/// <param name="Engine">The engine and model. When they change, the recording starts over with the new ones.</param>
/// <param name="Text">The recognized text, empty when nobody spoke.</param>
/// <param name="Segments">The timed segments, if the engine returns any.</param>
/// <param name="Language">The language the engine detected.</param>
public sealed record RecordingPart(string Engine, string Text, IReadOnlyList<TranscriptionSegment> Segments, string? Language)
{
    /// <summary>The text as the engine returned it, before anything was corrected in it.</summary>
    public string Raw { get; init; } = Text;

    /// <summary>The single words with their times, if the engine returns any.</summary>
    public IReadOnlyList<TranscriptionSegment> Words { get; init; } = [];
}

/// <summary>
/// Transcribes a recording in parts of a few seconds of work each. Dictation and the recorder use the same engine and
/// microphone; between two parts, and only there, they get their turn without anything being thrown away.
/// </summary>
public static class RecordingTranscriber
{
    private const int Rate = RecorderSpool.SampleRate;
    private const int Shortest = 30 * Rate;
    // About 19 MB as WAV. Providers take 25 MB and more.
    private const int Longest = 10 * 60 * Rate;
    private const int Window = Rate / 10;
    // Far below the quietest speech a microphone delivers; a muted hour is not sent anywhere and no engine invents words for it.
    private const float SilentPeak = 0.002f;

    /// <summary>Transcribes the whole recording and returns the joined text with times on its timeline.</summary>
    /// <param name="audio">The recording.</param>
    /// <param name="local">Whether the engine runs on this PC. A service is asked for longer parts, since every request counts.</param>
    /// <param name="decode">Waits for its turn and transcribes one part.</param>
    /// <param name="progress">The completed share between 0 and 1.</param>
    /// <param name="ct">Ends the transcription.</param>
    /// <param name="clock">Measures how long a part takes.</param>
    public static async Task<RecordingPart> RunAsync(RecordingAudio audio, bool local,
        Func<float[], CancellationToken, Task<RecordingPart>> decode, IProgress<double>? progress, CancellationToken ct, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(decode);
        clock ??= TimeProvider.System;
        var target = TimeSpan.FromSeconds(local ? 5 : 10);
        var limit = (local ? 60 : 5 * 60) * Rate;
        var parts = new List<(long Offset, RecordingPart Part)>();
        for (long offset = 0; offset < audio.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var position = offset;
            // A short rest belongs to the last part instead of being one without context.
            var length = audio.Length - offset <= limit * 5L / 4 ? (int)(audio.Length - offset) : limit;
            var samples = await Task.Run(() =>
            {
                var read = audio.Read(position, length);
                return position + read.Length < audio.Length ? read[..Cut(read)] : read;
            }, ct);
            if (samples.Length == 0) break;
            offset += samples.Length;
            if (!IsSilent(samples))
            {
                var began = clock.GetTimestamp();
                var part = await decode(samples, ct);
                ct.ThrowIfCancellationRequested();
                var took = clock.GetElapsedTime(began);
                if (parts.Count > 0 && parts[0].Part.Engine != part.Engine) { parts.Clear(); offset = 0; progress?.Report(0); continue; }
                parts.Add((position, part));
                if (samples.Length >= Shortest && took > TimeSpan.Zero)
                    limit = (int)Math.Clamp(samples.Length * (target / took), Shortest, Longest);
            }
            progress?.Report(offset / (double)audio.Length);
        }
        var languages = parts.Select(item => item.Part.Language).Where(language => !string.IsNullOrWhiteSpace(language)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // Words of some parts only would look like the whole recording to whoever reads them instead of the segments.
        var complete = parts.All(item => item.Part.Words.Count > 0 || string.IsNullOrWhiteSpace(item.Part.Text));
        return new(parts.Count == 0 ? "" : parts[0].Part.Engine,
            string.Join(" ", parts.Select(item => item.Part.Text.Trim()).Where(text => text.Length > 0)),
            OnTheTimeline(part => part.Segments), languages is [var only] ? only : null)
        { Raw = string.Join(" ", parts.Select(item => item.Part.Raw.Trim()).Where(text => text.Length > 0)), Words = complete ? OnTheTimeline(part => part.Words) : [] };

        TranscriptionSegment[] OnTheTimeline(Func<RecordingPart, IReadOnlyList<TranscriptionSegment>> of) => parts.SelectMany(item => of(item.Part).Select(segment => segment with
        {
            Start = segment.Start + item.Offset / (double)Rate,
            End = segment.End + item.Offset / (double)Rate
        })).ToArray();
    }

    // The middle of the quietest tenth of a second near the end, so that no word is split.
    internal static int Cut(ReadOnlySpan<float> samples)
    {
        var cut = samples.Length;
        var quietest = double.MaxValue;
        for (var end = samples.Length; end - Window >= Math.Max(samples.Length / 2, samples.Length - 15 * Rate); end -= Window)
        {
            double energy = 0;
            foreach (var sample in samples.Slice(end - Window, Window)) energy += sample * sample;
            if (energy < quietest) (quietest, cut) = (energy, end - Window / 2);
        }
        return cut;
    }

    internal static bool IsSilent(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples) if (Math.Abs(sample) > SilentPeak) return false;
        return true;
    }
}
