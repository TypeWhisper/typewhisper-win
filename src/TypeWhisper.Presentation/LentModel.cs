namespace TypeWhisper.Presentation;

/// <summary>
/// Remembers the chosen model of a provider while another one is lent to it for a recording. Should the app end meanwhile,
/// the next start puts the chosen one back, unless the user has chosen another model by then.
/// </summary>
/// <param name="read">Reads the saved note.</param>
/// <param name="save">Saves the note, empty when nothing is lent.</param>
public sealed class LentModel(Func<string?> read, Action<string> save)
{
    /// <summary>The provider and the model that was chosen before, or null when nothing is lent.</summary>
    public (string Provider, string Model)? Before =>
        read()?.Split('\n', 2) is [{ Length: > 0 } provider, { Length: > 0 } model] ? (provider, model) : null;

    /// <summary>Notes the chosen model right before another one replaces it.</summary>
    public void Remember(string provider, string model) => save(provider + "\n" + model);

    /// <summary>The chosen model is back.</summary>
    public void Forget() { if (read() is { Length: > 0 }) save(""); }

    /// <summary>The user chose a model of this provider, so an older one is not put back any more.</summary>
    public void Chosen(string provider, string model)
    {
        if (Before is { } before && before.Provider == provider && before.Model != model) Forget();
    }
}
