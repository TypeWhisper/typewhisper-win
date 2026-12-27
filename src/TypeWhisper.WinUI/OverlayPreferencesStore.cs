using System.Text.Json;
using System.Text.Json.Nodes;
using TypeWhisper.Core.Services;

namespace TypeWhisper.WinUI;

internal static class OverlayPreferencesStore
{
    internal static OverlayPreferences Read(string path)
    {
        if (!File.Exists(path)) return OverlayPreferences.Default;
        var text = File.ReadAllText(path);
        var preferences = JsonSerializer.Deserialize<OverlayPreferences>(text);
        // Standard, Compact and the blue view are the overlay now. A look from a later version must not cost the user
        // the other choices.
        if (preferences is not null)
            preferences = preferences with
            {
                Mode = preferences.Mode == OverlayMode.Minimal ? OverlayMode.Minimal : OverlayMode.Overlay,
                Design = Enum.IsDefined(preferences.Design) ? preferences.Design : OverlayDesign.Classic,
                Visibility = Enum.IsDefined(preferences.Visibility) ? preferences.Visibility : OverlayVisibility.DuringActivity,
                Place = preferences.Place?.IsValid == true ? preferences.Place : null,
                TextWidth = double.IsFinite(preferences.TextWidth) ? Math.Clamp(preferences.TextWidth, OverlayPreferences.MinimumTextWidth, OverlayPreferences.MaximumTextWidth) : OverlayPreferences.Default.TextWidth,
                Lines = Math.Clamp(preferences.Lines, OverlayPreferences.MinimumLines, OverlayPreferences.MaximumLines)
            };
        // The blue view, saved with this mark, showed no widgets, so nobody chose the sides that were the default then.
        if (preferences is { Left: OverlayWidget.Waveform, Right: OverlayWidget.Timer }
            && JsonNode.Parse(text)?["Stage"] is JsonValue mark && mark.TryGetValue(out bool stage) && stage)
            preferences = preferences with { Left = OverlayPreferences.Default.Left, Right = OverlayPreferences.Default.Right };
        return preferences?.IsValid == true ? preferences : throw new JsonException(Loc.T("Invalid overlay preferences."));
    }

    internal static void Save(string path, OverlayPreferences preferences)
    {
        if (!preferences.IsValid) throw new ArgumentException("Invalid overlay preferences.", nameof(preferences));
        // An earlier version ignores the design, which it does not know, and shows the overlay as Standard.
        AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(preferences));
    }
}
