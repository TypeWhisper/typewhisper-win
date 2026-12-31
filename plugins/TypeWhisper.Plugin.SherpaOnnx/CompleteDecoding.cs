using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.SherpaOnnx;

/// <summary>
/// Keeps Parakeet from leaving speech out of a recording. After a pause or a change of speaker or language its decoder can
/// stay silent for whole sentences, the more so the longer one pass is. Recordings are therefore cut in their pauses into
/// parts of at most <see cref="PartSeconds"/>, and a stretch where somebody speaks and no text came out is decoded again
/// on its own.
/// </summary>
internal static class CompleteDecoding
{
    internal const int PartSeconds = 30;
    private const int SampleRate = SherpaOnnxPlugin.SampleRate;
    private const int Frame = SampleRate / 50;
    private const double FrameSeconds = 1.0 / 50;
    /// <summary>Time between the starts of two tokens from which speech may be missing between them.</summary>
    private const double GapSeconds = 1.5;
    /// <summary>What the token before a gap may still take up.</summary>
    private const double TokenSeconds = .3;
    /// <summary>Frames with speech in a gap that make it worth another pass, half a second.</summary>
    private const int MinimumSpeechFrames = 25;
    /// <summary>Quiet frames that count as a pause, 200 ms.</summary>
    private const int MinimumPauseFrames = 10;

    /// <summary>Text of a decoder pass and the times of its tokens, from the start of the decoded samples.</summary>
    internal readonly record struct Decoded(string Text, IReadOnlyList<VocabularyTokenTiming> Tokens);

    /// <summary>Decodes a recording of any length. <paramref name="join"/> puts two texts that follow each other together.</summary>
    internal static Decoded Transcribe(float[] samples, Func<float[], Decoded> decode, Func<string, string, string> join, CancellationToken ct)
    {
        var speech = Speech(samples);
        var duration = samples.Length / (double)SampleRate;
        var parts = Parts(samples, speech).Select(part => At(part.Offset, part.Count)).ToList();
        // Without times for every text there is no telling where one is missing.
        if (parts.Any(part => part.Tokens.Count == 0 && part.Text.Length > 0))
            return new(parts.Aggregate(string.Empty, (text, part) => Join(text, part.Text)), []);

        var pieces = new List<Decoded>();
        double? last = null;
        foreach (var part in parts)
        {
            var written = 0;
            for (var next = 0; next < part.Tokens.Count; next++)
            {
                var start = part.Tokens[next].StartSeconds;
                if (Missing(last, start) is { Count: > 0 } missing)
                {
                    if (next > written) pieces.Add(Slice(part.Tokens, written, next));
                    pieces.AddRange(missing);
                    written = next;
                }
                last = start;
            }
            pieces.Add(written == 0 ? part : Slice(part.Tokens, written, part.Tokens.Count));
        }
        pieces.AddRange(Missing(last, duration));
        var transcript = string.Empty;
        var kept = new List<VocabularyTokenTiming>();
        foreach (var piece in pieces)
        {
            var joined = Join(transcript, piece.Text);
            // A piece that starts with punctuation replaces the one before it, and the tokens have to follow the text:
            // dictionary boosting looks up each of them there and skips the recording when one is missing.
            if (joined.Length < transcript.Length + piece.Text.Length) RemoveLastPunctuation(kept);
            kept.AddRange(piece.Tokens);
            transcript = joined;
        }
        return new(transcript, kept);

        string Join(string text, string next) => text.Length == 0 ? next : join(text, next);

        Decoded At(int offset, int count)
        {
            ct.ThrowIfCancellationRequested();
            var decoded = decode(count == samples.Length ? samples : samples[offset..(offset + count)]);
            var seconds = offset / (double)SampleRate;
            return decoded with
            {
                Tokens = [.. decoded.Tokens.Select(token => token with
                    { StartSeconds = token.StartSeconds + seconds, EndSeconds = Math.Min(token.EndSeconds + seconds, duration) })]
            };
        }

        // The words spoken between two tokens that left no text, one piece for each part of the gap. Without a token before,
        // from the beginning.
        IReadOnlyList<Decoded> Missing(double? after, double before)
        {
            if (before - (after ?? 0) <= GapSeconds) return [];
            var begin = after + TokenSeconds ?? 0;
            var end = Math.Min(speech.Length, (int)(before / FrameSeconds));
            var spoken = 0;
            for (var frame = (int)(begin / FrameSeconds); frame < end; frame++) if (speech[frame]) spoken++;
            if (spoken < MinimumSpeechFrames) return [];
            var offset = Math.Max(0, (int)((begin - .2) * SampleRate));
            var gap = samples.AsSpan(offset, Math.Min(samples.Length, (int)((before + .1) * SampleRate)) - offset);
            var found = new List<Decoded>();
            foreach (var part in Parts(gap, speech.AsSpan(Math.Min(speech.Length, offset / Frame))))
            {
                var tokens = At(offset + part.Offset, part.Count).Tokens.Where(token => !(token.StartSeconds <= after + .1) && token.StartSeconds < before - .05).ToList();
                // The rest of the word before the gap has been written already. Further on, a first token without a word mark is
                // a word of its own, since the graphics card path returns it that way.
                while (found.Count == 0 && tokens.Count > 0 && !StartsWord(tokens[0]) && tokens[0].StartSeconds < after + TokenSeconds * 2) tokens.RemoveAt(0);
                if (tokens.Count > 0) found.Add(Slice(tokens, 0, tokens.Count));
            }
            return found.Any(piece => piece.Text.Any(char.IsLetterOrDigit)) ? found : [];
        }
    }

