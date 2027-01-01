using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TypeWhisper.Presentation;

/// <summary>One source of a recording on disk, read at any place and by several threads at once.</summary>
/// <param name="file">The file with 16-bit samples.</param>
/// <param name="start">Where the samples begin, in bytes.</param>
/// <param name="length">The number of samples of this source.</param>
/// <param name="step">How many samples lie between two of this source, 2 when both sources share the file.</param>
internal sealed class RecordedSource(SafeFileHandle file, long start, long length, int step = 1)
{
    internal long Length => length;

    /// <summary>Reads samples; before the beginning and after the end it is silent.</summary>
    internal float[] Read(long offset, int count)
    {
        var samples = new float[count];
        var from = Math.Clamp(offset, 0, length);
        var available = (int)(Math.Clamp(offset + count, from, length) - from);
        if (available == 0) return samples;
        var pcm = new short[available * step];
        var bytes = MemoryMarshal.AsBytes(pcm.AsSpan(0, (available - 1) * step + 1));
        for (var done = 0; done < bytes.Length;)
        {
            var read = RandomAccess.Read(file, bytes[done..], start + from * 2 * step + done);
            if (read == 0) break;
            done += read;
        }
        for (var index = 0; index < available; index++) samples[from - offset + index] = pcm[index * step] / 32768f;
        return samples;
    }
}

/// <summary>Finds out from both sources of a recording where the user talks and where the others do. It reads the recording in
/// parts, so one of several hours needs no more memory than a short one.</summary>
internal static class SpeakerChannelMeter
{
    private const int Rate = RecorderSpool.SampleRate, Frame = (int)(SpeakerChannels.FrameDuration * Rate);
    private const int LevelBlock = Frame * 2000, Part = Rate * 60;

    /// <summary>Null when a source is missing or empty.</summary>
    /// <param name="microphone">What the microphone recorded.</param>
    /// <param name="system">What the computer played.</param>
    /// <param name="echo">Whether the microphone picked up the computer from loudspeakers.</param>
    internal static ChannelSpeech? Measure(RecordedSource? microphone, RecordedSource? system, out bool echo)
    {
        echo = false;
        if (microphone is not { Length: > 0 } || system is not { Length: > 0 }) return null;
        var microphoneLevels = Levels(microphone);
        var systemLevels = Levels(system);
        var delay = SpeakerChannels.AudibleEchoDelay(microphoneLevels, systemLevels);
        echo = delay is not null;
        return SpeakerChannels.Speech(microphoneLevels, systemLevels, (double)microphone.Length / Rate,
            ranges => Speech(microphone, system, microphoneLevels, systemLevels, delay, ranges));
    }

    private static float[] Levels(RecordedSource source)
    {
        var levels = new List<float>((int)(source.Length / Frame) + 1);
        for (long offset = 0; offset < source.Length; offset += LevelBlock)
            levels.AddRange(SpeakerChannels.Levels(source.Read(offset, (int)Math.Min(LevelBlock, source.Length - offset))));
        return [.. levels];
    }

    // From this rating on a window holds speech, as in SpeechCheck.
    private const float SpeechRating = SpeechCheck.SpeechRating;
    // Speech lasts longer than a key or a click, which reach the rating in single windows.
    private const int MinimumWindows = 4;
    private const double MaximumGap = 0.3;
    // Soft beginnings and endings of words are rated low.
    private const double Slack = 0.5;

