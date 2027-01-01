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

/// <summary>A newer version of a model on this PC.</summary>
/// <param name="Bytes">How much it takes to download.</param>
/// <param name="Benefit">What it does better.</param>
/// <param name="Runs">Whether it is being downloaded.</param>
/// <param name="Progress">How much of it is downloaded, from 0 to 1, or null while that is unknown.</param>
internal sealed record ModelNewerVersion(long Bytes, string Benefit, bool Runs = false, double? Progress = null);

/// <summary>A row on the page with the models: one model on this PC, or a service with all of its models.</summary>
/// <param name="ModelId">The model, or null for a service.</param>
internal sealed record ModelEntry(string Key, string ProviderId, string PluginId, string? ModelId, string Name, string Provider, ModelFacts Facts, ModelState State)
{
    /// <summary>How much is downloaded, from 0 to 1, or null while that is unknown.</summary>
    internal double? Progress { get; init; }
    /// <summary>Why it cannot be used.</summary>
    internal string? Note { get; init; }
    internal bool CanRemove { get; init; }
    /// <summary>The newer version that is offered or being downloaded.</summary>
    internal ModelNewerVersion? Newer { get; init; }
    /// <summary>Whether it is on this PC. A service needs no download.</summary>
    internal bool Downloaded { get; init; } = true;
    /// <summary>The model that a service uses.</summary>
    internal string? UsedModelId { get; init; }
    /// <summary>The model that this one is the large file of.</summary>
    internal string? SmallerModelId { get; init; }
    /// <summary>The name of the model that this is one of many files of.</summary>
    internal string? OneOf { get; init; }

    internal string Detail => ModelTexts.Detail(Facts);

    /// <summary>Whether all words of a search are in the name, the plugin or the line below.</summary>
    internal bool Matches(string query)
    {
        var text = Name + " " + Provider + " " + Detail;
        return query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => text.Contains(word, StringComparison.CurrentCultureIgnoreCase));
    }
}

/// <summary>Where the page with the models lists a model, in this order.</summary>
internal enum ModelPlace { Here, Cloud, Own, More }

/// <summary>What the page with the models says, apart from what the plugins say themselves.</summary>
internal static partial class ModelTexts
{
    /// <summary>
    /// The name of a model without how its numbers are stored, such as “(Q4_K_M)”. A model on this PC also leaves out
    /// anything else in brackets at the end. For a service that can be a word that matters, such as “(free)”.
    /// </summary>
    internal static string Name(string name, bool local) => (local ? Added() : Stored()).Replace(name, "");

    /// <summary>
    /// The name of a model among all of its provider. Of two files of the same model the large one is called that. More of
    /// them, or others that would be called the same, keep what is in brackets.
    /// </summary>
    internal static string Name(string id, string name, bool local, IEnumerable<(string Id, string Name)> all)
    {
        var shown = Name(name, local);
        var same = Same(id, shown, local, all);
        if (same.Length == 0) return shown;
        if (!local || same.Length > 1 || Bits(name) is not { } bits || Bits(same[0].Name) is not { } other || bits == other) return name;
        return bits < other ? shown : Loc.T("{0}, large file", shown);
    }

    /// <summary>The model that this one is the large file of, or null.</summary>
    internal static string? SmallerOf(string id, string name, IEnumerable<(string Id, string Name)> all) =>
        Same(id, Name(name, true), true, all) is [var other] && Bits(name) > Bits(other.Name) ? other.Id : null;

    /// <summary>The name of the model when there are more than two files of it, or null.</summary>
    internal static string? OneOf(string id, string name, IEnumerable<(string Id, string Name)> all) => Name(name, true) is var shown && Same(id, shown, true, all).Length > 1 ? shown : null;

    /// <summary>
    /// The files that one row stands for until the user wants to see them: those of a model with more than two of them.
    /// One that is recommended, is being downloaded or has something to say stays on the page.
    /// </summary>
    internal static IReadOnlyList<ModelEntry> Folded(IEnumerable<ModelEntry> entries) =>
        [.. entries.Where(entry => entry is { OneOf: not null, State: ModelState.Available, Note: null, Facts.Recommended: false }).GroupBy(entry => (entry.ProviderId, entry.OneOf)).Where(files => files.Count() > 1).SelectMany(files => files)];

