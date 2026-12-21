namespace TypeWhisper.PluginSDK.Models;

/// <summary>
/// The field a dictation goes into: the app, whether the field is a search field, and the text around the cursor.
/// A cloud engine can send it with the audio so the text fits the field. Plugin API 1.4.0.
/// </summary>
/// <remarks>
/// The text belongs to another app and may hold anything the user wrote there. A plugin reads it only when the user
/// turned that on in the plugin's settings, sends it only to its own service and neither logs nor stores it.
/// </remarks>
public sealed record DictationFieldContext
{
    /// <summary>The app's display name, or null when unknown.</summary>
    public string? AppName { get; init; }

    /// <summary>The app's process name without ".exe", or null when unknown.</summary>
    public string? ProcessName { get; init; }

    /// <summary>True when the field reports itself as a search field.</summary>
    public bool IsSearchField { get; init; }

    /// <summary>Up to the requested number of characters before the cursor or selection; empty when none or unreadable.</summary>
    public string TextBeforeCursor { get; init; } = "";

    /// <summary>Up to the requested number of characters after the cursor or selection; empty when none or unreadable.</summary>
    public string TextAfterCursor { get; init; } = "";
}

/// <summary>
/// Reads the field a dictation goes into. The host offers one through
/// <see cref="TranscriptionRequestContext.DictationField"/> while it starts the live stream of a dictation. Plugin API 1.4.0.
/// </summary>
public interface IDictationFieldReader
{
    /// <summary>
    /// Reads the focused field of the app the dictation goes into, with up to <paramref name="maximumCharacters"/>
    /// characters on each side of the cursor. A selection is left out, because the dictation replaces it.
    /// </summary>
    /// <returns>
    /// The context, or null when the app is no longer in front or the field cannot be read in time. A field that holds a
    /// password, or one without readable text, returns the app with empty text.
    /// </returns>
    /// <remarks>Each call reads the field again, within a short time limit; it never throws for an unreadable field.</remarks>
    Task<DictationFieldContext?> ReadAsync(int maximumCharacters, CancellationToken ct);
}
