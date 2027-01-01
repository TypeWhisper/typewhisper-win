using System.Buffers.Binary;

namespace TypeWhisper.Plugin.Qwen3Local;

internal static class QwenAudio
{
    internal const int SampleRate = 16000;
    internal const int ChunkSamples = 10 * SampleRate;

    internal static float[] DecodeWav(byte[] wav)
    {
        var data = wav.AsSpan();
        if (data.Length < 12 || !data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new ArgumentException("Expected a PCM16 mono 16 kHz WAV file.", nameof(wav));
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        if (riffSize < 4 || (long)riffSize + 8 != data.Length) throw new ArgumentException("Invalid WAV length.", nameof(wav));
        var formatFound = false;
        float[]? samples = null;
        var position = 12;
        while (position < data.Length)
        {
            if (data.Length - position < 8) throw new ArgumentException("Truncated WAV chunk.", nameof(wav));
            var id = data.Slice(position, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(position + 4, 4));
            if (size > data.Length - position - 8) throw new ArgumentException("Truncated WAV chunk.", nameof(wav));
            var chunk = data.Slice(position + 8, (int)size);
            if (id.SequenceEqual("fmt "u8))
            {
                if (formatFound || size < 16 || BinaryPrimitives.ReadUInt16LittleEndian(chunk) != 1 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk[2..]) != 1 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]) != SampleRate ||
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk[12..]) != 2 ||
                    BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) != 16)
                    throw new ArgumentException("Expected PCM16 mono audio sampled at 16 kHz.", nameof(wav));
                formatFound = true;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (samples is not null || size % 2 != 0) throw new ArgumentException("Invalid WAV sample data.", nameof(wav));
                samples = new float[size / 2];
                for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(chunk[(2 * i)..]) / 32768f;
            }
            position = checked(position + 8 + (int)size + (int)(size % 2));
        }
        if (!formatFound || samples is null || position != data.Length) throw new ArgumentException("Missing or invalid WAV chunks.", nameof(wav));
        return samples;
    }

    // The 1.7B export drops whole windows of quiet speech that it decodes correctly at the recorder's level.
    // Dictation arrives already raised to this peak; files and API audio are raised the same way here.
    internal const float NormalizationTarget = 0.707f;

    internal static float NormalizationGain(ReadOnlySpan<float> samples)
    {
        var peak = 0f;
        foreach (var sample in samples) peak = MathF.Max(peak, MathF.Abs(sample));
        // Same rule as the recorder: near-silence stays untouched and loud audio is never attenuated.
        return peak < 0.01f || peak >= NormalizationTarget ? 1 : NormalizationTarget / peak;
    }

    // The models invent words for a window that is very short or holds no speech ("Mm-hmm.", "ja.").
    // A rest below this length therefore stays with the window before it, which then lasts just under 11 seconds.
    internal const int MinimumRestSamples = SampleRate;

    internal static int ChunkLength(ReadOnlySpan<float> remaining)
    {
        if (remaining.Length <= ChunkSamples) return remaining.Length;
        var cut = PauseNearEnd(remaining);
        return remaining.Length - cut < MinimumRestSamples ? remaining.Length : cut;
    }

    private static int PauseNearEnd(ReadOnlySpan<float> remaining)
    {
        // Prefer a pause in the final three seconds of each bounded decoding window.
        const int window = Frame;
        var best = ChunkSamples;
        var minimum = double.MaxValue;
        for (var start = ChunkSamples - 3 * SampleRate; start + window <= ChunkSamples; start += window)
        {
            double energy = 0;
            foreach (var sample in remaining.Slice(start, window)) energy += sample * sample;
            if (energy <= minimum) { minimum = energy; best = start + window / 2; }
        }
        return best;
    }

    private const int Frame = SampleRate / 50;
    private const int MinimumSpeechFrames = 10;

    /// <summary>Marks the 20 ms frames that are louder than a tenth of the recording's loud level (90th percentile).</summary>
    // Relative only: a fixed lower limit would discard whole dictations from a quiet microphone.
    internal static bool[] SpeechFrames(ReadOnlySpan<float> samples)
    {
        var levels = new double[samples.Length / Frame];
        for (var frame = 0; frame < levels.Length; frame++)
        {
            double energy = 0;
            foreach (var sample in samples.Slice(frame * Frame, Frame)) energy += (double)sample * sample;
            levels[frame] = Math.Sqrt(energy / Frame);
        }
        if (levels.Length == 0) return [];
        var limit = levels.Order().ElementAt((int)(levels.Length * .9)) * .1;
        return Array.ConvertAll(levels, level => level > limit);
    }

    /// <summary>Whether a window contains at least 0.2 seconds of speech, counting only frames that lie fully inside it.</summary>
    internal static bool HasSpeech(ReadOnlySpan<bool> speechFrames, int offset, int length)
    {
        var first = (offset + Frame - 1) / Frame;
        var end = Math.Min(speechFrames.Length, (offset + length) / Frame);
        return first < end && speechFrames[first..end].Count(true) >= MinimumSpeechFrames;
    }
}