    /// <summary>The stretches around <paramref name="ranges"/> in which the microphone holds speech. When it picks up the call
    /// from loudspeakers, that echo is taken out first, because the others' speech is speech too.</summary>
    private static IReadOnlyList<SpeechRange> Speech(RecordedSource microphone, RecordedSource system, float[] microphoneLevels, float[] systemLevels, int? echoDelay, IReadOnlyList<SpeechRange> ranges)
    {
        var echo = echoDelay is { } delay
            ? EchoSuppression.Create(microphone, system, delay * Frame, LoudestFrames(systemLevels)) : null;
        // The network expects a voice at a normal level.
        var gain = Math.Clamp(0.1f / Math.Max(SpeakerChannels.SpeechReference(microphoneLevels), 1e-4f), 1, 20);

        var parts = new List<float>[(microphone.Length + Part - 1) / Part];
        Parallel.For(0, parts.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) }, part =>
        {
            var found = parts[part] = [];
            double from = (double)part * Part / Rate, to = from + (double)Part / Rate;
            var inside = ranges.Where(range => range.End > from && range.Start < to).ToArray();
            if (inside.Length == 0) return;
            var samples = echo?.Remove((long)part * Part, Part) ?? microphone.Read((long)part * Part, Part);
            var window = new float[SileroSpeechModel.WindowLength];
            foreach (var range in inside)
            {
                // The network needs a moment to get used to the sound.
                var first = (int)(Math.Max(0, range.Start - from - Slack) * Rate) / window.Length;
                var last = (int)Math.Min(samples.Length, Math.Max(0, range.End - from) * Rate) / window.Length;
                var model = new SileroSpeechModel(SileroWeights.V62);
                for (var index = first; index < last; index++)
                {
                    for (var i = 0; i < window.Length; i++) window[i] = Math.Clamp(samples[index * window.Length + i] * gain, -1f, 1f);
                    if (model.Rate(window) >= SpeechRating) found.Add((float)(from + (double)index * window.Length / Rate));
                }
            }
        });

        const double length = (double)SileroSpeechModel.WindowLength / Rate;
        var stretches = new List<(SpeechRange Range, int Windows)>();
        // Ranges close to each other share the moment before the second one.
        foreach (var start in parts.SelectMany(part => part.Distinct().Order()))
        {
            if (stretches.Count > 0 && start - stretches[^1].Range.End <= MaximumGap)
                stretches[^1] = (stretches[^1].Range with { End = Math.Max(stretches[^1].Range.End, start + length) }, stretches[^1].Windows + 1);
            else stretches.Add((new(start, start + length), 1));
        }
        return [.. stretches.Where(stretch => stretch.Windows >= MinimumWindows).Select(stretch => new SpeechRange(Math.Max(0, stretch.Range.Start - Slack), stretch.Range.End + Slack))];
    }

    // The places at which the computer is loudest, spread over the recording. The echo is measured there.
    private static long[] LoudestFrames(float[] levels)
    {
        const int maximum = 2000;
        var loudest = Enumerable.Range(0, levels.Length).Where(index => levels[index] > 0).OrderByDescending(index => levels[index]).ToArray();
        loudest = [.. loudest.Take(Math.Max(1, loudest.Length / 4)).Order()];
        var step = Math.Max(1, loudest.Length / maximum);
        return [.. loudest.Where((_, index) => index % step == 0).Select(index => (long)index * Frame)];
    }
}

/// <summary>Takes the known echo of one source out of the other, in bands of 250 Hz: the spectrum of the computer, shifted by the
/// delay, widened a little and held while the room reverberates, times how loud each band comes back.</summary>
internal sealed class EchoSuppression
{
    private const int Length = 512, Hop = Length / 2, BandWidth = 8, Bands = Length / 2 / BandWidth;
    // The delay is measured in frames of 30 ms, so the echo may lie this many steps beside it.
    private const int Jitter = 2;
    private const float Margin = 2.5f;
    private static readonly float DecayPerStep = MathF.Pow(0.7f, Hop / (float)(SpeakerChannels.FrameDuration * RecorderSpool.SampleRate));
    private static readonly float[] Window = [.. Enumerable.Range(0, Length).Select(index => MathF.Sin(MathF.PI * index / Length))];
    // Steps before a part, so what the room still holds of the part before is known.
    private const int LeadIn = 32;

    private readonly RecordedSource _microphone, _system;
    private readonly int _delay;
    private readonly float[] _gains = new float[Bands];

    private EchoSuppression(RecordedSource microphone, RecordedSource system, int delay) => (_microphone, _system, _delay) = (microphone, system, delay);

    /// <param name="microphone">The source with the echo.</param>
    /// <param name="system">The source of the echo.</param>
    /// <param name="delay">How many samples later the echo comes.</param>
    /// <param name="loudest">Places at which the source of the echo is loud.</param>
    internal static EchoSuppression Create(RecordedSource microphone, RecordedSource system, int delay, long[] loudest)
    {
        var echo = new EchoSuppression(microphone, system, delay);
        var ratios = new List<float>[Bands];
        for (var band = 0; band < Bands; band++) ratios[band] = [];
        var transform = new Transform();
        var level = new float[Bands];
        var source = new float[Bands];
        foreach (var place in loudest)
        {
            Array.Clear(source);
            var around = system.Read(place - Jitter * Hop, Length + 2 * Jitter * Hop);
            for (var step = 0; step <= 2 * Jitter; step++)
            {
                transform.Read(around, step * Hop);
                transform.Levels(level);
                for (var band = 0; band < Bands; band++) source[band] = Math.Max(source[band], level[band]);
            }
            transform.Read(microphone.Read(place + delay, Length), 0);
            transform.Levels(level);
            for (var band = 0; band < Bands; band++) if (source[band] > 0) ratios[band].Add(level[band] / source[band]);
        }
        for (var band = 0; band < Bands; band++)
        {
            ratios[band].Sort();
            // The echo is there whenever the computer is loud, the user's voice only now and then.
            echo._gains[band] = ratios[band].Count == 0 ? 0 : ratios[band][(int)((ratios[band].Count - 1) * 0.25)];
        }
        return echo;
    }

