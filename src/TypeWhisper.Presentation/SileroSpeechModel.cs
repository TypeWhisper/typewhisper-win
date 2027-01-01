using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace TypeWhisper.Presentation;

/// <summary>The weights of <see cref="SileroSpeechModel"/>. Both versions share one network.</summary>
internal enum SileroWeights
{
    /// <summary>Silero VAD 6.2, for the user's own speech in recorded calls. There 6.3 takes the echo of the others for the user more often.</summary>
    V62,
    /// <summary>Silero VAD 6.3, for dictations. It misses fewer short and quiet words.</summary>
    V63
}

/// <summary>
/// Runs the 16 kHz network of Silero VAD 6.2 or 6.3 (MIT) in managed code: a spectrum, four small convolutions and one LSTM.
/// It needs no native library and rates 32 ms of audio in well under a millisecond on one core.
/// </summary>
/// <remarks>
/// The embedded weights are those of the published <c>silero_vad_16k_op15.onnx</c> as half floats, convolutions stored
/// as output, time, input. An instance follows one recording and is not thread safe; the weights are shared.
/// </remarks>
internal sealed class SileroSpeechModel(SileroWeights version)
{
    /// <summary>The samples of one rating.</summary>
    internal const int WindowLength = 512;
    private const int Context = 64, Transform = 256, Hop = 128, Bins = Transform / 2 + 1, Frames = 4, Units = 128;

    private static readonly Lazy<Weights> V62 = new(() => Weights.Load("TypeWhisper.SileroVad62.bin"));
    private static readonly Lazy<Weights> V63 = new(() => Weights.Load("TypeWhisper.SileroVad63.bin"));

    private readonly Weights _weights = (version == SileroWeights.V62 ? V62 : V63).Value;
    // The context before the window, the window, and its mirrored end.
    private readonly float[] _input = new float[Context + WindowLength + Context];
    private readonly float[] _hidden = new float[Units];
    private readonly float[] _cell = new float[Units];
    // Every layer's input has one empty frame before and after it, the padding of its convolution.
    private readonly float[] _spectrum = new float[(Frames + 2) * Bins];
    private readonly float[] _first = new float[(Frames + 2) * 128];
    private readonly float[] _second = new float[(2 + 2) * 64];
    private readonly float[] _third = new float[(1 + 2) * 64];
    // The LSTM reads the last convolution and its own previous output as one vector.
    private readonly float[] _joined = new float[128 + Units];
    private readonly float[] _gates = new float[4 * Units];

    /// <summary>Rates the next window of the recording, from 0 for no speech to 1 for speech.</summary>
    internal float Rate(ReadOnlySpan<float> window)
    {
        if (window.Length != WindowLength) throw new ArgumentException("A window has 512 samples.", nameof(window));
        _input.AsSpan(WindowLength, Context).CopyTo(_input);
        window.CopyTo(_input.AsSpan(Context));
        const int end = Context + WindowLength;
        for (var i = 0; i < Context; i++) _input[end + i] = _input[end - 2 - i];

        for (var frame = 0; frame < Frames; frame++)
        {
            var samples = _input.AsSpan(frame * Hop, Transform);
            var bins = _spectrum.AsSpan((frame + 1) * Bins, Bins);
            for (var bin = 0; bin < Bins; bin++)
            {
                var real = Dot(_weights.Cosine.AsSpan(bin * Transform, Transform), samples);
                var imaginary = Dot(_weights.Sine.AsSpan(bin * Transform, Transform), samples);
                bins[bin] = MathF.Sqrt(real * real + imaginary * imaginary);
            }
        }

        Convolve(_weights.Layers[0], _spectrum, Bins, 1, _first.AsSpan(128, Frames * 128));
        Convolve(_weights.Layers[1], _first, 128, 2, _second.AsSpan(64, 2 * 64));
        Convolve(_weights.Layers[2], _second, 64, 2, _third.AsSpan(64, 64));
        Convolve(_weights.Layers[3], _third, 64, 1, _joined.AsSpan(0, 128));

        _hidden.CopyTo(_joined, 128);
        for (var i = 0; i < _gates.Length; i++)
            _gates[i] = Dot(_weights.Recurrent.AsSpan(i * _joined.Length, _joined.Length), _joined) + _weights.RecurrentBias[i];
        var sum = _weights.OutputBias;
        for (var i = 0; i < Units; i++)
        {
            _cell[i] = Sigmoid(_gates[Units + i]) * _cell[i] + Sigmoid(_gates[i]) * MathF.Tanh(_gates[2 * Units + i]);
            _hidden[i] = Sigmoid(_gates[3 * Units + i]) * MathF.Tanh(_cell[i]);
            sum += MathF.Max(0, _hidden[i]) * _weights.Output[i];
        }
        return Sigmoid(sum);
    }

