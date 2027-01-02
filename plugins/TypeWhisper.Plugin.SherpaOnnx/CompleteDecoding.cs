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
    private const int LongestPart = PartSeconds * SampleRate;
    /// <summary>The longest part for a stretch that left no text, and for one that left none again. In even shorter parts
    /// the model hears words in plain noise.</summary>
    private const int LongestAgain = LongestPart / 2, LongestAfterSilence = LongestPart / 4;
    /// <summary>How much earlier the pass begins that has to hear the same words, 400 ms.</summary>
    private const int Shift = SampleRate * 2 / 5;
    /// <summary>Different words that make a sentence. Noise rarely gives that many.</summary>
    private const int SentenceWords = 4;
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
    private const int FramesPerSecond = 50;
    /// <summary>The part of the loud level that speech reaches.</summary>
    private const double LoudShare = .1;
    /// <summary>How much before and after a second its own loud level is taken from, 2 s.</summary>
    private const int AroundFrames = 2 * FramesPerSecond;
    /// <summary>Nothing below this level counts as speech, however quiet the rest is.</summary>
    private const double FaintestSpeech = .0002;

    /// <summary>Text of a decoder pass and the times of its tokens, from the start of the decoded samples.</summary>
    internal readonly record struct Decoded(string Text, IReadOnlyList<VocabularyTokenTiming> Tokens);

    /// <summary>Decodes a recording of any length. <paramref name="join"/> puts two texts that follow each other together.</summary>
    internal static Decoded Transcribe(float[] samples, Func<float[], Decoded> decode, Func<string, string, string> join, CancellationToken ct)
    {
        var speech = Speech(samples);
        var duration = samples.Length / (double)SampleRate;
        var parts = Parts(samples, speech, LongestPart).Select(part => At(part.Offset, part.Count)).ToList();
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
            if (Spoken((int)(begin / FrameSeconds), (int)(before / FrameSeconds)) < MinimumSpeechFrames) return [];
            var offset = Math.Max(0, (int)((begin - .2) * SampleRate));
            var found = Again(offset, Math.Min(samples.Length, (int)((before + .1) * SampleRate)) - offset, Unwritten)
                .Select(heard => Slice(heard, 0, heard.Count)).ToList();
            return found.Any(piece => piece.Text.Any(char.IsLetterOrDigit)) ? found : [];

            // Without what the passes before have written already.
            List<VocabularyTokenTiming> Unwritten(IReadOnlyList<VocabularyTokenTiming> heard)
            {
                var tokens = heard.Where(token => !(token.StartSeconds <= after + .1) && token.StartSeconds < before - .05).ToList();
                // The rest of the word before the gap. Further on, a first token without a word mark is a word of its own, since
                // the graphics card path returns it that way.
                while (tokens.Count > 0 && !StartsWord(tokens[0]) && tokens[0].StartSeconds < after + TokenSeconds * 2) tokens.RemoveAt(0);
                return tokens;
            }
        }

        // Decodes a stretch that left no text. A part that stays silent again is decoded in shorter ones, since the same
        // samples would only give the same silence.
        IEnumerable<IReadOnlyList<VocabularyTokenTiming>> Again(int offset, int count,
            Func<IReadOnlyList<VocabularyTokenTiming>, List<VocabularyTokenTiming>> unwritten)
        {
            foreach (var part in PartsOf(offset, count, LongestAgain))
            {
                if (Certain(part.Offset, part.Count, unwritten) is { } heard) yield return heard;
                else if (part.Count > LongestAfterSilence)
                    foreach (var shorter in PartsOf(part.Offset, part.Count, LongestAfterSilence))
                        if (Certain(shorter.Offset, shorter.Count, unwritten) is { } again) yield return again;
            }
        }

        // What the decoder hears in a part that left no text before, or null when it may have made that up: in knocks, barks
        // or hiss it finds words as well. Those are few for the length of the sound, or others once the part begins earlier.
        IReadOnlyList<VocabularyTokenTiming>? Certain(int offset, int count,
            Func<IReadOnlyList<VocabularyTokenTiming>, List<VocabularyTokenTiming>> unwritten)
        {
            var spoken = Spoken(offset / Frame, (offset + count) / Frame);
            if (spoken < MinimumSpeechFrames) return null;
            var heard = At(offset, count).Tokens;
            // People say two or three words a second. One word more leaves room for a long one. The graphics card path does not
            // mark the first word.
            if ((heard.Where((token, index) => index == 0 || StartsWord(token)).Count() + 1) * FramesPerSecond < spoken) return null;
            // Words written already must not vouch for the new ones.
            heard = unwritten(heard);
            var words = Words(heard);
            var different = words.Distinct().Count();
            // Laughter and barking come out as one word again and again, "ha ha ha", in every pass.
            if (different == 0 || different == 1 && words.Length > 1) return null;
            var others = WordsAround(Shift);
            // The decoder may have stayed silent for speech this time, so a sentence gets one more try.
            if (others.Length == 0 && different >= SentenceWords) others = WordsAround(Shift * 2);
            return InCommon(words, others) * 2 >= words.Length ? heard : null;

            // The words heard when the part begins earlier, or ends later at the beginning of the recording.
            string[] WordsAround(int shift)
            {
                var from = Math.Max(0, offset - shift);
                var to = Math.Min(samples.Length, offset + count + (offset == 0 ? shift : 0));
                return Words(unwritten(At(from, to - from).Tokens));
            }
        }

        IEnumerable<(int Offset, int Count)> PartsOf(int offset, int count, int longest) =>
            Parts(samples.AsSpan(offset, count), speech.AsSpan(Math.Min(speech.Length, offset / Frame)), longest)
                .Select(part => (offset + part.Offset, part.Count));

        // The number of frames with speech.
        int Spoken(int from, int to)
        {
            to = Math.Min(to, speech.Length);
            return from < to ? speech.AsSpan(from, to - from).Count(true) : 0;
        }
    }

    /// <summary>Cuts a recording in the middle of its longest pauses, so that no part is longer than
    /// <see cref="PartSeconds"/>. Without a pause the quietest moment is taken. No part is shorter than a third of that.</summary>
    internal static IReadOnlyList<(int Offset, int Count)> Parts(ReadOnlySpan<float> samples) => Parts(samples, Speech(samples), LongestPart);

    private static List<(int Offset, int Count)> Parts(ReadOnlySpan<float> samples, ReadOnlySpan<bool> speech, int longest)
    {
        var parts = new List<(int, int)>();
        var start = 0;
        while (samples.Length - start > longest)
        {
            int best = 0, cut = 0, run = 0;
            // The last part is not left with a second or two either.
            var latest = Math.Min(start + longest, samples.Length - longest / 3);
            var end = Math.Min(speech.Length, latest / Frame);
            for (var frame = (start + longest / 3) / Frame; frame < end; frame++)
            {
                if (speech[frame]) run = 0;
                else if (++run >= best) { best = run; cut = (frame - run / 2) * Frame; }
            }
            if (best < MinimumPauseFrames) cut = Quietest(samples, latest - longest / 3, latest);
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

    // Speech is what reaches a tenth of the recording's loud level. A quiet stretch is also measured by the seconds around it,
    // as somebody far from the microphone stays below that.
    internal static bool[] Speech(ReadOnlySpan<float> samples)
    {
        var levels = new double[samples.Length / Frame];
        for (var frame = 0; frame < levels.Length; frame++) levels[frame] = Math.Sqrt(Energy(samples.Slice(frame * Frame, Frame)) / Frame);
        if (levels.Length == 0) return [];
        var limit = Math.Max(Ranked(levels, 90) * LoudShare, .002);
        var speech = new bool[levels.Length];
        for (var second = 0; second < levels.Length; second += FramesPerSecond)
        {
            var end = Math.Min(levels.Length, second + FramesPerSecond);
            var around = levels.AsSpan(Math.Max(0, second - AroundFrames)..Math.Min(levels.Length, end + AroundFrames));
            // Steady noise stays near its own quiet level, and speech rises above it.
            var nearby = Math.Max(Math.Max(Ranked(around, 90) * LoudShare, Ranked(around, 10) * 3), FaintestSpeech);
            for (var frame = second; frame < end; frame++) speech[frame] = levels[frame] > Math.Min(nearby, limit);
        }
        return speech;
    }

    // The level that this percentage of the levels stays below.
    private static double Ranked(ReadOnlySpan<double> levels, int percent)
    {
        var sorted = levels.ToArray();
        Array.Sort(sorted);
        return sorted[sorted.Length * percent / 100];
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

    private static string[] Words(IReadOnlyList<VocabularyTokenTiming> tokens) =>
        new string([.. string.Concat(tokens.Select(token => token.Text)).Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

    // How many words two texts have in common, in the same order.
    private static int InCommon(string[] words, string[] others)
    {
        var common = new int[others.Length + 1];
        foreach (var word in words)
        {
            var diagonal = 0;
            for (var at = 1; at <= others.Length; at++)
            {
                var above = common[at];
                common[at] = word == others[at - 1] ? diagonal + 1 : Math.Max(above, common[at - 1]);
                diagonal = above;
            }
        }
        return common[^1];
    }

    private static Decoded Slice(IReadOnlyList<VocabularyTokenTiming> tokens, int from, int to)
    {
        var slice = tokens.Skip(from).Take(to - from).ToArray();
        return new(string.Concat(slice.Select(token => token.Text.Replace('▁', ' '))).Trim(), slice);
    }
}
