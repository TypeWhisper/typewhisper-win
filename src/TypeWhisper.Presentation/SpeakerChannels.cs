using System.Buffers.Binary;
using System.Text.Json;

namespace TypeWhisper.Presentation;

/// <summary>A stretch of time in a recording, in seconds.</summary>
public readonly record struct SpeechRange(double Start, double End)
{
    internal double Length => End - Start;
    internal double SharedWith(double start, double end) => Math.Max(0, Math.Min(End, end) - Math.Max(Start, start));
}

/// <summary>A stretch that one speaker speaks in, as the detection labels the speaker.</summary>
public readonly record struct SpeakerStretch(string Speaker, double Start, double End)
{
    /// <summary>How sure the detection is, or null when it does not say or the microphone tells who speaks.</summary>
    public double? Confidence { get; init; }
}

/// <summary>Where the microphone carried the user's own speech, and where the sound of the computer carried the others'.</summary>
public sealed record ChannelSpeech(IReadOnlyList<SpeechRange> Own, IReadOnlyList<SpeechRange> Others)
{
    internal static ReadOnlySpan<byte> ChunkId => "twsp"u8;
    // Five hours of short sentences on both sources need less than half of it.
    private const int MaximumBytes = 4 * 1024 * 1024;

    /// <summary>The part of the WAV file that keeps it, with its head and an even length. Empty without own speech.</summary>
    internal byte[] ToChunk()
    {
        if (Own.Count == 0) return [];
        var json = JsonSerializer.SerializeToUtf8Bytes(new Stored(Numbers(Own), Numbers(Others)));
        if (json.Length > MaximumBytes) return [];
        var chunk = new byte[8 + json.Length + (json.Length & 1)];
        ChunkId.CopyTo(chunk);
        BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4), json.Length);
        json.CopyTo(chunk, 8);
        return chunk;
    }

    /// <summary>Reads the part without its head. Null when it is damaged.</summary>
    internal static ChannelSpeech? Read(Stream wave, uint length)
    {
        if (length is 0 or > MaximumBytes) return null;
        var json = new byte[length];
        if (wave.ReadAtLeast(json, json.Length, false) < json.Length) return null;
        try
        {
            return JsonSerializer.Deserialize<Stored>(json) is { Own: { } own, Others: { } others } ? new(Ranges(own), Ranges(others)) : null;
        }
        catch (JsonException) { return null; }
    }

    // Start and end one after the other, in hundredths of a second.
    private sealed record Stored(int[] Own, int[] Others);
    private static int[] Numbers(IReadOnlyList<SpeechRange> ranges) =>
        [.. ranges.SelectMany(range => new[] { (int)Math.Round(range.Start * 100), (int)Math.Round(range.End * 100) })];
    private static SpeechRange[] Ranges(int[] numbers) =>
        [.. numbers.Chunk(2).Where(pair => pair.Length == 2 && pair[0] >= 0 && pair[1] > pair[0]).Select(pair => new SpeechRange(pair[0] / 100d, pair[1] / 100d))];
}

/// <summary>
/// Uses the two sources of a recording to tell the user's own speech from everyone else's in a call, by the rules of the
/// macOS app (<c>SpeakerChannelAttribution</c>).
/// </summary>
/// <remarks>
/// The microphone carries the user, the sound of the computer the other participants. Where the microphone is active, the
/// speech belongs to the user, whatever the detection heard in the mixed recording. This removes the most common mistake in
/// recorded calls: the user's voice split in two or joined with somebody else's.
/// </remarks>
public static class SpeakerChannels
{
    /// <summary>The label of the user's own speech.</summary>
    public const string OwnSpeaker = "typewhisper.own-microphone";

