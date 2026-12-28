namespace TypeWhisper.Plugin.Diarization.Nemotron;

/// <summary>
/// The features WeSpeaker's voice models are trained on: Kaldi's log-mel filter bank with 80 bands, 25 ms Hamming window,
/// 10 ms hop, only whole frames, no dither, on 16-bit sample values, with each band's mean over the piece taken out.
/// </summary>
internal static class VoiceFeatures
{
    internal const int Mels = 80;
    private const int SampleRate = MelFrontend.SampleRate;
    private const int Hop = 160;
    private const int WinLength = 400;
    private const int NFft = 512;
    private const int Bins = NFft / 2;
    private const float Preemphasis = 0.97f;
    private const float LowestHz = 20;
    // The smallest step of a 32-bit float at 1, Kaldi's floor for the energy of a band.
    private const float Floor = 1.1920929e-7f;

    private static readonly float[] Window = BuildWindow();
    private static readonly (int First, float[] Weights)[] Filters = BuildFilters();

    /// <summary>The whole frames in a piece of <paramref name="samples"/> samples.</summary>
    internal static int FrameCount(int samples) => samples < WinLength ? 0 : 1 + ((samples - WinLength) / Hop);

    /// <summary>The features of one piece, [frames × 80] row-major.</summary>
    internal static float[] Compute(ReadOnlySpan<float> samples)
    {
        var frames = FrameCount(samples.Length);
        var features = new float[frames * Mels];
        var re = new double[NFft];
        var im = new double[NFft];
        var power = new float[Bins];
        for (var t = 0; t < frames; t++)
        {
            var frame = samples.Slice(t * Hop, WinLength);
            var mean = 0.0;
            foreach (var sample in frame) mean += sample;
            mean /= WinLength;
            Array.Clear(re);
            Array.Clear(im);
            for (var i = 0; i < WinLength; i++)
            {
                var sample = frame[i] - mean;
                re[i] = (sample - (Preemphasis * (frame[Math.Max(0, i - 1)] - mean))) * 32768 * Window[i];
            }

            MelFrontend.Fft(re, im);
            for (var b = 0; b < Bins; b++) power[b] = (float)((re[b] * re[b]) + (im[b] * im[b]));
            for (var m = 0; m < Mels; m++)
            {
                var (first, weights) = Filters[m];
                var sum = 0f;
                for (var b = 0; b < weights.Length; b++) sum += weights[b] * power[first + b];
                features[(t * Mels) + m] = MathF.Log(Math.Max(Floor, sum));
            }
        }

        for (var m = 0; m < Mels; m++)
        {
            var mean = 0.0;
            for (var t = 0; t < frames; t++) mean += features[(t * Mels) + m];
            mean /= Math.Max(1, frames);
            for (var t = 0; t < frames; t++) features[(t * Mels) + m] -= (float)mean;
        }

        return features;
    }

    private static float[] BuildWindow()
    {
        var window = new float[WinLength];
        for (var i = 0; i < WinLength; i++) window[i] = (float)(0.54 - (0.46 * Math.Cos(2 * Math.PI * i / (WinLength - 1))));
        return window;
    }

    private static double Mel(double hz) => 1127 * Math.Log(1 + (hz / 700));

    // Triangles that are straight on the mel scale, from 20 Hz to half the sample rate, not normalized.
    private static (int, float[])[] BuildFilters()
    {
        var lowest = Mel(LowestHz);
        var step = (Mel(SampleRate / 2.0) - lowest) / (Mels + 1);
        return Enumerable.Range(0, Mels).Select(m =>
        {
            var (left, center, right) = (lowest + (m * step), lowest + ((m + 1) * step), lowest + ((m + 2) * step));
            var weights = Enumerable.Range(0, Bins).Select(b => (Bin: b, Mel: Mel((double)b * SampleRate / NFft)))
                .Where(bin => bin.Mel > left && bin.Mel < right)
                .Select(bin => (bin.Bin, Weight: (float)(bin.Mel <= center ? (bin.Mel - left) / (center - left) : (right - bin.Mel) / (right - center)))).ToArray();
            return weights.Length == 0 ? (0, []) : (weights[0].Bin, weights.Select(bin => bin.Weight).ToArray());
        }).ToArray();
    }
}
