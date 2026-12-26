using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

/// <summary>How a model stands, and with that what its row offers.</summary>
internal enum ModelState { InUse, Ready, Loading, Downloading, Removing, Available, NeedsKey, NeedsSetup, Refused }

/// <summary>What a row says about a model besides its name.</summary>
/// <param name="Speech">Whether it hears, or writes.</param>
/// <param name="Size">What the plugin says about the size of the download.</param>
/// <param name="Model">The model that is chosen, in a row that stands for a whole service.</param>
internal sealed record ModelFacts(bool Speech, ContentLocality Locality, int Languages = 0, string? Size = null, bool Recommended = false, string? Model = null)
{
    /// <summary>The name of the language of a model that knows only one, or null while it is unknown.</summary>
    internal string? Language { get; init; }
}

/// <summary>A row on the page with the models: one model on this PC, or a service with all of its models.</summary>
/// <param name="ModelId">The model, or null for a service.</param>
internal sealed record ModelEntry(string Key, string ProviderId, string PluginId, string? ModelId, string Name, string Provider, ModelFacts Facts, ModelState State)
{
    /// <summary>How much is downloaded, from 0 to 1, or null while that is unknown.</summary>
    internal double? Progress { get; init; }
    /// <summary>Why it cannot be used.</summary>
    internal string? Note { get; init; }
    internal bool CanRemove { get; init; }

    internal string Detail => ModelTexts.Detail(Facts);

    /// <summary>Whether all words of a search are in the name, the plugin or the line below.</summary>
    internal bool Matches(string query)
    {
        var text = Name + " " + Provider + " " + Detail;
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => text.Contains(word, StringComparison.CurrentCultureIgnoreCase));
    }
}

/// <summary>What the page with the models says, apart from what the plugins say themselves.</summary>
internal static partial class ModelTexts
{
    /// <summary>
    /// The name of a model without how its numbers are stored, such as “(Q4_K_M)”. A model on this PC also leaves out
    /// anything else in brackets at the end. For a service that can be a word that matters, such as “(free)”.
    /// </summary>
    internal static string Name(string name, bool local) => (local ? Added() : Stored()).Replace(name, "");

    /// <summary>The name of a model among all of its provider. Two that would be called the same keep what is in brackets.</summary>
    internal static string Name(string id, string name, bool local, IEnumerable<(string Id, string Name)> all)
    {
        var shown = Name(name, local);
        return all.Any(other => other.Id != id && Name(other.Name, local) == shown) ? name : shown;
    }

    /// <summary>The name of the language of a model that knows only one, or null for more of them and for a code nobody knows.</summary>
    internal static string? OnlyLanguage(int count, IReadOnlyList<string> codes)
    {
        if (count != 1 || codes is not [var code]) return null;
        try { return System.Globalization.CultureInfo.GetCultureInfo(code).DisplayName is var name && !name.Equals(code, StringComparison.OrdinalIgnoreCase) ? name : null; }
        catch (System.Globalization.CultureNotFoundException) { return null; }
    }

    /// <summary>Whether the running download is that of this model. Names say nothing here: two models can share one.</summary>
    internal static bool Downloads(string? runningPluginId, string? runningModelId, string pluginId, string modelId) =>
        runningPluginId == pluginId && runningModelId == modelId;

    /// <summary>
    /// Whether a downloaded text model is loaded right away. A plugin offers one model at a time, and the default or a
    /// workflow can use the one it offers, so a download never takes its place.
    /// </summary>
    /// <param name="offered">The models the plugin offers, also one that is released while idle.</param>
    internal static bool LoadsAfterDownload(string modelId, IEnumerable<string> offered) => offered.All(id => id == modelId);

    /// <summary>How a model on this PC or a service stands that is ready to be used.</summary>
    /// <param name="chosen">Whether the user chose it.</param>
    /// <param name="offered">Whether it is offered right now. Without that a workflow cannot use it, whatever the user chose.</param>
    internal static ModelState Standing(bool chosen, bool offered) => chosen && offered ? ModelState.InUse : ModelState.Ready;