    internal const double FrameDuration = 0.03;
    // A microphone below this is noise, whatever the levels of the recording are.
    private const float MinimumLevel = 0.003f;
    // Shorter pauses stay inside one stretch.
    private const double MaximumPause = 0.4, MinimumDuration = 0.3, Padding = 0.1;
    // The longest delay searched between a sound of the computer and its echo on the microphone. The sources do not start at
    // the same moment, and the output device and the room add their own delay.
    private const double MaximumEchoDelay = 2;
    // Own speech is at least this much louder than the echo that is expected on the microphone.
    private const float EchoMargin = 2.5f;
    // The share of the echo left after each frame once the computer is silent, for the room (about 3 dB a frame).
    private const float EchoDecay = 0.7f;
    // Below this the microphone does not follow the computer at any delay.
    private const double MinimumEchoCorrelation = 0.05;
    // How much earlier than the microphone the computer may carry the user's voice: an app that plays into a virtual
    // microphone is recorded on the way there.
    private const double MaximumEchoLead = 0.3;
    // Own speech under the others' for less than this is a listener's "yes" under somebody else's sentence.
    private const double MaximumBackchannel = 1.5;
    // The share of the computer's sound that has to be heard as other speakers for it to count as speech.
    private const double MinimumHeardShare = 0.85;
    // The share of an overlap in which the computer has to sound when it carries more than speech.
    private const double MinimumSystemShare = 0.5;
    // From this share of own speech on, what lies under it is music rather than the others.
    private const double MaximumOwnSpeechUnderOthers = 0.5;
    // What is left of a turn around own speech counts from this length.
    private const double MinimumRemainder = 0.2;

    /// <summary>
    /// The stretches in which the microphone carries the user's own speech, and those in which the computer carries the others'.
    /// </summary>
    /// <remarks>
    /// A frame is own speech when the microphone is clearly above its noise and clearly above the echo that the computer
    /// leaves on it. Calls on loudspeakers reach the microphone as loud as the user and a moment later, so the echo is
    /// measured from the recording itself: its delay, and how loud it comes back. The microphone also has to be at least as
    /// present as the computer, relative to how loud each of them is. The same rules with the sources swapped tell where the
    /// others talk. Without own speech there is nothing to tell apart, and both are empty.
    /// </remarks>
    /// <param name="microphone">The levels of the microphone, see <see cref="Levels"/>.</param>
    /// <param name="system">The levels of the sound of the computer.</param>
    /// <param name="duration">The length of the recording in seconds.</param>
    /// <param name="speechOnly">Keeps the stretches of the microphone that hold speech at all. By level alone, typing or a
    /// chair would count as the user talking and take those moments from the others.</param>
    internal static ChannelSpeech Speech(float[] microphone, float[] system, double duration,
        Func<IReadOnlyList<SpeechRange>, IReadOnlyList<SpeechRange>>? speechOnly = null)
    {
        var own = Ranges(microphone, system, duration, speechOnly: speechOnly);
        if (own.Length == 0) return new([], []);
        // The user's voice that comes back on the sound of the computer, as the echo of the other end, is not the others.
        // Only own speech can come back that way: the voice that the loudspeakers leave on the microphone lines up with the
        // computer too, and as the source of an echo it would hide the others.
        return new(own, Ranges(system, microphone, duration, -MaximumEchoLead, own));
    }

    /// <summary>How loud each frame of 30 ms is.</summary>
    internal static float[] Levels(ReadOnlySpan<float> samples)
    {
        const int length = (int)(FrameDuration * RecorderSpool.SampleRate);
        var levels = new float[samples.Length / length];
        for (var frame = 0; frame < levels.Length; frame++)
        {
            float sum = 0;
            foreach (var sample in samples.Slice(frame * length, length)) sum += sample * sample;
            levels[frame] = MathF.Sqrt(sum / length);
        }
        return levels;
    }

