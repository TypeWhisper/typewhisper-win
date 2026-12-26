using TypeWhisper.Core;

namespace TypeWhisper.WinUI;

internal static class ShortcutRules
{
    internal static string[] Split(string value) => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    internal static string? Duplicate(string candidate, IEnumerable<string> current, int editingIndex) =>
        current.Where((_, index) => index != editingIndex).Any(value => Normalize(value) == Normalize(candidate))
            ? Loc.T("This action already has that shortcut.") : null;

    internal static string Upsert(IEnumerable<string> current, int index, string candidate)
    {
        var values = current.ToList();
        if (index < 0) values.Add(candidate);
        else values[index] = candidate;
        return string.Join(",", values);
    }

    internal static string RemoveAt(IEnumerable<string> current, int index) =>
        string.Join(",", current.Where((_, itemIndex) => itemIndex != index));

    internal static string Normalize(string value) => string.Join("+", value.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(part => part.ToUpperInvariant() switch
        {
            "CONTROL" => "CTRL", ("CTRL" or "ALT" or "SHIFT" or "WIN") and var modifier => modifier,
            var token => ShortcutKeys.TryParse(token, out var key) ? ShortcutKeys.Token(key).ToUpperInvariant() : token
        })
        .OrderBy(part => part switch { "CTRL" => 0, "ALT" => 1, "SHIFT" => 2, "WIN" => 3, _ => 4 }));

    internal static bool ModifiersOnly(string chord) => Normalize(chord).Split('+').All(part => part is "CTRL" or "ALT" or "SHIFT" or "WIN");

    /// <summary>Whether only the keyboard hook can recognize a press of this dictation shortcut. RegisterHotKey reports
    /// neither modifiers on their own nor mouse buttons.</summary>
    internal static bool NeedsKeyboardHook(string chord) => ModifiersOnly(chord) || ShortcutKeys.IsMouseChord(chord);

    internal static bool UsesAlt(string chord) => Normalize(chord).Split('+').Contains("ALT");

    internal static string? Validate(string candidate, bool allowModifiersOnly)
    {
        var parts = Normalize(candidate).Split('+');
        if (parts.Distinct().Count() != parts.Length) return Loc.T("Use each key only once.");
        var keys = parts.Where(part => part is not ("CTRL" or "ALT" or "SHIFT" or "WIN")).ToArray();
        if (keys.Length == 0)
            return allowModifiersOnly && parts.Length >= 2 ? null : Loc.T("Add a key to the modifier, such as Ctrl + Shift + K.");
        if (keys.Length != 1 || keys[0].Length == 0) return Loc.T("Press one key together with your modifiers.");
        if (!ShortcutKeys.TryParse(keys[0], out var key) || ShortcutKeys.IsTextInput(key)) return Loc.T("This key can't be used in a shortcut. Choose another key.");
        if (Normalize(candidate) is "ALT+F4" or "ALT+TAB" or "CTRL+ALT+DELETE") return Loc.T("This combination is reserved by Windows.");
        if (parts.Length == 1 && ShortcutKeys.NeedsModifier(key)) return Loc.T("Use Ctrl, Alt or Shift with Esc, Tab and Enter.");
        return null;
    }

    // Shown while recording: a shortcut without a modifier takes its key away from every app.
    internal static string? LoneKeyWarning(string candidate)
    {
        if (!ShortcutKeys.TryParse(Normalize(candidate), out var key) || ShortcutKeys.FreeAlone(key)) return null;
        return ShortcutKeys.KeepsItsJob(key)
            ? Loc.T("Without Ctrl, Alt or Shift, this key triggers the shortcut and still does its usual job in Windows. Choose Use shortcut or press Enter to use it anyway.")
            : Loc.T("Without Ctrl, Alt or Shift, this key no longer types or works as usual in any app while TypeWhisper runs. Choose Use shortcut or press Enter to use it anyway.");
    }

    // Only checked while recording, so shortcuts saved earlier keep working.
    internal static string? AltGrConflict(string candidate, Func<int, bool, char?> altGrCharacter)
    {
        var parts = Normalize(candidate).Split('+');
        if (!parts.Contains("CTRL") || !parts.Contains("ALT") || parts.Contains("WIN")) return null;
        var keys = parts.Where(part => part is not ("CTRL" or "ALT" or "SHIFT")).ToArray();
        if (keys.Length != 1 || !ShortcutKeys.TryParse(keys[0], out var key) || ShortcutKeys.IsMouseButton(key)) return null;
        return altGrCharacter(key, parts.Contains("SHIFT")) is { } character
            ? Loc.T("Your keyboard types \"{0}\" with this combination (AltGr). Choose another shortcut.", character) : null;
    }

    internal static string? Conflict(string candidate, string ownKey, IEnumerable<(string Key, string Label, string Value)> bindings)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        var normalized = Normalize(candidate);
        foreach (var binding in bindings.Where(binding => binding.Key != ownKey))
            if (binding.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(value => Normalize(value) == normalized))
                return Loc.T("Already used by {0}. Change that shortcut first.", binding.Label);
        return null;
    }
}
