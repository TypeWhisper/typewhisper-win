namespace TypeWhisper.Presentation;

/// <summary>Reuses completed processor results across retries of one recording.</summary>
public static class RecordingTextProcessors
{
    /// <summary>Wraps the processors once before the first attempt.</summary>
    public static IReadOnlyList<DictationTextProcessor> Wrap(IReadOnlyList<DictationTextProcessor> processors) =>
        processors.Select(processor =>
        {
            var results = new Dictionary<string, string>(StringComparer.Ordinal);
            return processor with
            {
                ProcessAsync = async (text, ct) =>
                {
                    if (results.TryGetValue(text, out var saved)) return saved;
                    var output = await processor.ProcessAsync(text, ct);
                    if (output is not null) results[text] = output;
                    return output!;
                }
            };
        }).ToArray();
}