    private static SpeechRange[] Ranges(float[] microphone, float[] system, double duration, double earliestEcho = 0,
        IReadOnlyList<SpeechRange>? echoSource = null, Func<IReadOnlyList<SpeechRange>, IReadOnlyList<SpeechRange>>? speechOnly = null)
    {
        if (microphone.Length == 0) return [];
        // Only for the user: a few sounds of the computer do not make a call out of people around one microphone.
        var reference = echoSource is null ? SpeechReference(microphone) : Percentile(microphone, 0.95);
        var threshold = ActivityThreshold(microphone, reference);
        if (reference <= threshold) return [];
        var echo = Echo(microphone, echoSource is null ? system : Silenced(system, echoSource), earliestEcho) is { Kind: EchoKind.Measured } measured ? measured : null;
        var systemReference = Math.Max(Percentile(system, 0.95), MinimumLevel);

        SpeechRange[] Find(float[] candidates)
        {
            var ranges = new List<SpeechRange>();
            for (var index = 0; index < candidates.Length; index++)
            {
                var level = candidates[index];
                if (level <= threshold) continue;
                var systemLevel = index < system.Length ? system[index] : 0;
                if (level / reference < 0.8f * systemLevel / systemReference || echo is not null && level < EchoMargin * echo.Source[index] * echo.Gain) continue;
                var start = index * FrameDuration;
                if (ranges.Count > 0 && start - ranges[^1].End <= MaximumPause) ranges[^1] = ranges[^1] with { End = start + FrameDuration };
                else ranges.Add(new(start, start + FrameDuration));
            }
            return [.. ranges.Where(range => range.Length >= MinimumDuration).Select(range => new SpeechRange(Math.Max(0, range.Start - Padding), Math.Min(duration, range.End + Padding)))];
        }

        var found = Find(microphone);
        // The noise and the echo come from all frames, sound or not.
        return speechOnly is null || found.Length == 0 ? found : Find(Silenced(microphone, speechOnly(found)));
    }

    // Echo ---------------------------------------------------------------------------------------------------------

    internal enum EchoKind
    {
        Measured,
        // The microphone does not follow the computer at any delay.
        Absent,
        // The computer's sound does not vary, or there is too little of it.
        Unmeasurable
    }

    /// <summary>What a recording tells about the echo: the level of the computer held over its delay and the room, how loud it
    /// comes back, the level from which the computer counts as sound, and the delay in frames.</summary>
    internal sealed record EchoMeasurement(EchoKind Kind, float[] Source, float Gain, float SystemThreshold, int Delay);

    /// <summary>The delay of the echo in frames when the microphone picks up enough of the computer to take it out, or null.</summary>
    internal static int? AudibleEchoDelay(float[] microphone, float[] system)
    {
        // On headphones the search measured 0.01 at most, with loudspeakers 0.1 and more.
        const float minimumGain = 0.03f;
        if (Echo(microphone, system, 0) is not { Kind: EchoKind.Measured } echo) return null;
        // Against the level at the delay itself. The held one overstates a sound that changes quickly.
        var pairs = new List<(float Microphone, float System)>();
        for (var index = Math.Max(0, echo.Delay); index < microphone.Length && index - echo.Delay < system.Length; index++)
            if (system[index - echo.Delay] > echo.SystemThreshold) pairs.Add((microphone[index], system[index - echo.Delay]));
        if (pairs.Count * FrameDuration < 1) return null;
        var loudest = pairs.OrderByDescending(pair => pair.System).Take(Math.Max(1, pairs.Count / 4)).Select(pair => pair.Microphone / pair.System).ToArray();
        return Percentile(loudest, 0.25) >= minimumGain ? echo.Delay : null;
    }

    private static EchoMeasurement Echo(float[] microphone, float[] system, double earliest)
    {
        var (kind, delay) = EchoDelay(microphone, system, earliest);
        if (kind != EchoKind.Measured) return new(kind, [], 0, 0, 0);
        var source = new float[microphone.Length];
        float held = 0;
        for (var index = 0; index < source.Length; index++)
        {
            float level = 0;
            for (var at = index - delay - 1; at <= index - delay + 1; at++) if (at >= 0 && at < system.Length) level = Math.Max(level, system[at]);
            source[index] = held = Math.Max(level, held * EchoDecay);
        }
        var threshold = ActivityThreshold(system);
        var loudest = Enumerable.Range(0, source.Length).Where(index => source[index] > threshold).OrderByDescending(index => source[index]).ToArray();
        // Under a second of sound says nothing about the echo.
        if (loudest.Length * FrameDuration < 1) return new(EchoKind.Unmeasurable, [], 0, 0, 0);
        // The echo is there whenever the computer is loud, the user's voice only now and then.
        var ratios = loudest.Take(Math.Max(1, loudest.Length / 4)).Select(index => microphone[index] / source[index]).ToArray();
        return new(EchoKind.Measured, source, Percentile(ratios, 0.25), threshold, delay);
    }

