using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Diarization.Nemotron;

/// <summary>Turns a piece of speech of one person into a voice print.</summary>
internal interface IVoicePrintModel
{
    /// <summary>The print of a piece of 16 kHz speech, of any length and not normalized.</summary>
    float[] Print(ReadOnlySpan<float> samples, CancellationToken cancellationToken);
}

/// <summary>
/// Describes each speaker's voice from the parts of a recording where nobody else speaks. The print of a speaker is the
/// mean of the prints of pieces of up to 10 s, each at length 1 and weighted by its duration.
/// </summary>
internal static class VoicePrints
{
    internal const double ShortestStretchSeconds = 1;
    internal const double LongestPieceSeconds = 10;
    /// <summary>More speech than this makes a print no better, it only takes longer.</summary>
    internal const double EnoughSeconds = 180;
    private const int FramesPerSecond = 100;

    /// <summary>One print of length 1 per speaker who speaks alone for at least a second.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<float>> Describe(IVoicePrintModel model, ReadOnlyMemory<float> samples,
        IReadOnlyList<PluginSpeakerTurn> turns, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var pieces = Pieces(turns, samples.Length / (double)MelFrontend.SampleRate);
        var total = pieces.Values.Sum(list => list.Sum(piece => piece.End - piece.Start));
        var prints = new Dictionary<string, IReadOnlyList<float>>(StringComparer.Ordinal);
        var done = 0.0;
        foreach (var (speaker, list) in pieces)
        {
            double[]? sum = null;
            foreach (var (start, end) in list)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var from = (int)(start * MelFrontend.SampleRate);
                var print = model.Print(samples.Span[from..Math.Min(samples.Length, (int)(end * MelFrontend.SampleRate))], cancellationToken);
                done += end - start;
                progress?.Report(Math.Min(1, done / total));
                if (Length(print) is not (> 0 and < double.PositiveInfinity and var length)) continue;
                sum ??= new double[print.Length];
                for (var i = 0; i < sum.Length; i++) sum[i] += print[i] / length * (end - start);
            }

            if (sum is null) continue;
            var norm = Math.Sqrt(sum.Sum(value => value * value));
            if (norm > 0) prints[speaker] = sum.Select(value => (float)(value / norm)).ToArray();
        }

        return prints;
    }

    /// <summary>
    /// The pieces each speaker's print is made of, in seconds. With more speech than needed they are spread over the
    /// whole recording, so that a voice is not described by its first minutes alone.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<(double Start, double End)>> Pieces(IReadOnlyList<PluginSpeakerTurn> turns, double durationSeconds)
    {
        var frames = (int)(durationSeconds * FramesPerSecond);
        var pieces = new Dictionary<string, IReadOnlyList<(double, double)>>(StringComparer.Ordinal);
        if (frames <= 0) return pieces;
        // Who speaks in each frame: nobody (0), one speaker (their number) or several (-1).
        var speakers = turns.Select(turn => turn.SpeakerLabel).Distinct(StringComparer.Ordinal).ToList();
        var voice = new int[frames];
        foreach (var turn in turns)
        {
            var number = speakers.IndexOf(turn.SpeakerLabel) + 1;
            var end = Math.Min(frames, (int)Math.Round(turn.End * FramesPerSecond));
            for (var f = Math.Max(0, (int)Math.Round(turn.Start * FramesPerSecond)); f < end; f++)
                voice[f] = voice[f] == 0 || voice[f] == number ? number : -1;
        }

        var found = speakers.Select(_ => new List<(double Start, double End)>()).ToArray();
        for (int f = 0, start = 0; f <= frames; f++)
        {
            if (f < frames && voice[f] == voice[start]) continue;
            if (voice[start] > 0)
            {
                for (var from = start; f - from >= ShortestStretchSeconds * FramesPerSecond; from += (int)(LongestPieceSeconds * FramesPerSecond))
                    found[voice[start] - 1].Add((from / (double)FramesPerSecond, Math.Min(f, from + (LongestPieceSeconds * FramesPerSecond)) / FramesPerSecond));
            }

            start = f;
        }

        for (var s = 0; s < speakers.Count; s++) if (found[s].Count > 0) pieces[speakers[s]] = Spread(found[s]);
        return pieces;
    }

    private static List<(double Start, double End)> Spread(List<(double Start, double End)> pieces)
    {
        var total = pieces.Sum(piece => piece.End - piece.Start);
        if (total <= EnoughSeconds) return pieces;
        // Takes a piece whenever the share taken so far falls behind the share passed so far.
        var chosen = new List<(double, double)>();
        double passed = 0, taken = 0;
        foreach (var piece in pieces)
        {
            var length = piece.End - piece.Start;
            passed += length;
            if (taken + length > passed / total * EnoughSeconds + (LongestPieceSeconds / 2)) continue;
            chosen.Add(piece);
            taken += length;
        }

        return chosen;
    }

    private static double Length(float[] vector) => Math.Sqrt(vector.Sum(value => (double)value * value));
}
