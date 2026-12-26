namespace TypeWhisper.WinUI;

internal sealed record DictationModelOption(string Id, string Name, bool Ready)
{
    /// <summary>IDs the provider used for this model before (<see cref="TypeWhisper.PluginSDK.Models.PluginModelInfo.FormerIds"/>).</summary>
    internal IReadOnlyList<string> FormerIds { get; init; } = [];
    /// <summary>Whether <paramref name="id"/> is this model's ID or one it had before.</summary>
    internal bool IsNamed(string id) => Id == id || FormerIds.Contains(id);
}

// Presentation snapshot: model IDs are scoped to their provider.
internal sealed record DictationProviderOption(string Id, string PluginId, string Name,
    bool Enabled, bool Configured, bool Cloud, string? SelectedModelId,
    IReadOnlyList<DictationModelOption> Models)
{
    /// <summary>Why machine policy refuses this provider for dictation, or null.</summary>
    internal string? Refusal { get; init; }
    internal bool Ready => Enabled && Configured && Models.Any(model => model.Ready);
    internal string Status => !Enabled ? Loc.T("Disabled") : !Configured ? Loc.T("Setup required")
        : !Ready ? Loc.T("Download required") : Loc.T("Ready");
    internal string? PreferredModelId => !Ready ? null
        : Models.FirstOrDefault(model => model.Id == SelectedModelId && model.Ready)?.Id
            ?? Models.First(model => model.Ready).Id;

    /// <summary>
    /// The models that can be used right away. A plugin on this PC can count as set up only once one of its models was
    /// chosen; a downloaded one works before that. A service needs its key first.
    /// </summary>
    /// <param name="local">Whether the provider runs on this PC.</param>
    internal IEnumerable<DictationModelOption> Usable(bool local) => Enabled && Refusal is null && (local || Configured) ? Models.Where(model => model.Ready) : [];

    /// <summary>The model to use in a place when the user only chose the place, or null while none is ready there.</summary>
    /// <param name="there">The providers of that place.</param>
    internal static (string Provider, string Model)? First(IEnumerable<DictationProviderOption> there, bool local)
    {
        // One that was used before comes first, with the model it used.
        var best = there.Where(provider => provider.Usable(local).Any()).OrderByDescending(provider => !provider.Ready ? 0 : provider.SelectedModelId is null ? 1 : 2).FirstOrDefault();
        return best is null ? null : (best.Id, best.PreferredModelId ?? best.Usable(local).First().Id);
    }
}