    /// <summary>Cuts a recording in the middle of its longest pauses, so that no part is longer than
    /// <see cref="PartSeconds"/>. Without a pause the quietest moment is taken.</summary>
    internal static IReadOnlyList<(int Offset, int Count)> Parts(ReadOnlySpan<float> samples) => Parts(samples, Speech(samples));

    private static List<(int Offset, int Count)> Parts(ReadOnlySpan<float> samples, ReadOnlySpan<bool> speech)
    {
        const int longest = PartSeconds * SampleRate;
        var parts = new List<(int, int)>();
        var start = 0;
        while (samples.Length - start > longest)
        {
            int best = 0, cut = 0, run = 0;
            var end = Math.Min(speech.Length, (start + longest) / Frame);
            for (var frame = (start + longest / 3) / Frame; frame < end; frame++)
            {
                if (speech[frame]) run = 0;
                else if (++run >= best) { best = run; cut = (frame - run / 2) * Frame; }
            }
            if (best < MinimumPauseFrames) cut = Quietest(samples, start + longest * 2 / 3, start + longest);
            parts.Add((start, cut - start));
            start = cut;
        }
        parts.Add((start, samples.Length - start));
        return parts;
    }

    private static int Quietest(ReadOnlySpan<float> samples, int from, int to)
    {
        const int window = Frame * 5;
        var quietest = double.MaxValue;
        var cut = to;
        for (var at = from; at + window <= to; at += Frame)
        {
            var energy = Energy(samples.Slice(at, window));
            if (energy < quietest) { quietest = energy; cut = at + window / 2; }
        }
        return cut;
    }

    // Speech is what reaches a tenth of the recording's loud level.
    private static bool[] Speech(ReadOnlySpan<float> samples)
    {
        var levels = new double[samples.Length / Frame];
        for (var frame = 0; frame < levels.Length; frame++) levels[frame] = Math.Sqrt(Energy(samples.Slice(frame * Frame, Frame)) / Frame);
        if (levels.Length == 0) return [];
        var sorted = levels.Order().ToArray();
        var limit = Math.Max(sorted[(int)(sorted.Length * .9)] * .1, .002);
        return Array.ConvertAll(levels, level => level > limit);
    }

    private static double Energy(ReadOnlySpan<float> samples)
    {
        var energy = 0d;
        foreach (var sample in samples) energy += sample * sample;
        return energy;
    }

    private static void RemoveLastPunctuation(List<VocabularyTokenTiming> tokens)
    {
        while (tokens.Count > 0)
        {
            var token = tokens[^1];
            var length = token.Text.Length;
            while (length > 0 && char.IsPunctuation(token.Text[length - 1])) length--;
            if (token.Text.AsSpan(0, length).Trim(" ▁").Length > 0)
            {
                tokens[^1] = token with { Text = token.Text[..length] };
                return;
            }
            tokens.RemoveAt(tokens.Count - 1);
        }
    }

    private static bool StartsWord(VocabularyTokenTiming token) => token.Text.Length > 0 && token.Text[0] is ' ' or '▁';

    private static Decoded Slice(IReadOnlyList<VocabularyTokenTiming> tokens, int from, int to)
    {
        var slice = tokens.Skip(from).Take(to - from).ToArray();
        return new(string.Concat(slice.Select(token => token.Text.Replace('▁', ' '))).Trim(), slice);
    }
}