    /// <summary>Why the chosen text model cannot write, or null when its row or the sentence says enough.</summary>
    /// <param name="loadable">Its name when it is on this PC and only has to be loaded.</param>
    /// <param name="local">Whether its plugin manages models on this PC. A model that was removed there needs no explanation.</param>
    internal static string? NotOffered(string? loadable, bool local, bool ready) => loadable is not null ? Loc.T("{0} is downloaded. Load it to use it in a workflow.", loadable)
        : local ? null : ready ? Loc.T("This model is no longer available. Refresh its provider settings.") : Loc.T("The selected provider is unavailable.");

    /// <summary>Why a model is not loaded after its download or after the user chose it, or null when it is.</summary>
    /// <param name="load">The last load of a text model. It can be that of another one.</param>
    internal static string? NotLoaded(string pluginId, string modelId, string name, (string PluginId, string ModelId, bool Loaded, string? Message)? load) =>
        load is not { } last || !Downloads(last.PluginId, last.ModelId, pluginId, modelId) ? Loc.T("{0} is downloaded but not loaded.", name)
        : last.Loaded ? null : last.Message ?? Loc.T("{0} could not be loaded.", name);

    /// <summary>What a row says after an attempt. One that the user stopped needs no explanation.</summary>
    internal static string? Note(string? error, bool canceled, ModelState attempt) => error is null || canceled ? null : Failure(error, attempt);

    /// <summary>What an attempt ended with that something else stopped, such as a recording.</summary>
    internal static string Stopped(ModelState attempt, string name) => attempt == ModelState.Removing
        ? Loc.T("Removal canceled. Refresh model status; some files may have been removed.") : Loc.T("Loading {0} was cancelled.", name);

    /// <summary>What an error says itself when TypeWhisper refused the attempt, or nothing for any other error.</summary>
    internal static string Reason(Exception error) => error is InvalidOperationException and not ObjectDisposedException ? error.Message : "";

    /// <summary>
    /// Why a model is not in use yet. The name of a .NET error or of a file helps nobody, so such a reason, or none at all, becomes
    /// what happened and what to try next. The log keeps the error itself.
    /// </summary>
    internal static string Failure(string? reason, ModelState attempt = ModelState.Loading) => string.IsNullOrWhiteSpace(reason) || Technical().IsMatch(reason)
        ? attempt == ModelState.Removing ? Loc.T("The model could not be removed. Refresh model status; some files may have been removed.") : Loc.T("This model could not be started. Try again, restart TypeWhisper or choose another model.") : reason;

    /// <summary>
    /// What a failed start of a model says on every page. Only TypeWhisper's own explanations are shown, such as a file that Windows
    /// blocked, a missing runtime or a policy. What the plugin says is for the log.
    /// </summary>
    /// <param name="name">The model, for a start that something else stopped.</param>
    internal static string NotStarted(Exception error, string name) => error switch
    {
        PluginFileNotLoadedException or ManagedPolicyDeniedException => error.Message,
        OperationCanceledException => Stopped(ModelState.Loading, name),
        _ => Failure(null)
    };

    [System.Text.RegularExpressions.GeneratedRegex(@"\b\w+Exception\b|\b[A-Za-z]:\\\w")]
    private static partial System.Text.RegularExpressions.Regex Technical();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[(\[]I?Q\d+(_\w+)*[)\]]\s*$")]
    private static partial System.Text.RegularExpressions.Regex Stored();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+(\([^()]*\)|\[[^\[\]]*\])\s*$")]
    private static partial System.Text.RegularExpressions.Regex Added();

