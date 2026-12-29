namespace TypeWhisper.Presentation;

/// <summary>Limits recovery audio to the samples retained for an early stop.</summary>
public sealed class RecoverySampleLimit
{
    private int? _end;

    /// <summary>Starts a new recording without a limit.</summary>
    public void Reset() => _end = null;

    /// <summary>Sets the exclusive end of the recovery recording.</summary>
    public void StopAt(int sampleCount) => _end = sampleCount;

    /// <summary>Returns the part of a block before the limit, given its offset in the recording.</summary>
    public float[] Trim(int offset, float[] block)
    {
        if (_end is not { } end || end - offset >= block.Length) return block;
        return end <= offset ? [] : block[..(end - offset)];
    }
}