    // The shift at which the loudness of both sources is most alike. Only frames in which the computer sounds count: over a
    // whole conversation the sources take turns, and the search would settle on any delay.
    private static (EchoKind Kind, int Delay) EchoDelay(float[] microphone, float[] system, double earliest)
    {
        static double Loudness(float level) => Math.Log(Math.Max(level, MinimumLevel));
        var x = Array.ConvertAll(microphone, Loudness);
        var y = Array.ConvertAll(system, Loudness);
        var active = Enumerable.Range(0, system.Length).Where(index => system[index] > MinimumLevel).ToArray();
        (int Delay, double Correlation)? best = null;
        var varies = false;
        var last = (int)Math.Round(MaximumEchoDelay / FrameDuration);
        for (var delay = (int)Math.Round(earliest / FrameDuration); delay <= last; delay++)
        {
            double n = 0, sumX = 0, sumY = 0, sumXX = 0, sumYY = 0, sumXY = 0;
            foreach (var index in active)
            {
                var at = index + delay;
                if (at < 0) continue;
                if (at >= x.Length) break;
                double a = x[at], b = y[index];
                n++; sumX += a; sumY += b; sumXX += a * a; sumYY += b * b; sumXY += a * b;
            }
            if (n <= 1) continue;
            double meanX = sumX / n, meanY = sumY / n, varianceX = sumXX / n - meanX * meanX, varianceY = sumYY / n - meanY * meanY;
            if (varianceY <= 1e-9) continue;
            varies = true;
            // A steady microphone follows nothing.
            if (varianceX <= 1e-9) continue;
            var correlation = (sumXY / n - meanX * meanY) / Math.Sqrt(varianceX * varianceY);
            if (correlation > (best?.Correlation ?? MinimumEchoCorrelation)) best = (delay, correlation);
        }
        return best is { } found ? (EchoKind.Measured, found.Delay) : (varies ? EchoKind.Absent : EchoKind.Unmeasurable, 0);
    }

    // Speakers -----------------------------------------------------------------------------------------------------

