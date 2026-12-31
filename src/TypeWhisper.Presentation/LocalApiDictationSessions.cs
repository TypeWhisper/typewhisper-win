using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>A pollable dictation result associated with one actual capture generation.</summary>
public sealed record LocalApiDictationSession(string Id, long Generation, string Status,
    TranscriptionRecord? Transcription = null, string? Error = null);

/// <summary>Retains bounded API results without attributing later GUI dictations to an earlier request.</summary>
public sealed class LocalApiDictationSessions
{
    /// <summary>The number of most recently registered sessions retained for polling.</summary>
    public const int Capacity = 32;
    // Dictionary reuses freed slots, so its enumeration order is not insertion order after an eviction.
    private readonly OrderedDictionary<string, LocalApiDictationSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers the actual recording generation, reusing its API identity when stopped.</summary>
    public LocalApiDictationSession Register(long generation)
    {
        if (generation < 1) throw new ArgumentOutOfRangeException(nameof(generation));
        var existing = _sessions.Values.FirstOrDefault(item => item.Generation == generation);
        if (existing is not null) return existing;
        var created = new LocalApiDictationSession(Guid.NewGuid().ToString(), generation, "recording");
        _sessions.Add(created.Id, created);
        while (_sessions.Count > Capacity) _sessions.RemoveAt(0);
        return created;
    }

    /// <summary>Looks up a UUID in any standard representation.</summary>
    public LocalApiDictationSession? Find(string id) => Guid.TryParse(id, out var parsed)
        ? _sessions.GetValueOrDefault(parsed.ToString()) : null;

    /// <summary>Marks the requested session as processing before asynchronously stopping capture.</summary>
    public void MarkProcessing(string id)
    {
        if (Find(id) is { } current && current.Status == "recording")
            _sessions[current.Id] = current with { Status = "processing" };
    }

    /// <summary>Records a processing failure on the exact requested session.</summary>
    public void Fail(string id)
    {
        if (Find(id) is { } current && current.Status is not ("completed" or "failed"))
            _sessions[current.Id] = current with { Status = "failed", Error = "Dictation processing failed." };
    }

    /// <summary>Updates unfinished sessions using generation-correlated capture and result state.</summary>
    /// <param name="generation">The latest capture.</param>
    /// <param name="recording">Whether that capture still records.</param>
    /// <param name="processing">Whether that capture is being transcribed.</param>
    /// <param name="resultGeneration">The capture the result belongs to.</param>
    /// <param name="result">The latest result.</param>
    /// <param name="refusal">Why the organization refused to transcribe the latest capture, or null.</param>
    public void Refresh(long generation, bool recording, bool processing, long resultGeneration, TranscriptionRecord? result, string? refusal = null)
    {
        foreach (var current in _sessions.Values.ToArray())
        {
            if (current.Status is "completed" or "failed") continue;
            if (current.Generation == generation && recording) continue;
            if (current.Generation == generation && processing)
            {
                _sessions[current.Id] = current with { Status = "processing" };
                continue;
            }
            _sessions[current.Id] = result is not null && resultGeneration == current.Generation
                ? current with { Status = "completed", Transcription = result }
                : current with { Status = "failed", Error = (current.Generation == generation ? refusal : null) ?? "Dictation did not produce a completed transcript." };
        }
    }
}
