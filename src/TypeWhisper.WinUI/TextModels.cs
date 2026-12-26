using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The model that writes for the workflows that do not name one, for the page with the models and the small window.</summary>
internal static class TextModels
{
    internal static WorkflowLlmSelection? ReadDefault(LocalDictationSession session)
    {
        try { return session.WorkflowDefaults.Read(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>The models of a provider, also those that are not downloaded when its plugin was asked for them.</summary>
    internal static IEnumerable<PluginModelInfo> Known(PortableLlmProvider provider, IReadOnlyList<LocalLlmModelState>? asked) =>
        provider.Models.Concat(provider.LoadableModels).Concat(asked?.Select(item => item.Model) ?? []);

    internal static string Name(PortableLlmProvider provider, string id, string name, IReadOnlyList<LocalLlmModelState>? asked) =>
        ModelTexts.Name(id, name, provider.Locality == ContentLocality.Local, Known(provider, asked).Select(model => (model.Id, model.DisplayName)));

    // A plugin offers only the model it has loaded, or loads again by itself. Workflows can use no other one.
    internal static bool Offers(PortableLlmProvider provider, string modelId) => provider.Ready && provider.Models.Any(model => model.Id == modelId);

    /// <summary>The chosen model with its provider while workflows can use it.</summary>
    internal static (WorkflowLlmSelection Chosen, PortableLlmProvider Provider)? Writer(LocalDictationSession session)
    {
        var chosen = ReadDefault(session);
        return chosen is not null && session.LlmProviders.FirstOrDefault(item => item.SelectionId == chosen.Provider) is { } provider
            && session.PluginRuntime.LlmRefusal(provider.SelectionId) is null && Offers(provider, chosen.Model) ? (chosen, provider) : null;
    }

    /// <summary>What a sentence calls the model that writes. One of a service is known by the service as well.</summary>
    internal static string FullName((WorkflowLlmSelection Chosen, PortableLlmProvider Provider) writer, IReadOnlyList<LocalLlmModelState>? asked)
    {
        var (chosen, provider) = writer;
        var name = Known(provider, asked).FirstOrDefault(model => model.Id == chosen.Model)?.DisplayName ?? chosen.Model;
        return ModelsView.Full(Name(provider, chosen.Model, name, asked), PluginTexts.Name(provider.PluginId, provider.Name), provider.Locality != ContentLocality.Local);
    }

    /// <summary>Why the chosen model does not write, or null when it does, while one loads, and when nothing is chosen.</summary>
    internal static string? Issue(LocalDictationSession session, Func<string, IReadOnlyList<LocalLlmModelState>?>? asked = null)
    {
        if (Writer(session) is not null || session.LocalLlmLoad is { Loading: true } || ReadDefault(session) is not { } chosen
            || session.LlmProviders.FirstOrDefault(item => item.SelectionId == chosen.Provider) is not { } provider) return null;
        return session.PluginRuntime.LlmRefusal(provider.SelectionId) ?? ModelTexts.NotOffered(provider.LoadableModels.FirstOrDefault(model => model.Id == chosen.Model) is { } model
            ? Name(provider, model.Id, model.DisplayName, asked?.Invoke(provider.PluginId)) : null, provider.ManagesLocalModels, provider.Ready);
    }
}
