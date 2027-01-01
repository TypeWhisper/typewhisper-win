namespace TypeWhisper.Core.Services.NumberNormalization;

/// <summary>
/// Adds up the parts of one spoken number and refuses a part that starts the next one.
/// </summary>
/// <remarks>
/// Every part must fill places the number still has free: "zweihundert" takes "drei", "zwanzig" does not take
/// "sechsundzwanzig". Speakers put numbers side by side in years, times and lists, and adding those up gives a
/// number nobody said.
/// </remarks>
internal sealed class NumberWordAccumulator
{
    private enum Boundary { None, Hundred, Scale }

    private long _total;
    private long _current;
    private int? _nextIndex;

    // A part below 100 was added since the last hundred or scale.
    private bool _hasLowPart;
    private long? _lastScale;
    private long? _largestScale;

    // Where the number ends if the parts behind the last hundred or scale belong to the next number.
    private (long Value, int NextIndex)? _afterHundred;
    private (long Value, int NextIndex)? _afterScale;
    private (long Value, int NextIndex)? _afterLargestScale;
    private Boundary _pendingBoundary;
    private (long Value, int NextIndex)? _rolledBack;

    public bool IsStarted => _nextIndex is not null;

    /// <summary>Whether the number ends in a hundred or scale, so that a unit such as "un" completes it.</summary>
    public bool TakesUnit => !_hasLowPart && (_current >= 100 || _total > 0);

    /// <summary>The value and the index behind its last word, or null when no word was accepted.</summary>
    public (long Value, int NextIndex)? Result =>
        _rolledBack ?? (_nextIndex is { } nextIndex ? (_total + _current, nextIndex) : null);

    /// <summary>Records that the words before <paramref name="index"/> belong to this number.</summary>
    public void Advance(int index)
    {
        _nextIndex = index;
        if (_pendingBoundary == Boundary.Hundred)
            _afterHundred = (_total + _current, index);
        else if (_pendingBoundary == Boundary.Scale)
        {
            _afterScale = (_total + _current, index);
            if (_lastScale == _largestScale)
                _afterLargestScale = _afterScale;
        }

        _pendingBoundary = Boundary.None;
    }

    /// <summary>Adds a part such as "drei", "zweihundert" or "zweitausendfünfzig".</summary>
    public bool Add(long value)
    {
        if (_hasLowPart || (_current != 0 && value >= 100))
            return false;

        if (value >= 1_000)
        {
            if (_lastScale is <= 1_000)
                return false;
            _total += value / 1_000 * 1_000;
            _current = value % 1_000;
            _lastScale = 1_000;
            _largestScale ??= 1_000;
            _pendingBoundary = _current == 0 ? Boundary.Scale : Boundary.None;
        }
        else
        {
            _current += value;
            _pendingBoundary = value > 0 && value % 100 == 0 ? Boundary.Hundred : Boundary.None;
        }

        _hasLowPart = value == 0 || value % 100 != 0;
        return true;
    }

    /// <summary>Completes a unit with its tens, as in "drei und zwanzig".</summary>
    public bool AddTensAfterUnit(long tens)
    {
        if (_current is < 1 or > 9)
            return false;
        _current += tens;
        return true;
    }

    public bool ApplyHundred()
    {
        if (_current >= 100)
        {
            // "zwei hundert drei hundert": the "drei" already belongs to the next number.
            if (_hasLowPart)
                _rolledBack = _afterHundred;
            return false;
        }

        _current = Math.Max(_current, 1) * 100;
        _hasLowPart = false;
        _pendingBoundary = Boundary.Hundred;
        return true;
    }

    public bool ApplyScale(long scale)
    {
        if (scale == _lastScale)
        {
            // "zwei tausend drei tausend": everything behind the first "tausend" belongs to the next number.
            _rolledBack = _afterScale;
            return false;
        }

        if (scale > _lastScale && scale <= _largestScale)
        {
            // "cinco mil millones seis mil millones": everything behind the first "millones" is the next number.
            _rolledBack = _afterLargestScale;
            return false;
        }

        // "dos mil millones": the larger scale counts everything before it.
        if (scale > _lastScale)
            _total = (_total + _current) * scale;
        else
            _total += Math.Max(_current, 1) * scale;

        _lastScale = scale;
        _largestScale = Math.Max(_largestScale ?? 0, scale);
        _current = 0;
        _hasLowPart = false;
        _afterHundred = null;
        _pendingBoundary = Boundary.Scale;
        return true;
    }
}