    /// <summary>The languages, the size and the place of a model, for example "25 languages, 900 MB, on this PC" or "Russian, 216 MB, on this PC".</summary>
    internal static string Detail(ModelFacts facts)
    {
        string?[] parts =
        [
            facts.Model,
            facts.Languages switch { 0 => null, 1 => facts.Language ?? Loc.T("one language"), var count => Loc.T("{0} languages", count) },
            // The size is an estimate everywhere, which needs no sign.
            facts.Size?.TrimStart('~', '≈', ' '),
            facts.Locality switch
            {
                ContentLocality.Local => Loc.T("on this PC"),
                ContentLocality.Cloud => facts.Speech ? Loc.T("in the cloud, your recording leaves this PC") : Loc.T("in the cloud, your text leaves this PC"),
                _ => Loc.T("where you set it up")
            },
            facts.Recommended ? Loc.T("recommended") : null
        ];
        return WorkflowSentence.Capitalized(string.Join(", ", parts.Where(part => !string.IsNullOrWhiteSpace(part))));
    }

    /// <summary>The button of a row, or null when it has none.</summary>
    internal static string? Action(ModelState state) => state switch
    {
        ModelState.Ready => Loc.T("Use"),
        ModelState.Available => Loc.T("Download"),
        ModelState.Downloading or ModelState.Removing => Loc.T("Cancel"),
        ModelState.NeedsKey => Loc.T("Enter key"),
        ModelState.NeedsSetup => Loc.T("Set up"),
        _ => null
    };

    /// <summary>What a row says instead of a button.</summary>
    internal static string? State(ModelState state) => state switch
    {
        ModelState.InUse => Loc.T("In use"),
        ModelState.Loading => Loc.T("Getting ready…"),
        _ => null
    };

    /// <summary>Which model hears the user, where, and in which language.</summary>
    /// <param name="model">The model in use, or null for none.</param>
    /// <param name="languages">The chosen languages by their names. Without any the model finds out by itself.</param>
    internal static IReadOnlyList<SentenceWords> Speech(string? model, ContentLocality locality, IReadOnlyList<string> languages)
    {
        if (model is null) return [new(Loc.T("TypeWhisper cannot understand you yet. Choose a model below."), SentencePart.Plain)];
        var name = (model, SentencePart.SpeechModel);
        if (languages.Count == 0)
            return WorkflowSentence.Fill(locality switch
            {
                ContentLocality.Local => Loc.T("TypeWhisper understands you with {0} on [this PC] and {1}."),
                ContentLocality.Cloud => Loc.T("TypeWhisper understands you with {0} in [the cloud] and {1}."),
                _ => Loc.T("TypeWhisper understands you with {0} and {1}.")
            }, SentencePart.SpeechPlace, name, (Loc.T("detects the language"), SentencePart.Language));
        var language = (languages.Count switch
        {
            1 => languages[0],
            2 => Loc.T("{0} and {1}", languages[0], languages[1]),
            _ => Loc.T("{0} and {1} more", languages[0], languages.Count - 1)
        }, SentencePart.Language);
        return WorkflowSentence.Fill(locality switch
        {
            ContentLocality.Local => Loc.T("TypeWhisper understands you with {0} on [this PC] in {1}."),
            ContentLocality.Cloud => Loc.T("TypeWhisper understands you in {1} with {0} in [the cloud]."),
            _ => Loc.T("TypeWhisper understands you in {1} with {0}.")
        }, SentencePart.SpeechPlace, name, language);
    }

    /// <summary>Which model writes for the workflows that do not name one.</summary>
    /// <param name="choice">Whether there is a model to choose while none is chosen.</param>
    internal static IReadOnlyList<SentenceWords> Writer(string? model, ContentLocality locality, bool choice) => model is null
        ? WorkflowSentence.Fill(Loc.T("[No model] writes for your workflows yet."), choice ? SentencePart.TextModel : SentencePart.Plain)
        : WorkflowSentence.Fill(locality switch
        {
            ContentLocality.Local => Loc.T("{0} writes for your workflows on [this PC]."),
            ContentLocality.Cloud => Loc.T("{0} writes for your workflows in [the cloud]."),
            _ => Loc.T("{0} writes for your workflows.")
        }, SentencePart.TextPlace, (model, SentencePart.TextModel));
}
