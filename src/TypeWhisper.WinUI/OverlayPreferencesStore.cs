using System.Text.Json;
using System.Text.Json.Nodes;
using TypeWhisper.Core.Services;

namespace TypeWhisper.WinUI;

internal static class OverlayPreferencesStore
{
    // An earlier version refuses a file with a mode it does not know and drops every other choice with it. It ignores
    // this property and shows Standard.
    private const string StageProperty = "Stage";

    internal static OverlayPreferences Read(string path)
    {
        if (!File.Exists(path)) return OverlayPreferences.Default;
        var text = File.ReadAllText(path);
        var preferences = JsonSerializer.Deserialize<OverlayPreferences>(text);
        if (preferences?.IsValid != true) throw new JsonException(Loc.T("Invalid overlay preferences."));
        return preferences.Mode == OverlayMode.Standard && JsonNode.Parse(text)?[StageProperty] is JsonValue value && value.TryGetValue(out bool stage) && stage
            ? preferences with { Mode = OverlayMode.Stage } : preferences;
    }

    internal static void Save(string path, OverlayPreferences preferences)
    {
        if (!preferences.IsValid) throw new ArgumentException("Invalid overlay preferences.", nameof(preferences));
        var saved = JsonSerializer.SerializeToNode(preferences)!.AsObject();
        if (preferences.Mode == OverlayMode.Stage)
        {
            saved[nameof(OverlayPreferences.Mode)] = (int)OverlayMode.Standard;
            saved[StageProperty] = true;
        }
        AtomicFileWriter.WriteAllText(path, saved.ToJsonString());
    }
}
