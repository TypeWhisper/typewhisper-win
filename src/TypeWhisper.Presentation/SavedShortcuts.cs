namespace TypeWhisper.Presentation;

/// <summary>A saved shortcut that does not work.</summary>
/// <param name="Chord">Its keys.</param>
/// <param name="Error">Why it was refused.</param>
/// <param name="Taken">Whether another app uses it already.</param>
public sealed record RefusedShortcut(string Chord, string Error, bool Taken);

/// <summary>
/// Shortcuts from a file, of which some may be refused when they are loaded: those stay part of the value, and the others
/// work. A change by the user is taken as a whole or not at all, but does not fail because of what was refused before.
/// </summary>
/// <remarks>Values are canonical shortcuts, separated by commas.</remarks>
public sealed class SavedShortcuts(IShortcutRegistrationBackend backend)
{
    // The requested order, and what of it does not work.
    private (string[] Order, IReadOnlyList<RefusedShortcut> Refused) _state = ([], []);
    private (string[] Order, IReadOnlyList<RefusedShortcut> Refused) _before = ([], []);

    /// <summary>The shortcuts that work.</summary>
    public string Registered => backend.Value;
    /// <summary>The shortcuts that do not work, in the order of the value.</summary>
    public IReadOnlyList<RefusedShortcut> Refused => _state.Refused;
    /// <summary>All shortcuts, also those that do not work.</summary>
    public string Value
    {
        get
        {
            if (Refused.Count == 0) return backend.Value;
            var registered = Split(backend.Value);
            return Join([.. _state.Order.Where(chord => registered.Contains(chord) || IsRefused(chord)), .. registered.Except(_state.Order)]);
        }
    }

    /// <summary>Registers every shortcut that can be registered.</summary>
    public void Load(string value)
    {
        _before = _state;
        var requested = Split(value).Distinct().ToArray();
        if (backend.TryChange(Join(requested)) is not { } error) { _state = (requested, []); return; }
        var taken = backend.Taken is not null;
        // What works already goes on working, and what is no longer wanted ends.
        var before = Split(backend.Value);
        var working = before.Intersect(requested).ToHashSet();
        if (working.Count < before.Length) backend.TryChange(Join(requested.Where(working.Contains)));
        // A single shortcut was just refused for itself, so it is not tried again.
        _state = (requested, requested.Length == 1 ? [new(requested[0], error, taken)] : AddEach(requested, [.. requested.Except(working)]));
    }

    /// <summary>Changes all shortcuts, or none. What did not work before and is still wanted is tried once more.</summary>
    /// <returns>Null, or why a new shortcut cannot be used.</returns>
    public string? TryChange(string value)
    {
        _before = _state;
        var requested = Split(value).Distinct().ToArray();
        var kept = requested.Where(IsRefused).ToArray();
        if (backend.TryChange(Join(requested.Except(kept))) is { } error) return error;
        _state = (requested, AddEach(requested, kept));
        return null;
    }

    /// <summary>Tries again what did not work.</summary>
    /// <returns>Null when all shortcuts work now, or why one of them still does not.</returns>
    public string? Retry()
    {
        _before = _state;
        _state = (_state.Order, AddEach(_state.Order, [.. Refused.Select(refused => refused.Chord)]));
        return Refused.FirstOrDefault()?.Error;
    }

    /// <summary>Goes back to what applied before the last change.</summary>
    /// <param name="registered">The shortcuts that worked then.</param>
    public string? RollBack(string registered)
    {
        _state = _before;
        return backend.TryChange(registered);
    }

    private bool IsRefused(string chord) => _state.Refused.Any(refused => refused.Chord == chord);

    // One after the other, so each is refused only for itself.
    private List<RefusedShortcut> AddEach(string[] order, string[] added)
    {
        var refused = new List<RefusedShortcut>();
        foreach (var chord in added)
        {
            var registered = Split(backend.Value);
            if (backend.TryChange(Join(order.Where(other => other == chord || registered.Contains(other)))) is { } error)
                refused.Add(new(chord, error, backend.Taken is not null));
        }
        return refused;
    }

    private static string[] Split(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static string Join(IEnumerable<string> chords) => string.Join(",", chords);
}
