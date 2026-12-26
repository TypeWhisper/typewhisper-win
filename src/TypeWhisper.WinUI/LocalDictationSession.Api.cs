using TypeWhisper.Core.Models;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    internal long ApiDictationGeneration { get; private set; }
    internal long LastApiDictationRecordGeneration { get; private set; }
    internal void BeginApiDictationGeneration() { ApiDictationGeneration++; _dictationRefusal = null; }
    private string? _dictationRefusal;
    /// <summary>Why the organization refused to transcribe the latest dictation, or null.</summary>
    internal string? DictationRefusal => _operationCancellation.Refusal ?? _dictationRefusal;
    internal void PublishApiDictationRecord(TranscriptionRecord record)
    {
        LastApiDictationRecord = record;
        LastApiDictationRecordGeneration = ApiDictationGeneration;
    }
}