    private static (string Id, string Name)[] Same(string id, string shown, bool local, IEnumerable<(string Id, string Name)> all) =>
        [.. all.Where(other => other.Id != id && Name(other.Name, local) == shown).DistinctBy(other => other.Id)];

    // How many bits a number takes in the file, from a name such as “(Q5_K)”.
    private static int? Bits(string name) => Stored().Match(name) is { Success: true } stored ? int.Parse(stored.Groups["bits"].Value, System.Globalization.CultureInfo.InvariantCulture) : null;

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

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*[(\[]I?Q(?<bits>\d+)(_\w+)*[)\]]\s*$")]
    private static partial System.Text.RegularExpressions.Regex Stored();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+(\([^()]*\)|\[[^\[\]]*\])\s*$")]
    private static partial System.Text.RegularExpressions.Regex Added();

    /// <summary>The languages, the size and the place of a model, for example "25 languages, 900 MB, on this PC" or "Russian, 216 MB, on this PC".</summary>
    internal static string Detail(ModelFacts facts)
    {
        string?[] parts =
        [
            facts.Model,
            Languages(facts),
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

    /// <summary>The place of a model that is not in use. One that is being downloaded stays where it was.</summary>
    internal static ModelPlace PlaceOf(ModelEntry entry) => entry.Facts.Locality switch
    {
        ContentLocality.Local => entry.Downloaded ? ModelPlace.Here : ModelPlace.More,
        ContentLocality.Cloud => ModelPlace.Cloud,
        _ => ModelPlace.Own
    };

    internal static string Heading(ModelPlace place) => place switch
    {
        ModelPlace.Here => Loc.T("On this PC"),
        ModelPlace.Cloud => Loc.T("In the cloud"),
        ModelPlace.Own => Loc.T("On your own server"),
        _ => Loc.T("More to download")
    };

    /// <summary>What a place means for the words of the user.</summary>
    internal static string About(ModelPlace place, bool speech) => place switch
    {
        ModelPlace.Here => speech ? Loc.T("Your recording stays here") : Loc.T("Your text stays here"),
        ModelPlace.Cloud => speech ? Loc.T("Your recording leaves this PC") : Loc.T("Your text leaves this PC"),
        ModelPlace.Own => speech ? Loc.T("Your recording goes where you set it up") : Loc.T("Your text goes where you set it up"),
        _ => ""
    };

    /// <summary>The recommended models first, then those with the fewest errors, and at the end those nobody tested. A large file comes after all others.</summary>
    internal static IEnumerable<ModelEntry> Ordered(IEnumerable<ModelEntry> entries, Func<ModelEntry, ModelErrors?> errors) =>
        entries.OrderBy(entry => entry.SmallerModelId is not null).ThenByDescending(entry => entry.Facts.Recommended).ThenBy(entry => errors(entry)?.To ?? int.MaxValue);

    // The best known services. The page with the plugins has all of them.
    private static readonly (string PluginId, string Name)[] Services =
        [("com.typewhisper.deepgram", "Deepgram"), ("com.typewhisper.openai", "OpenAI"), ("com.typewhisper.soniox", "Soniox"), ("com.typewhisper.elevenlabs", "ElevenLabs"), ("com.typewhisper.groq", "Groq"), ("com.typewhisper.assemblyai", "AssemblyAI")];

    /// <summary>Some services that the user does not have yet.</summary>
    internal static string OtherServices(IEnumerable<string> installed) =>
        Services.Where(service => !installed.Contains(service.PluginId)).Select(service => service.Name).Take(3).ToArray() is [var first, var second, var third] ? Loc.T("{0}, {1}, {2} and more", first, second, third) : "";

    /// <summary>The size of the model alone, without a sign for an estimate and without what else its plugin loads.</summary>
    internal static string? Size(string? size, string? language = null) => size?.Split(" + ")[0].TrimStart('~', '≈', ' ') is { Length: > 0 } model ? Decimal().Replace(model, System.Globalization.CultureInfo.GetCultureInfo(language ?? Loc.Language).NumberFormat.NumberDecimalSeparator) : null;

    // The point in a number that a plugin writes, such as “1.5 GB”.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<=\d)\.(?=\d)")]
    private static partial System.Text.RegularExpressions.Regex Decimal();

    /// <summary>What the row of a model says below its name. Its place, its size and its errors stand elsewhere.</summary>
    /// <param name="noBetter">Whether a large file is wrong as often as the small one.</param>
    internal static string Line(ModelEntry entry, bool noBetter)
    {
        var facts = entry.Facts;
        string?[] parts =
        [
            facts.Model, Languages(facts), entry.State == ModelState.NeedsKey ? Loc.T("needs your API key") : null,
            noBetter ? Loc.T("same accuracy") : null, !entry.Downloaded && facts.Size?.Contains(" + ", StringComparison.Ordinal) == true ? Loc.T("also downloads its program") : null
        ];
        return WorkflowSentence.Capitalized(string.Join(", ", parts.Where(part => !string.IsNullOrWhiteSpace(part))));
    }

    /// <summary>What the card of the model in use says below its name: its service or its languages, and where it works.</summary>
    internal static string InUse(ModelEntry entry) => Detail(entry.Facts with { Model = entry.Facts.Model is null ? null : entry.Name, Size = null, Recommended = false });

    private static string? Languages(ModelFacts facts) => LanguageCount(facts.Languages, facts.Language);

    /// <summary>How many languages a model knows, or the name of the only one.</summary>
    internal static string? LanguageCount(int count, IReadOnlyList<string> codes) => LanguageCount(count, OnlyLanguage(count, codes));

    private static string? LanguageCount(int count, string? only) => count switch { 0 => null, 1 => only ?? Loc.T("one language"), _ => Loc.T("{0} languages", count) };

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

    /// <summary>
    /// The newer version that a row offers, or null. It stays while it is downloaded, and is not offered where the
    /// organization refuses downloads.
    /// </summary>
    internal static ModelNewerVersion? Newer(ModelState state, long? bytes, string? summary, string? refusal, bool runs, double? progress) =>
        bytes is not { } size || state is ModelState.Removing or ModelState.Refused or ModelState.Available or ModelState.Downloading ? null
        : runs ? new(size, Benefit(summary), true, progress) : refusal is null ? new(size, Benefit(summary)) : null;

    // The sentences of TypeWhisper's own plugins are translated. Any other stays as it is.
    private static string Benefit(string? summary) => summary switch
    {
        "Makes fewer mistakes, needs a little more memory." => Loc.T("Makes fewer mistakes, needs a little more memory."),
        "A little faster, needs less memory." => Loc.T("A little faster, needs less memory."),
        _ => summary ?? ""
    };

    /// <summary>The size of a download, such as “652 MB” or “2.4 GB”.</summary>
    internal static string Amount(long bytes) => bytes < Gigabyte ? Loc.T("{0} MB", Megabytes(Whole(bytes, 1e6))) : Loc.T("{0} GB", Gigabytes(Whole(bytes, 1e8)));

    /// <summary>How far a download is, in the unit of its size, such as “1.0 of 2.4 GB”.</summary>
    internal static string Amount(double? share, long bytes) => share is not { } part ? Amount(bytes)
        : bytes < Gigabyte ? Loc.T("{0} of {1} MB", Megabytes(part * bytes), Megabytes(Whole(bytes, 1e6))) : Loc.T("{0} of {1} GB", Gigabytes(part * bytes), Gigabytes(Whole(bytes, 1e8)));

    private const double Gigabyte = 1e9;
    // The size is rounded, as in the model list. What has arrived is rounded down, so it never runs ahead.
    private static double Whole(long bytes, double unit) => Math.Round(bytes / unit) * unit;
    private static string Megabytes(double bytes) => Math.Floor(bytes / 1e6).ToString("0", Culture);
    private static string Gigabytes(double bytes) => (Math.Floor(bytes / 1e8) / 10).ToString("0.0", Culture);
    private static System.Globalization.CultureInfo Culture => System.Globalization.CultureInfo.GetCultureInfo(Loc.Language);

    /// <summary>What a row says instead of a button.</summary>
    internal static string? State(ModelState state) => state switch
    {
        ModelState.InUse => Loc.T("In use"),
        ModelState.Loading => Loc.T("Getting ready…"),
        _ => null
    };
}
