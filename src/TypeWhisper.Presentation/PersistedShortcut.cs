using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>Native registration boundary, whose current value is authoritative after a failed change.</summary>
public interface IShortcutRegistrationBackend
{
    /// <summary>The currently registered, canonical shortcuts.</summary>
    string Value { get; }
    /// <summary>Changes registration, returning an actionable error on failure.</summary>
    string? TryChange(string value);
    /// <summary>The shortcut that made the last change fail because another app uses it, or null.</summary>
    string? Taken => null;
}

/// <summary>Persists explicit shortcuts after successful registration; missing settings mean unassigned.</summary>
public sealed class PersistedShortcut
{
    private readonly string _path;
    private readonly SavedShortcuts _shortcuts;
    private readonly Func<string, string?> _validate;
    private readonly string _displayName;
    /// <summary>Creates an uninitialized controller; this does not register or write anything.</summary>
    public PersistedShortcut(string path, IShortcutRegistrationBackend backend, Func<string, string?> validate, string displayName)
    { _path = Path.GetFullPath(path); _shortcuts = new(backend); _validate = validate; _displayName = displayName; }
    /// <summary>The actually registered shortcuts, not a failed draft.</summary>
    public string Value => _shortcuts.Registered;
    /// <summary>What the file holds, also when it could not be registered.</summary>
    public string Saved { get; private set; } = "";
    /// <summary>The saved shortcuts that do not work, while the others do.</summary>
    public IReadOnlyList<RefusedShortcut> Refused => _shortcuts.Refused;
    /// <summary>Latest registration or persistence failure.</summary>
    public string? Error { get; private set; }
    /// <summary>Loads bounded settings and registers what can be registered, without rewriting the file.</summary>
    public string? Initialize()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            if (stream.Length > 1024) return Error = Loc.T("{0} could not be loaded. Assign them again in Settings.", _displayName);
            using var reader = new StreamReader(stream);
            var value = Saved = reader.ReadToEnd();
            if (Validate(value) is { } invalid) return Error = invalid;
            _shortcuts.Load(value);
            return Error = Refused.FirstOrDefault()?.Error;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Error = Loc.T("{0} could not be loaded. Assign them again in Settings.", _displayName); }
    }
    /// <summary>
    /// Registers and atomically saves a canonical value, rolling back registration if saving fails. A saved shortcut that
    /// does not work stays in the file while the value contains it.
    /// </summary>
    public string? Save(string value)
    {
        if (Validate(value) is { } invalid) return Error = invalid;
        // Choosing the same keys again asks for those that do not work. The file has them already.
        if (Refused.Count > 0 && SameBindings(_shortcuts.Value, value)) return Error = _shortcuts.Retry();
        var previous = Value;
        if (_shortcuts.TryChange(value) is { } unavailable) return Error = unavailable;
        var changed = _shortcuts.Value;
        if (!SameBindings(changed, value)) return RollBack(previous);
        try
        {
            AtomicFileWriter.WriteAllText(_path, changed);
            Saved = changed;
            return Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return RollBack(previous); }
    }
    private string? Validate(string value) => value.Length > 256 || value.Any(char.IsControl)
        ? Loc.T("{0}: the shortcut value is invalid or too long.", _displayName) : _validate(value);
    private string RollBack(string previous)
    {
        var error = _shortcuts.RollBack(previous);
        return Error = error is null && SameBindings(Value, previous)
            ? Loc.T("{0} could not be saved. Previous shortcuts still apply.", _displayName)
            : Loc.T("{0} could not be saved and previous registration could not be restored. The displayed active shortcuts are authoritative; reassign them or restart.", _displayName);
    }
    private static bool SameBindings(string actual, string requested)
    {
        var left = actual.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var right = requested.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return left.Length == right.Length && left.ToHashSet(StringComparer.Ordinal).SetEquals(right);
    }
}