    // Three frames wide; the frames lie one after the other, so every output is a single product of two vectors.
    private static void Convolve(Layer layer, ReadOnlySpan<float> input, int inputs, int stride, Span<float> output)
    {
        var outputs = layer.Bias.Length;
        for (var frame = 0; frame * outputs < output.Length; frame++)
        {
            var view = input.Slice(frame * stride * inputs, 3 * inputs);
            for (var i = 0; i < outputs; i++)
                output[frame * outputs + i] = MathF.Max(0, Dot(layer.Weight.AsSpan(i * view.Length, view.Length), view) + layer.Bias[i]);
        }
    }

    private static float Sigmoid(float value) => 1 / (1 + MathF.Exp(-value));

    private static float Dot(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
    {
        var a = MemoryMarshal.Cast<float, Vector<float>>(left);
        var b = MemoryMarshal.Cast<float, Vector<float>>(right[..left.Length]);
        var total = Vector<float>.Zero;
        for (var i = 0; i < a.Length; i++) total += a[i] * b[i];
        var sum = Vector.Sum(total);
        for (var i = a.Length * Vector<float>.Count; i < left.Length; i++) sum += left[i] * right[i];
        return sum;
    }

    private sealed record Layer(float[] Weight, float[] Bias);

    private sealed class Weights
    {
        internal required float[] Cosine { get; init; }
        internal required float[] Sine { get; init; }
        internal required Layer[] Layers { get; init; }
        // The gates of the LSTM in the order input, forget, new value, output.
        internal required float[] Recurrent { get; init; }
        internal required float[] RecurrentBias { get; init; }
        internal required float[] Output { get; init; }
        internal required float OutputBias { get; init; }

        internal static Weights Load(string name)
        {
            using var stream = typeof(SileroSpeechModel).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidDataException("Missing resource: " + name);
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            var position = 0;
            float[] Next(int count)
            {
                var values = new float[count];
                for (var i = 0; i < count; i++, position += 2)
                    values[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(position, 2));
                return values;
            }
            Layer NextLayer(int inputs, int outputs) => new(Next(outputs * 3 * inputs), Next(outputs));

            var cosine = new float[Bins * Transform];
            var sine = new float[Bins * Transform];
            for (var bin = 0; bin < Bins; bin++)
            {
                for (var i = 0; i < Transform; i++)
                {
                    var hann = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Transform);
                    var (s, c) = Math.SinCos(2 * Math.PI * bin * i / Transform);
                    cosine[bin * Transform + i] = (float)(hann * c);
                    sine[bin * Transform + i] = (float)(hann * s);
                }
            }
            var weights = new Weights
            {
                Cosine = cosine,
                Sine = sine,
                Layers = [NextLayer(Bins, 128), NextLayer(128, 64), NextLayer(64, 64), NextLayer(64, 128)],
                Recurrent = Next(4 * Units * (128 + Units)),
                RecurrentBias = Next(4 * Units),
                Output = Next(Units),
                OutputBias = Next(1)[0]
            };
            return position == bytes.Length ? weights : throw new InvalidDataException("Unexpected length: " + name);
        }
    }
}