    /// <summary>The detected turns with the user's own speech from the microphone, or as they are when it does not tell who
    /// speaks: without anybody on the computer, several speakers sit around the same microphone.</summary>
    public static IReadOnlyList<SpeakerStretch> Attribute(IReadOnlyList<SpeakerStretch> turns, ChannelSpeech? speech)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (speech is null || speech.Own.Count == 0) return turns;
        // Shorter ones are not taken for speakers either.
        const double speaker = 3;
        return speech.Others.Count == 0 && turns.GroupBy(turn => turn.Speaker, StringComparer.Ordinal).Count(group => group.Sum(turn => turn.End - turn.Start) >= speaker) > 1
            ? turns : Combine(turns, speech);
    }

    /// <summary>The turns with their speakers called S1, S2 and so on in the order they first talk, and whether each is the
    /// user's own from the microphone.</summary>
    public static IReadOnlyList<(SpeakerStretch Turn, bool Own)> Numbered(IReadOnlyList<SpeakerStretch> turns)
    {
        ArgumentNullException.ThrowIfNull(turns);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        return [.. turns.Select(turn =>
        {
            if (!names.TryGetValue(turn.Speaker, out var name)) names.Add(turn.Speaker, name = "S" + (names.Count + 1));
            return (turn with { Speaker = name }, turn.Speaker == OwnSpeaker);
        })];
    }

    /// <summary>The detected turns with the user's own speech cut out of them and added as turns of <see cref="OwnSpeaker"/>.</summary>
    /// <remarks>A speaker who mostly talks where the microphone carries the user is the user too. What the microphone missed of
    /// them, such as soft words, goes to the user as well, so they do not show up a second time.</remarks>
    internal static IReadOnlyList<SpeakerStretch> Combine(IReadOnlyList<SpeakerStretch> turns, ChannelSpeech speech)
    {
        var own = WithoutBackchannels([.. speech.Own.OrderBy(range => range.Start)], speech.Others, turns);
        if (own.Count == 0) return turns;
        var ownLabels = MostlyOnMicrophone(turns, own);
        var combined = own.Select(range => new SpeakerStretch(OwnSpeaker, range.Start, range.End)).ToList();
        foreach (var turn in turns)
        {
            var label = ownLabels.Contains(turn.Speaker) ? OwnSpeaker : turn.Speaker;
            var start = turn.Start;
            foreach (var range in own)
            {
                if (range.End <= start || range.Start >= turn.End) continue;
                if (range.Start - start >= MinimumRemainder) combined.Add(turn with { Speaker = label, Start = start, End = range.Start });
                start = Math.Max(start, range.End);
            }
            // Only what is left after cutting can be too short to count, not a brief reply that nothing was cut from.
            if (start == turn.Start || turn.End - start >= MinimumRemainder) combined.Add(turn with { Speaker = label, Start = start });
        }
        return [.. combined.OrderBy(turn => turn.Start).ThenBy(turn => turn.End)];
    }

    /// <summary>Own speech without the short stretches where the others talk as well.</summary>
    /// <remarks>
    /// Listeners say "yes" while somebody else talks. The engine usually writes the sentence that goes on and leaves the reply
    /// out, so the stretch holds the other person's words. Longer overlaps, where both really talk, stay own speech. Where the
    /// others talk comes from the computer when the detection hears other speakers in nearly all of its sound. Otherwise it also
    /// carries music, which would take the user's short sentences away; then the detection has to hear another speaker as well.
    /// </remarks>
    internal static IReadOnlyList<SpeechRange> WithoutBackchannels(IReadOnlyList<SpeechRange> own, IReadOnlyList<SpeechRange> others, IReadOnlyList<SpeakerStretch> turns)
    {
        if (own.Count == 0 || others.Count == 0) return own;
        var ownLabels = UserLabels(turns, own, others);
        var otherTurns = Merged(turns.Where(turn => !ownLabels.Contains(turn.Speaker) && turn.End > turn.Start).Select(turn => new SpeechRange(turn.Start, turn.End)));
        var length = others.Sum(range => range.Length);
        if (length > 0 && others.Sum(range => Covered(range, otherTurns)) >= MinimumHeardShare * length) return CuttingShortOverlaps(own, others, _ => true);
        return CuttingShortOverlaps(own, otherTurns, overlap => Covered(overlap, others) >= MinimumSystemShare * overlap.Length);
    }

    // A reply under another speaker's short turn can cover most of it, and that speaker would then count as the user. So a
    // speaker counts by own speech beyond its short overlaps. When nobody counts that way and the others lie under most of own
    // speech, as music does, the one with the most own speech counts.
    private static HashSet<string> UserLabels(IReadOnlyList<SpeakerStretch> turns, IReadOnlyList<SpeechRange> own, IReadOnlyList<SpeechRange> others)
    {
        var labels = MostlyOnMicrophone(turns, CuttingShortOverlaps(own, others, _ => true));
        if (labels.Count > 0 || !OthersLieUnderMost(own, others)) return labels;
        var (spoken, onMicrophone) = MicrophoneTimes(turns, own);
        var mostly = onMicrophone.Where(pair => pair.Value >= spoken[pair.Key] / 2).ToArray();
        return mostly.Length == 0 ? [] : [mostly.MaxBy(pair => pair.Value).Key];
    }

    private static bool OthersLieUnderMost(IReadOnlyList<SpeechRange> own, IReadOnlyList<SpeechRange> others)
    {
        var merged = Merged(others);
        var length = own.Sum(range => range.Length);
        return merged.Count > 0 && length > 0 && own.Sum(range => Covered(range, merged)) >= MaximumOwnSpeechUnderOthers * length;
    }

    private static List<SpeechRange> CuttingShortOverlaps(IReadOnlyList<SpeechRange> own, IEnumerable<SpeechRange> ranges, Func<SpeechRange, bool> cuts)
    {
        var sorted = ranges.OrderBy(range => range.Start).ToArray();
        var result = new List<SpeechRange>();
        foreach (var range in own)
        {
            var start = range.Start;
            foreach (var other in sorted)
            {
                if (other.End <= range.Start || other.Start >= range.End) continue;
                var overlap = new SpeechRange(Math.Max(range.Start, other.Start), Math.Min(range.End, other.End));
                if (overlap.Length >= MaximumBackchannel || !cuts(overlap)) continue;
                if (overlap.Start - start >= MinimumDuration) result.Add(new(start, overlap.Start));
                start = Math.Max(start, overlap.End);
            }
            if (range.End - start >= MinimumDuration) result.Add(new(start, range.End));
        }
        return result;
    }

    private static double Covered(SpeechRange range, IEnumerable<SpeechRange> by) => by.Sum(other => other.SharedWith(range.Start, range.End));

    private static List<SpeechRange> Merged(IEnumerable<SpeechRange> ranges)
    {
        var result = new List<SpeechRange>();
        foreach (var range in ranges.OrderBy(range => range.Start))
        {
            if (result.Count > 0 && range.Start <= result[^1].End) result[^1] = result[^1] with { End = Math.Max(result[^1].End, range.End) };
            else result.Add(range);
        }
        return result;
    }

    // Speakers with at least half of their speech inside own speech.
    private static HashSet<string> MostlyOnMicrophone(IReadOnlyList<SpeakerStretch> turns, IReadOnlyList<SpeechRange> own)
    {
        var (spoken, onMicrophone) = MicrophoneTimes(turns, own);
        return [.. onMicrophone.Where(pair => pair.Value >= spoken[pair.Key] / 2).Select(pair => pair.Key)];
    }

    private static (Dictionary<string, double> Spoken, Dictionary<string, double> OnMicrophone) MicrophoneTimes(IReadOnlyList<SpeakerStretch> turns, IReadOnlyList<SpeechRange> own)
    {
        var spoken = new Dictionary<string, double>(StringComparer.Ordinal);
        var onMicrophone = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var turn in turns)
        {
            spoken[turn.Speaker] = spoken.GetValueOrDefault(turn.Speaker) + Math.Max(0, turn.End - turn.Start);
            var shared = own.Sum(range => range.SharedWith(turn.Start, turn.End));
            if (shared > 0) onMicrophone[turn.Speaker] = onMicrophone.GetValueOrDefault(turn.Speaker) + shared;
        }
        return (spoken, onMicrophone);
    }

    // Levels -------------------------------------------------------------------------------------------------------

    // The levels with every frame outside the ranges silent.
    private static float[] Silenced(float[] levels, IReadOnlyList<SpeechRange> ranges)
    {
        var sorted = ranges.OrderBy(range => range.Start).ToArray();
        var result = new float[levels.Length];
        var next = 0;
        for (var index = 0; index < levels.Length; index++)
        {
            var time = (index + 0.5) * FrameDuration;
            while (next < sorted.Length && sorted[next].End < time) next++;
            if (next < sorted.Length && time >= sorted[next].Start) result[index] = levels[index];
        }
        return result;
    }

    // From here on a frame counts as sound, relative to the noise and the loudness of its own source.
    private static float ActivityThreshold(float[] levels) => ActivityThreshold(levels, Percentile(levels, 0.95));

    private static float ActivityThreshold(float[] levels, float reference) => Math.Max(MinimumLevel, Math.Max(Percentile(levels, 0.10) * 3, reference * 0.12f));

    /// <summary>How loud the user talks. Somebody who mostly listens is heard in less than a twentieth of a recording; then only
    /// the frames that stand out from the noise count.</summary>
    internal static float SpeechReference(float[] levels)
    {
        var reference = Percentile(levels, 0.95);
        if (reference > ActivityThreshold(levels, reference)) return reference;
        var noise = ActivityThreshold(levels, 0);
        var active = levels.Where(level => level > noise).ToArray();
        return active.Length * FrameDuration < 1 ? reference : Percentile(active, 0.95);
    }

    private static float Percentile(float[] values, double fraction)
    {
        if (values.Length == 0) return 0;
        var sorted = (float[])values.Clone();
        Array.Sort(sorted);
        return sorted[(int)((sorted.Length - 1) * fraction)];
    }
}
