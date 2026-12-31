using Microsoft.ML.OnnxRuntime;

namespace TypeWhisper.Plugin.Diarization.Nemotron;

/// <summary>The exported Nemotron graph in an ONNX Runtime session on the CPU.</summary>
internal sealed class NemotronOnnxSession : INemotronStep, IDisposable
{
    private static readonly string[] InputNames = ["input_features", "cached_embeds", "attention_mask"];
    private static readonly string[] OutputNames = ["logits", "chunk_embeds", "silence_embeds"];
    private readonly InferenceSession _session;

    private NemotronOnnxSession(InferenceSession session) => _session = session;

    /// <summary>Opens the graph.</summary>
    /// <param name="model">The exported model.onnx.</param>
    internal static NemotronOnnxSession Open(string model)
    {
        // The session keeps what it needs from the options, so they go when this method returns.
        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            // This runs in the background, often for minutes and beside a recording. More threads hardly make it faster.
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), InterOpNumThreads = 1
        };
        // Threads that wait would otherwise keep every core busy, and the whole PC stops for seconds.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return new(new InferenceSession(model, options));
    }

    public NemotronStepOutput Run(float[] features, int melFrames, float[] cached, int cachedFrames, long[] mask, CancellationToken cancellationToken)
    {
        // Held for the whole call: a RunOptions created inline can be finalized while the native call still uses it.
        using var runOptions = new RunOptions();
        using var stop = cancellationToken.Register(() => runOptions.Terminate = true);
        using var inputFeatures = OrtValue.CreateTensorValueFromMemory(features, [1, melFrames, MelFrontend.Mels]);
        using var cachedEmbeds = OrtValue.CreateTensorValueFromMemory(cached, [1, cachedFrames, NemotronStreamingDiarizer.Hidden]);
        using var attentionMask = OrtValue.CreateTensorValueFromMemory(mask, [1, mask.Length]);
        try
        {
            using var results = _session.Run(runOptions, InputNames, [inputFeatures, cachedEmbeds, attentionMask], OutputNames);
            return new(results[0].GetTensorDataAsSpan<float>().ToArray(), results[1].GetTensorDataAsSpan<float>().ToArray(),
                results[2].GetTensorDataAsSpan<float>().ToArray());
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    public void Dispose() => _session.Dispose();
}
