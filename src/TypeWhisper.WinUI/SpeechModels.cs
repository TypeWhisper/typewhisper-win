using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The models that understand speech and can be used right now, for the start page and the page with all models.</summary>
internal static class SpeechModels
{
    // The session names one provider differently from its plugin.
    internal static PortableTranscriptionProvider? Registered(LocalDictationSession session, DictationProviderOption provider)
    {
        var all = session.PluginRuntime.TranscriptionProviders.Where(item => item.PluginId == provider.PluginId).ToArray();
        return all.FirstOrDefault(item => item.SelectionId == provider.Id) ?? all.FirstOrDefault();
    }

    internal static ContentLocality LocalityOf(DictationProviderOption provider, PortableTranscriptionProvider? registered) =>
        !provider.Cloud ? ContentLocality.Local : registered?.Locality is ContentLocality.Configurable or ContentLocality.Unknown ? ContentLocality.Configurable : ContentLocality.Cloud;

    internal static string Name(LocalDictationSession session, DictationProviderOption provider, string id, string name) =>
        ModelTexts.Name(id, name, LocalityOf(provider, Registered(session, provider)) == ContentLocality.Local, All(session, provider));

    /// <summary>The small file of the same model on this PC, or null when this is no large one.</summary>
    internal static string? SmallerOf(LocalDictationSession session, DictationProviderOption provider, string id, string name) =>
        LocalityOf(provider, Registered(session, provider)) == ContentLocality.Local ? ModelTexts.SmallerOf(id, name, All(session, provider)) : null;

    /// <summary>The name of the model on this PC that there are more than two files of, or null.</summary>
    internal static string? OneOf(LocalDictationSession session, DictationProviderOption provider, string id, string name) =>
        LocalityOf(provider, Registered(session, provider)) == ContentLocality.Local ? ModelTexts.OneOf(id, name, All(session, provider)) : null;

    private static IEnumerable<(string Id, string Name)> All(LocalDictationSession session, DictationProviderOption provider) => provider.Models.Select(model => (model.Id, model.Name))
        .Concat(provider.Id == "local" ? session.Models.Models.Select(item => (item.Model.Id, item.Model.DisplayName)) : Registered(session, provider)?.ModelStates.Select(model => (model.ModelId, model.DisplayName)) ?? []);

    internal static string Id(string provider, string model) => "s\n" + provider + "\n" + model;

    /// <summary>The models that are ready, of all providers or of one.</summary>
    internal static Choice[] Choices(LocalDictationSession session, string? providerId = null) => [.. session.DictationProviders
        .Where(provider => providerId is null || provider.Id == providerId)
        .SelectMany(provider => provider.Usable(LocalityOf(provider, Registered(session, provider)) == ContentLocality.Local).Select(model => new Choice(Id(provider.Id, model.Id), Name(session, provider, model.Id, model.Name),
            providerId is null ? PluginTexts.Name(provider.PluginId, provider.Name) + ", " + PlaceName(LocalityOf(provider, Registered(session, provider))) : "") { PluginId = providerId is null ? provider.PluginId : null }))];

    /// <summary>A model as one of the choices, also under a former ID, or null when it is not ready.</summary>
    internal static Choice? Choice(LocalDictationSession session, RecordingModel wanted)
    {
        var provider = session.DictationProviders.FirstOrDefault(item => item.Id == wanted.Provider);
        var model = provider?.Models.FirstOrDefault(item => item.Id == wanted.Model) ?? provider?.Models.FirstOrDefault(item => item.IsNamed(wanted.Model));
        return model is null ? null : Choices(session).FirstOrDefault(choice => choice.Id == Id(wanted.Provider, model.Id));
    }

    /// <summary>The model in use as one of the choices, or null while none is ready.</summary>
    internal static string? Used(LocalDictationSession session) => session.IsReady ? Id(session.ActiveProviderId, session.ActiveModelId ?? "") : null;

    /// <summary>Uses another model from now on.</summary>
    /// <returns>Why that did not work, or null.</returns>
    internal static async Task<string?> UseAsync(LocalDictationSession session, string providerId, string modelId)
    {
        await SetupInstallation.GiveWayAsync();
        return await session.SelectProviderModelAsync(providerId, modelId);
    }

    internal static string PlaceName(ContentLocality locality) => locality switch
    {
        ContentLocality.Local => Loc.T("on this PC"),
        ContentLocality.Cloud => Loc.T("in the cloud"),
        _ => Loc.T("where you set it up")
    };
}
