using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Some features need a language model on this PC. They get the plugin for it in place; the model is chosen in its settings,
// because it takes more than a gigabyte and there are several.
internal sealed partial class LocalDictationSession
{
    /// <summary>The plugin with language models that run on this PC.</summary>
    internal const string LocalLlmPluginId = "com.typewhisper.local-llm-llamacpp";

    /// <summary>Installs the plugin and turns it on, only what is missing of it.</summary>
    internal FeaturePluginSetup LocalLlmSetup => field ??= new(new(
        () => LocalLlmRuns ? FeaturePluginNeed.Nothing : Packages.Store.IsInstalled(LocalLlmPluginId) ? FeaturePluginNeed.TurnedOn : FeaturePluginNeed.Plugin,
        (progress, ct) => InstallFeaturePluginAsync(LocalLlmPluginId, progress, ct),
        ct => TurnOnFeaturePluginAsync(LocalLlmPluginId, () => LocalLlmRuns, ct),
        (_, _) => Task.FromResult<string?>(null),
        DescribeSpeakerSetup));

    /// <summary>Why the organization does not allow what is still missing, or null.</summary>
    internal string? LocalLlmSetupRefusal => LocalLlmSetup.Need switch
    {
        FeaturePluginNeed.Plugin => ProviderPolicy.PluginRefusal(LocalLlmPluginId) ?? ProviderPolicy.PluginDownloadRefusal() ?? ModelDownloadRefusal(),
        FeaturePluginNeed.TurnedOn => ProviderPolicy.PluginRefusal(LocalLlmPluginId),
        _ => null
    };

    private bool LocalLlmRuns => LlmProviders.Any(provider => provider.PluginId == LocalLlmPluginId);
}
