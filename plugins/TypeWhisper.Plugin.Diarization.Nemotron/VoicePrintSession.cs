using Microsoft.ML.OnnxRuntime;

namespace TypeWhisper.Plugin.Diarization.Nemotron;

/// <summary>WeSpeaker's ResNet34-LM in an ONNX Runtime session on the CPU.</summary>
internal sealed class VoicePrintSession : IVoicePrintModel, IDisposable
{
    internal const string Repository = "Wespeaker/wespeaker-voxceleb-resnet34-LM";
    internal const string Revision = "f0c48c298fd835726c27956a5d617bad7115627e";
    internal const string FileName = "voxceleb_resnet34_LM.onnx";
    /// <summary>Names the model and how its prints are made. It changes whenever new prints cannot be compared with old ones.</summary>
    internal const string Fingerprint = "wespeaker-resnet34-lm/f0c48c298fd8/1";
    private static readonly string[] Inputs = ["feats"];
    private static readonly string[] Outputs = ["embs"];
    private readonly InferenceSession _session;

    private VoicePrintSession(InferenceSession session) => _session = session;

    /// <summary>The pinned model file.</summary>
    internal static readonly IReadOnlyList<NemotronModelFile> Files =
    [
        new(FileName, "https://huggingface.co/" + Repository + "/resolve/" + Revision + "/" + FileName, 26_530_309,
            "7bb2f06e9df17cdf1ef14ee8a15ab08ed28e8d0ef5054ee135741560df2ec068")
    ];

    internal static VoicePrintSession Open(string path)
    {
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            // In the background, like the speakers themselves.
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), InterOpNumThreads = 1
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return new(new InferenceSession(path, options));
    }

    public float[] Print(ReadOnlySpan<float> samples, CancellationToken cancellationToken)
    {
        var features = VoiceFeatures.Compute(samples);
        var frames = features.Length / VoiceFeatures.Mels;
        if (frames == 0) return [];
        using var runOptions = new RunOptions();
        using var stop = cancellationToken.Register(() => runOptions.Terminate = true);
        using var input = OrtValue.CreateTensorValueFromMemory(features, [1, frames, VoiceFeatures.Mels]);
        try
        {
            using var results = _session.Run(runOptions, Inputs, [input], Outputs);
            return results[0].GetTensorDataAsSpan<float>().ToArray();
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    public void Dispose() => _session.Dispose();
}
