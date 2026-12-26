using System.Text.Json;
using TypeWhisper.Core.Services;

namespace TypeWhisper.WinUI;

internal static class OverlayPreferencesStore
{
    internal static OverlayPreferences Read(string path)
    {
        if (!File.Exists(path)) return OverlayPreferences.Default;
        var preferences = JsonSerializer.Deserialize<OverlayPreferences>(File.ReadAllText(path));
        // Standard, Compact and the blue view are the overlay now. A look from a later version must not cost the user
        // the other choices.
        if (preferences is not null)
            preferences = preferences with
            {
                Mode = preferences.Mode == OverlayMode.Minimal ? OverlayMode.Minimal : OverlayMode.Overlay,
                Design = Enum.IsDefined(preferences.Design) ? preferences.Design : OverlayDesign.Classic,
                Visibility = Enum.IsDefined(preferences.Visibility) ? preferences.Visibility : OverlayVisibility.DuringActivity
            };
        return preferences?.IsValid == true ? preferences : throw new JsonException(Loc.T("Invalid overlay preferences."));
    }

    internal static void Save(string path, OverlayPreferences preferences)
    {
        if (!preferences.IsValid) throw new ArgumentException("Invalid overlay preferences.", nameof(preferences));
        // An earlier version ignores the design, which it does not know, and shows the overlay as Standard.
        AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(preferences));
    }
}