    /// <summary>A stretch of the microphone without the echo. What stays is what the user's side adds: a voice, typing, a cough.</summary>
    internal float[] Remove(long offset, int count)
    {
        // Two half overlapping frames cover every sample.
        var steps = count / Hop + 2;
        var microphone = _microphone.Read(offset - Hop, (steps + 1) * Hop);
        var system = _system.Read(offset - Hop - _delay - (LeadIn + Jitter) * Hop, (LeadIn + steps + 1 + 2 * Jitter) * Hop);
        var transform = new Transform();
        var bands = new float[LeadIn + steps + 2 * Jitter][];
        for (var step = 0; step < bands.Length; step++)
        {
            transform.Read(system, step * Hop);
            transform.Levels(bands[step] = new float[Bands]);
        }
        var held = new float[Bands];
        var level = new float[Bands];
        var mask = new float[Bands];
        var output = new float[microphone.Length + Length];
        for (var step = -LeadIn; step < steps; step++)
        {
            for (var band = 0; band < Bands; band++)
            {
                float source = 0;
                for (var near = 0; near <= 2 * Jitter; near++) source = Math.Max(source, bands[LeadIn + step + near][band]);
                held[band] = Math.Max(source, held[band] * DecayPerStep);
            }
            if (step < 0) continue;
            transform.Read(microphone, step * Hop);
            transform.Levels(level);
            for (var band = 0; band < Bands; band++) mask[band] = level[band] > 0 ? Math.Max(0, level[band] - Margin * _gains[band] * held[band]) / level[band] : 1;
            transform.Add(mask, output, step * Hop);
        }
        return output.AsSpan(Hop, count).ToArray();
    }

    // The spectrum of one frame, with a window whose half overlapping frames add up to the sound again.
    private sealed class Transform
    {
        private static readonly float[] Cosine = [.. Enumerable.Range(0, Length / 2).Select(index => MathF.Cos(2 * MathF.PI * index / Length))];
        private static readonly float[] Sine = [.. Enumerable.Range(0, Length / 2).Select(index => MathF.Sin(2 * MathF.PI * index / Length))];
        private readonly float[] _real = new float[Length], _imaginary = new float[Length];

        internal void Read(float[] samples, int at)
        {
            Array.Clear(_imaginary);
            for (var index = 0; index < Length; index++) _real[index] = at + index < samples.Length ? samples[at + index] * Window[index] : 0;
            Run(_real, _imaginary);
        }

        internal void Levels(float[] levels)
        {
            Array.Clear(levels);
            for (var bin = 0; bin <= Length / 2; bin++) levels[Band(bin)] += _real[bin] * _real[bin] + _imaginary[bin] * _imaginary[bin];
            for (var band = 0; band < levels.Length; band++) levels[band] = MathF.Sqrt(levels[band]);
        }

        // Back into sound with every band made as quiet as the mask says. The spectrum is used up.
        internal void Add(float[] mask, float[] output, int at)
        {
            for (var bin = 0; bin < Length; bin++)
            {
                var quieter = mask[Band(Math.Min(bin, Length - bin))];
                _real[bin] *= quieter;
                // Turned around, so the same transform leads back.
                _imaginary[bin] *= -quieter;
            }
            Run(_real, _imaginary);
            for (var index = 0; index < Length; index++) output[at + index] += _real[index] / Length * Window[index];
        }

        private static int Band(int bin) => Math.Min(Bands - 1, Math.Max(0, bin - 1) / BandWidth);

        private static void Run(float[] real, float[] imaginary)
        {
            for (int index = 1, other = 0; index < Length; index++)
            {
                var bit = Length >> 1;
                for (; (other & bit) != 0; bit >>= 1) other ^= bit;
                other ^= bit;
                if (index >= other) continue;
                (real[index], real[other]) = (real[other], real[index]);
                (imaginary[index], imaginary[other]) = (imaginary[other], imaginary[index]);
            }
            for (var size = 2; size <= Length; size <<= 1)
            {
                int half = size / 2, stride = Length / size;
                for (var start = 0; start < Length; start += size)
                    for (var index = 0; index < half; index++)
                    {
                        float cosine = Cosine[index * stride], sine = -Sine[index * stride];
                        int upper = start + index, lower = upper + half;
                        var a = real[lower] * cosine - imaginary[lower] * sine;
                        var b = real[lower] * sine + imaginary[lower] * cosine;
                        real[lower] = real[upper] - a; imaginary[lower] = imaginary[upper] - b;
                        real[upper] += a; imaginary[upper] += b;
                    }
            }
        }
    }
}
