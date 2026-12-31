using TypeWhisper.Core.Models;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginHost;

/// <summary>The languages one transcription asks an engine for.</summary>
/// <param name="Language">The single language the engine is asked for, or "auto".</param>
/// <param name="Hints">Two or more ordered languages for an engine that accepts them; empty otherwise.</param>
public sealed record SpokenLanguageRequest(string Language, IReadOnlyList<string> Hints)
{
    /// <summary>The engine detects the language without restrictions.</summary>
    public static SpokenLanguageRequest Automatic { get; } = new("auto", []);
}

/// <summary>
/// The ordered spoken languages the user selected for an engine: none for automatic detection, one or several. The
/// selection is kept as made, so an engine that starts to accept several languages gets all of them without a new choice.
/// </summary>
public static class SpokenLanguageSelection
{
    // One language stays in the setting that earlier versions read. Several leave it at "auto", which those versions
    // understand, and are saved beside it.
    private const string LanguageKey = "Language";
    private const string LanguagesKey = "SpokenLanguages";

    /// <summary>What the engine gets for a selection, as in the macOS app: all languages it supports when it accepts
    /// several, otherwise the first of them.</summary>
    /// <param name="selected">The ordered selection; languages the engine does not support are left out.</param>
    /// <param name="supported">The languages the engine lists; empty when it lists none.</param>
    /// <param name="acceptsHints">Whether the engine accepts several languages. One without a language list then gets every
    /// selected language; without hints and a list there is nothing to ask for.</param>
    public static SpokenLanguageRequest Resolve(IReadOnlyList<string> selected, IReadOnlyList<string> supported, bool acceptsHints)
    {
        var codes = supported.Count == 0 ? acceptsHints ? selected : []
            : selected.Select(code => Listed(code, supported)).OfType<string>().Distinct().ToArray();
        return codes.Count switch
        {
            0 => SpokenLanguageRequest.Automatic,
            1 => new(codes[0], []),
            _ => acceptsHints ? new("auto", codes) : new(codes[0], [])
        };
    }

    /// <summary>The language as the engine lists it, or null: "en-US" becomes "en" for an engine that lists only "en".</summary>
    public static string? Listed(string code, IReadOnlyList<string> supported) =>
        Find(code, supported) ?? Find(code.Split('-', '_')[0], supported);

    private static string? Find(string code, IReadOnlyList<string> supported) =>
        supported.FirstOrDefault(item => item.Equals(code, StringComparison.OrdinalIgnoreCase));

    /// <summary>Reads the saved selection of the plugin these settings belong to.</summary>
    /// <param name="settings">The plugin's settings.</param>
    /// <param name="unsaved">The selection when only automatic detection or nothing was saved by an earlier version.</param>
    public static IReadOnlyList<string> Read(IPluginHostServices settings, IReadOnlyList<string>? unsaved = null)
    {
        var single = AppSettings.NormalizeLanguageHints([settings.GetSetting<string>(LanguageKey)]);
        if (single.Count > 0) return single;
        return settings.GetSetting<string[]>(LanguagesKey) is { } several ? AppSettings.NormalizeLanguageHints(several) : unsaved ?? [];
    }

    /// <summary>Whether a selection was saved for the plugin these settings belong to, also that of automatic detection.</summary>
    public static bool IsSaved(IPluginHostServices settings) => Read(settings).Count > 0 || settings.GetSetting<string[]>(LanguagesKey) is not null;

    /// <summary>Saves the selection for the plugin these settings belong to.</summary>
    public static void Save(IPluginHostServices settings, IReadOnlyList<string> languages)
    {
        var codes = AppSettings.NormalizeLanguageHints(languages);
        // An empty list also records that automatic detection was chosen here, not in an earlier version.
        settings.SetSetting(LanguagesKey, codes.Count > 1 ? codes.ToArray() : []);
        settings.SetSetting(LanguageKey, codes.Count == 1 ? codes[0] : "auto");
    }

    /// <summary>Adds a language at the end, or removes it when it is already selected.</summary>
    public static IReadOnlyList<string> Toggle(IReadOnlyList<string> selected, string code) =>
        selected.Contains(code, StringComparer.OrdinalIgnoreCase)
            ? selected.Where(item => !item.Equals(code, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [.. selected, code];
}
