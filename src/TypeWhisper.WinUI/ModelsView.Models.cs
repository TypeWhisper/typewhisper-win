using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What the rows are made of and what their buttons do.
internal sealed partial class ModelsView
{
    // The models on this PC that write, by plugin. Only the plugin itself knows those that are not downloaded.
    private readonly Dictionary<string, IReadOnlyList<LocalLlmModelState>> _localTextModels = [];
    private bool _readingTextModels, _readTextModelsAgain;
    // What the last attempt on a row ended with.
    private readonly Dictionary<string, string> _notes = [];
    // What the page says below the model in use. Busy: only until the running operation is over.
    private (string Text, bool Busy)? _told;
    // An attempt ended while the page was not shown.
    private bool _unseen;
    // The row whose model is just being loaded or removed for the user.
    private (string Key, ModelState State)? _working;
    private bool _canceled;
    private readonly ModelRemoval _removal = new();

    // Speech -----------------------------------------------------------------------------------

    private bool LoadsModel => _session.OverlayState.Phase == DictationPhase.LoadingModel;

    private PortableTranscriptionProvider? Registered(DictationProviderOption provider) => SpeechModels.Registered(_session, provider);

    private static ContentLocality LocalityOf(DictationProviderOption provider, PortableTranscriptionProvider? registered) => SpeechModels.LocalityOf(provider, registered);

    private List<ModelEntry> SpeechEntries()
    {
        var entries = new List<ModelEntry>();
        var refusal = LocalDictationSession.ModelDownloadRefusal();
        foreach (var provider in _session.DictationProviders)
        {
            if (provider.Id == "local")
            {
                var models = _session.Models;
                entries.AddRange(models.Models.Select(item =>
                {
                    var id = item.Model.Id;
                    var downloading = models.DownloadingModelId == id;
                    var state = downloading ? ModelState.Downloading : models.RemovingModelId == id ? ModelState.Removing
                        : !_session.UsesRegistryProvider && models.ActiveModelId == id ? ModelState.InUse
                        : !_session.UsesRegistryProvider && LoadsModel && _working is null && models.SavedModelId == id ? ModelState.Loading : (ModelState?)null;
                    return Speech(provider, ContentLocality.Local, item.Model, item.Downloaded, state, downloading ? models.Progress : null, false, refusal) with
                    { Downloaded = item.Downloaded, CanRemove = models.SupportsModelRemoval && item.Downloaded && models.CanRemoveModel(id) && models.UpdatingModelId != id }
                        is var entry ? entry with { Newer = Newer(entry, item.UpdateBytes, item.UpdateSummary, refusal) } : entry;
                }));
                continue;
            }
            var registered = Registered(provider);
            var locality = LocalityOf(provider, registered);
            if (registered is { ModelsAreLanguagePacks: false } && registered.ModelStates.Any(model => model.SupportsDownload))
            {
                var download = _session.RegistryModelDownload.State;
                entries.AddRange(registered.ModelStates.Select(model =>
                {
                    var busy = download.IsBusy && _session.ActiveRegistryModelDownload is { } active && active.SelectionId == model.SelectionId && active.ModelId == model.ModelId;
                    var selected = _session.IsRegistryModelSelected(model);
                    var state = busy ? download.IsRemoval ? ModelState.Removing : ModelState.Downloading
                        : selected && registered.Ready && (model.Downloaded || !model.SupportsDownload) ? LoadsModel && _working is null ? ModelState.Loading : ModelState.InUse : (ModelState?)null;
                    var info = registered.Models.FirstOrDefault(item => item.Id == model.ModelId) ?? new PluginModelInfo(model.ModelId, model.DisplayName) { SizeDescription = model.SizeDescription };
                    return Speech(provider, locality, info, model.Downloaded || !model.SupportsDownload, state, busy ? download.Progress : null,
                        model.Requirements.Any(item => item is { IsRequired: true, IsSatisfied: false }), refusal) with
                    { Downloaded = model.Downloaded || !model.SupportsDownload, CanRemove = model is { SupportsRemoval: true, Downloaded: true, RemovalBlockedReason: null } && !Updates(provider.PluginId, model.ModelId) }
                        is var entry ? entry with { Newer = Newer(entry, model.UpdateBytes, model.UpdateSummary, refusal) } : entry;
                }));
                continue;
            }
            // A service has one row, and so has a plugin whose models are language packs. Which of its models is used says the line below the name.
            var key = "speech:" + provider.Id;
            // The page names the model on top, so without a known one nothing is in use.
            var standing = ModelTexts.Standing(provider.Id == _session.ActiveProviderId, provider.SelectedModelId is { } used && provider.Models.Any(model => model.Ready && model.IsNamed(used)));
            entries.Add(new(key, provider.Id, provider.PluginId, null, PluginTexts.Name(provider.PluginId, provider.Name), provider.Name,
                new(true, locality, Model: provider.Ready && registered?.ModelsAreLanguagePacks != true ? provider.Models.FirstOrDefault(model => model.Id == provider.PreferredModelId)?.Name : null)
                    { Languages = provider.Ready && registered?.ModelsAreLanguagePacks == true ? 1 : 0, Language = provider.Ready && registered?.ModelsAreLanguagePacks == true ? PackLanguages(registered) : null },
                provider.Refusal is not null ? ModelState.Refused : _working is { } work && work.Key == key ? work.State : provider.Ready ? standing : Setup(provider.PluginId))
            { Note = provider.Refusal ?? _notes.GetValueOrDefault(key), UsedModelId = provider.PreferredModelId });
        }
        return entries;
    }

    private bool Updates(string pluginId, string modelId) => _session.UpdatingModel is { } update && update.PluginId == pluginId && update.ModelId == modelId;

    private ModelNewerVersion? Newer(ModelEntry entry, long? bytes, string? summary, string? refusal)
    {
        var download = _session.ModelUpdateDownload.State;
        return ModelTexts.Newer(entry.State, bytes, summary, refusal, download.IsBusy && Updates(entry.PluginId, entry.ModelId!), download.Progress);
    }

    // A newer version is downloaded beside everything else, so a dictation does not stand in its way.
    private bool CanUpdate(ModelEntry entry) => entry.Newer is { Runs: true } ? !_updateCanceled : _session.UpdatingModel is null;

    // Whether the running download of a newer version was asked to stop.
    private bool _updateCanceled;

    private async void ActOnNewer(ModelEntry entry)
    {
        if (entry.Newer is not { } newer || !CanUpdate(entry)) return;
        if (newer.Runs)
        {
            _updateCanceled = true;
            Refresh();
            await _session.ModelUpdateDownload.CancelAndDrainAsync();
            return;
        }
        _notes.Remove(entry.Key);
        string? error;
        try { error = await _session.UpdateModelAsync(new(entry.PluginId, entry.ModelId!, entry.Name, newer.Bytes)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("models.update.failed", ex); error = ModelTexts.Reason(ex); }
        finally { _updateCanceled = false; }
        if (error is not null)
        {
            _notes[entry.Key] = ModelTexts.Failure(error);
            _unseen = !IsLoaded || XamlRoot?.IsHostVisible == false;
        }
        if (IsLoaded) Refresh();
    }

    private string? PackLanguages(PortableTranscriptionProvider provider) =>
        LivePortableModelSettings.SpokenLanguages(_session, provider) is { Count: > 0 } languages ? string.Join(", ", languages.Select(SpokenLanguageEditor.LanguageName)) : null;

    private string SpeechName(DictationProviderOption provider, string id, string name) => SpeechModels.Name(_session, provider, id, name);

    private ModelEntry Speech(DictationProviderOption provider, ContentLocality locality, PluginModelInfo model, bool downloaded, ModelState? state, double? progress, bool requires, string? downloadRefusal)
    {
        var key = "speech:" + provider.Id + ":" + model.Id;
        var refusal = provider.Refusal ?? (state is null && !downloaded ? downloadRefusal : null);
        return new(key, provider.Id, provider.PluginId, model.Id, SpeechName(provider, model.Id, model.DisplayName), provider.Name,
            new(true, locality, model.LanguageCount, model.SizeDescription, model.IsRecommended && Speaks(model)) { Language = ModelTexts.OnlyLanguage(model.LanguageCount, model.LanguageCodes) },
            refusal is not null ? ModelState.Refused : state ?? (_working is { } work && work.Key == key ? work.State
                : !provider.Enabled || !downloaded && requires ? ModelState.NeedsSetup : downloaded ? ModelState.Ready : ModelState.Available))
        { Progress = progress, Note = refusal ?? _notes.GetValueOrDefault(key), SmallerModelId = SpeechModels.SmallerOf(_session, provider, model.Id, model.DisplayName), OneOf = SpeechModels.OneOf(_session, provider, model.Id, model.DisplayName) };
    }

    // A plugin for one language recommends its model to everybody, which only helps those who speak it.
    private static bool Speaks(PluginModelInfo model) => model.LanguageCodes.Count == 0 ? model.LanguageCount != 1
        : model.LanguageCodes.Any(code => code.Split('-')[0].Equals(Loc.Language.Split('-')[0], StringComparison.OrdinalIgnoreCase));

    private ModelState Setup(string pluginId) => _session.PluginRuntime.Snapshot().FirstOrDefault(state => state.PluginId == pluginId) is { HasApiKeySettings: true, ApiKeyConfigured: false }
        ? ModelState.NeedsKey : ModelState.NeedsSetup;

    private string? SpeechLock() => LocalDictationSession.TranscriptionSelectionLocked ? _session.SelectionLockReason() ?? Loc.T("Managed by your organization") : null;

    private IReadOnlyList<string> SpokenLanguages => _session.AcceptsLanguageHints ? _session.SelectedLanguages : _session.Language == "auto" ? [] : [_session.Language];

    // The provider that hears the user and what its model is called, or nothing while none is ready.
    internal static (DictationProviderOption? Provider, string? Model) SpeechInUse(LocalDictationSession session)
    {
        var provider = session.IsReady ? session.DictationProviders.FirstOrDefault(item => item.Id == session.ActiveProviderId) : null;
        return provider is not null && session.ActiveModelId is { } active && provider.Models.FirstOrDefault(item => item.IsNamed(active))?.Name is { } model
            ? (provider, Full(SpeechModels.Name(session, provider, active, model), PluginTexts.Name(provider.PluginId, provider.Name), provider.Cloud)) : (provider, null);
    }

    // A model of a service is known by the service as well.
    internal static string Full(string model, string provider, bool cloud) => !cloud || model.Contains(provider, StringComparison.OrdinalIgnoreCase) ? model : Loc.T("{0} from {1}", model, provider);

    // Text -------------------------------------------------------------------------------------

    private WorkflowLlmSelection? ReadDefault() => TextModels.ReadDefault(_session);

    // Also those that are not downloaded, because the list shows them.
    private IReadOnlyList<LocalLlmModelState>? Asked(string pluginId) => _localTextModels.GetValueOrDefault(pluginId);

    private string TextName(PortableLlmProvider provider, string id, string name) => TextModels.Name(provider, id, name, Asked(provider.PluginId));

    private static bool Offers(PortableLlmProvider provider, string modelId) => TextModels.Offers(provider, modelId);

    // Why the chosen model does not write.
    private string? TextIssue() => _working is null ? TextModels.Issue(_session, Asked) : null;

    private List<ModelEntry> TextEntries()
    {
        var entries = new List<ModelEntry>();
        var chosen = ReadDefault();
        var refusal = LocalDictationSession.ModelDownloadRefusal();
        var download = _session.LocalLlmDownload.State;
        var load = _session.LocalLlmLoad is { Loading: true } running ? running : null;
        foreach (var provider in _session.LlmProviders)
        {
            var refused = _session.PluginRuntime.LlmRefusal(provider.SelectionId);
            var isChosen = chosen?.Provider == provider.SelectionId;
            if (provider.ManagesLocalModels)
            {
                // Until the plugin has been asked, the models it has on this PC are known.
                var models = _localTextModels.GetValueOrDefault(provider.PluginId) ?? [.. provider.Models.Select(model => new LocalLlmModelState(model, true, true)),
                    .. provider.LoadableModels.Select(model => new LocalLlmModelState(model, true, false))];
                entries.AddRange(models.Select(item =>
                {
                    var model = item.Model;
                    var key = "text:" + provider.SelectionId + ":" + model.Id;
                    var downloading = download.IsBusy && ModelTexts.Downloads(_session.LocalLlmDownloadPluginId, _session.LocalLlmDownloadModelId, provider.PluginId, model.Id);
                    var here = item.Downloaded || provider.Models.Concat(provider.LoadableModels).Any(known => known.Id == model.Id);
                    var why = refused ?? (here || downloading ? null : refusal);
                    return new ModelEntry(key, provider.SelectionId, provider.PluginId, model.Id, TextName(provider, model.Id, model.DisplayName), provider.Name,
                        new(false, provider.Locality, 0, model.SizeDescription, model.IsRecommended),
                        why is not null ? ModelState.Refused : downloading ? ModelState.Downloading
                            : _working is { } work && work.Key == key ? work.State : load?.PluginId == provider.PluginId && load.ModelId == model.Id ? ModelState.Loading
                            : !here ? ModelState.Available : ModelTexts.Standing(isChosen && chosen!.Model == model.Id, Offers(provider, model.Id)))
                    { Progress = downloading ? download.Progress : null, Note = why ?? _notes.GetValueOrDefault(key), Downloaded = here, CanRemove = here };
                }));
                continue;
            }
            var row = "text:" + provider.SelectionId;
            var writes = isChosen && Offers(provider, chosen!.Model);
            entries.Add(new(row, provider.SelectionId, provider.PluginId, null, PluginTexts.Name(provider.PluginId, provider.Name), provider.Name,
                new(false, provider.Locality, Model: writes ? provider.Models.First(model => model.Id == chosen!.Model).DisplayName : null),
                refused is not null ? ModelState.Refused : !provider.Ready ? Setup(provider.PluginId) : ModelTexts.Standing(isChosen, writes))
            { Note = refused ?? _notes.GetValueOrDefault(row) });
        }
        return entries;
    }

    // The plugin answers only while it neither downloads nor loads, so what it said last stays until then.
    private async void ReadTextModels()
    {
        if (!IsLoaded) return;
        if (_readingTextModels) { _readTextModelsAgain = true; return; }
        _readingTextModels = true;
        try
        {
            do
            {
                _readTextModelsAgain = false;
                foreach (var provider in _session.LlmProviders.Where(provider => provider.ManagesLocalModels).DistinctBy(provider => provider.PluginId).ToArray())
                {
                    if (_session.LocalLlmDownload.State.IsBusy || _session.LocalLlmLoad is { Loading: true }) return;
                    try
                    {
                        _localTextModels[provider.PluginId] = await _session.PluginRuntime.UseConfigurationAsync(provider.PluginId,
                            (plugin, _) => Task.FromResult<IReadOnlyList<LocalLlmModelState>>((plugin as ILocalLlmModelManagement)?.LocalModels.ToArray() ?? []), CancellationToken.None, refreshCapabilities: false);
                    }
                    catch (OperationCanceledException) { }
                    // A plugin that was just turned off or removed. The next change reads again.
                    catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("models.text.read-failed", ex); }
                }
                if (!IsLoaded) return;
                Refresh();
            } while (_readTextModelsAgain);
        }
        finally { _readingTextModels = false; }
    }

    // Buttons ----------------------------------------------------------------------------------

    private bool CanAct(ModelEntry entry) => entry.State switch
    {
        ModelState.Downloading or ModelState.Removing => !_canceled,
        ModelState.NeedsKey or ModelState.NeedsSetup => true,
        ModelState.Ready when Locked(entry) => false,
        ModelState.Ready or ModelState.Available => CanStart,
        _ => false
    };

    // Whether the organization decides which model is used.
    private bool Locked(ModelEntry entry) => entry.Facts.Speech ? LocalDictationSession.TranscriptionSelectionLocked : _session.WorkflowDefaults.Managed;

    private Choice[] Choices(ModelEntry entry) => entry.Facts.Speech ? SpeechChoices(entry.ProviderId) : TextChoices(entry.ProviderId);

    private bool CanStart => _working is null && CanChange(_session);

    // Whether nothing runs that a change of the model would disturb.
    internal static bool CanChange(LocalDictationSession session) => !session.Models.Busy && !session.RegistryModelDownload.State.IsBusy && !session.LocalLlmDownload.State.IsBusy
        && session.LocalLlmLoad is not { Loading: true } && session.CanStartPluginSettingsAction;

    private void Act(Row row)
    {
        var entry = row.Entry;
        if (!CanAct(entry))
        {
            // Something started since the button was drawn.
            if (entry.State is ModelState.Ready or ModelState.Available && !CanStart) Say(entry, Busy(entry.State));
            return;
        }
        switch (entry.State)
        {
            case ModelState.Downloading or ModelState.Removing: Cancel(entry); break;
            case ModelState.NeedsKey or ModelState.NeedsSetup: PluginRequested?.Invoke(entry.PluginId); break;
            case ModelState.Available: Download(entry); break;
            case ModelState.Ready when entry.ModelId is not null: Use(entry, entry.ModelId); break;
            case ModelState.Ready:
                var models = Choices(entry);
                if (models.Length == 0) { Say(entry, Loc.T("Complete provider configuration before selecting a model.")); break; }
                if (models.Length == 1) { Use(models[0]); break; }
                Pick(entry.Name, models, "", Use).OpenAt(row.ActionButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }, row.ByKeyboard);
                break;
        }
    }

    private IEnumerable<EntryActionMenu.Action> MenuOf(ModelEntry entry)
    {
        // A service has one row, so another model of it is chosen here.
        if (entry is { ModelId: null, State: ModelState.InUse } && Locked(entry) is false && Choices(entry) is { Length: > 1 } models)
            yield return new(Loc.T("Choose another model…"), () => Pick(entry.Name, models, Id(entry.Facts.Speech, entry.ProviderId, entry.UsedModelId ?? ""), Use).OpenAt(_inUse, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }, true), CanStart);
        yield return new(Loc.T("Settings of {0}", PluginTexts.Name(entry.PluginId, entry.Provider)), () => PluginRequested?.Invoke(entry.PluginId));
        if (entry.CanRemove) yield return new(Loc.T("Remove from this PC…"), () => Remove(entry), CanStart);
    }

    internal static string Busy(ModelState state) => state switch
    {
        ModelState.Available => Loc.T("Finish dictation and model operations before downloading a model."),
        ModelState.Removing => Loc.T("Finish dictation and model operations before removing a model."),
        _ => Loc.T("Finish dictation and model operations before selecting a model.")
    };

    private void Say(ModelEntry entry, string text) { _notes[entry.Key] = text; Refresh(); }
    private void Tell(string text) { _told = (text, false); Refresh(); }

    private async void Use(ModelEntry entry, string modelId) =>
        await RunAsync(entry, ModelState.Loading, () => entry.Facts.Speech ? UseSpeechAsync(entry.ProviderId, modelId) : UseTextAsync(entry.ProviderId, modelId));

    private void Use(Choice choice)
    {
        var (speech, provider, model) = Parts(choice.Id);
        var entry = (speech ? SpeechEntries() : TextEntries()).FirstOrDefault(item => item.ProviderId == provider && (item.ModelId is null || item.ModelId == model));
        if (entry is not null) Use(entry, model);
        else Tell(Loc.T("This model is no longer available. Refresh its provider settings."));
    }

    private async Task RunAsync(ModelEntry entry, ModelState state, Func<Task<string?>> action)
    {
        if (_working is not null) { Say(entry, Busy(state)); return; }
        _working = (entry.Key, state);
        _notes.Clear(); _told = null;
        if (IsLoaded) Refresh();
        string? error;
        try { error = await action(); }
        catch (OperationCanceledException) { error = ModelTexts.Stopped(state, entry.Name); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("models.action.failed", ex); error = ModelTexts.Reason(ex); }
        finally { _working = null; }
        if (ModelTexts.Note(error, _canceled, state) is { } note)
        {
            _notes[entry.Key] = note;
            _unseen = !IsLoaded || XamlRoot?.IsHostVisible == false;
        }
        _canceled = false;
        if (!IsLoaded) return;
        Refresh();
        ReadTextModels();
    }

    private Task<string?> UseSpeechAsync(string providerId, string modelId) => SpeechModels.UseAsync(_session, providerId, modelId);

    private async Task<string?> UseTextAsync(string selectionId, string modelId)
    {
        var provider = _session.LlmProviders.FirstOrDefault(item => item.SelectionId == selectionId);
        if (provider is null) return Loc.T("This model is no longer available. Refresh its provider settings.");
        if (provider.ManagesLocalModels && provider.Models.All(model => model.Id != modelId))
        {
            var name = TextName(provider, modelId, NameOf(provider, modelId));
            var before = _session.LocalLlmLoad;
            try { await _session.LoadLocalLlmModelAsync(provider.PluginId, modelId, name, CancellationToken.None); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppDiagnostics.WriteFailure("models.text.load-failed", ex);
                // A load that was refused leaves the result of the one before it.
                return ReferenceEquals(before, _session.LocalLlmLoad) ? ModelTexts.Reason(ex) : NotLoaded(provider.PluginId, modelId, name);
            }
        }
        return SaveDefault(selectionId, modelId);
    }

    private string? NotLoaded(string pluginId, string modelId, string name) =>
        ModelTexts.NotLoaded(pluginId, modelId, name, _session.LocalLlmLoad is { } load ? (load.PluginId, load.ModelId, load.Loaded, load.Message) : null);

    private string NameOf(PortableLlmProvider provider, string modelId) => TextModels.Known(provider, Asked(provider.PluginId)).FirstOrDefault(model => model.Id == modelId)?.DisplayName ?? modelId;

    private string? SaveDefault(string selectionId, string modelId)
    {
        try { _session.WorkflowDefaults.Save(new(selectionId, modelId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppDiagnostics.WriteFailure("models.text.save-failed", ex);
            return Loc.T("Your choice could not be saved. Try again.");
        }
        DefaultsSaved?.Invoke();
        return null;
    }

    // The first model is used as soon as it is there. Later ones wait until the user chooses them.
    private async void Download(ModelEntry entry)
    {
        var modelId = entry.ModelId!;
        // The download itself reports where it is; until then the row says that something happens.
        await RunAsync(entry, ModelState.Loading, async () =>
        {
            if (!entry.Facts.Speech)
            {
                var first = ReadDefault() is null && !_session.WorkflowDefaults.Managed;
                var load = ModelTexts.LoadsAfterDownload(modelId, _session.LlmProviders.Where(provider => provider.PluginId == entry.PluginId && provider.ManagesLocalModels).SelectMany(provider => provider.Models).Select(model => model.Id));
                await _session.DownloadLocalLlmModelAsync(entry.PluginId, modelId, entry.Name, load);
                if (!_session.LocalLlmDownload.State.Succeeded) return _session.LocalLlmDownload.State.Message;
                if (!load) return null;
                // The download loads the model as well, and keeps to itself when that fails.
                if (NotLoaded(entry.PluginId, modelId, entry.Name) is { } reason) return reason;
                return first && !_canceled && _session.LlmProviders.Any(provider => provider.SelectionId == entry.ProviderId && provider.Models.Any(model => model.Id == modelId))
                    ? SaveDefault(entry.ProviderId, modelId) : null;
            }
            var none = !_session.IsReady && !LocalDictationSession.TranscriptionSelectionLocked;
            string? error;
            if (entry.ProviderId == "local")
            {
                await _session.Models.DownloadAsync(modelId);
                // Without an error and without the model, something else stopped the download.
                error = _session.Models.Error ?? (_session.Models.Models.Any(item => item.Model.Id == modelId && item.Downloaded) ? null : _session.Models.Feedback ?? "");
            }
            else
            {
                var model = _session.PluginRuntime.TranscriptionProviders.Where(provider => provider.PluginId == entry.PluginId).SelectMany(provider => provider.ModelStates).FirstOrDefault(model => model.ModelId == modelId);
                if (model is null) return Loc.T("This model is no longer available. Refresh its provider settings.");
                error = await _session.DownloadRegistryModelAsync(model);
            }
            return error is null && none && !_canceled ? await UseSpeechAsync(entry.ProviderId, modelId) : error;
        });
    }

    /// <summary>Downloads a model again after that failed, without the page having to be open. Says whether it began.</summary>
    internal bool DownloadAgain(string pluginId, string modelId, string name, bool speech)
    {
        if (!CanStart) return false;
        var again = (speech ? SpeechEntries() : TextEntries()).FirstOrDefault(entry => entry.PluginId == pluginId && entry.ModelId == modelId);
        // A plugin says which text models it could download only after this page asked it. The download can come from its settings.
        if (again is null && !speech && LocalDictationSession.ModelDownloadRefusal() is null && _session.LlmProviders.FirstOrDefault(item => item.PluginId == pluginId && item.ManagesLocalModels) is { } provider
            && _session.PluginRuntime.LlmRefusal(provider.SelectionId) is null)
            again = new("text:" + provider.SelectionId + ":" + modelId, provider.SelectionId, pluginId, modelId, name, provider.Name, new(false, provider.Locality), ModelState.Available);
        if (again is not { State: ModelState.Available }) return false;
        Download(again);
        return true;
    }

    private async void Cancel(ModelEntry entry)
    {
        // The one that waits for the operation reads this; without one, there is nobody to hide a message from.
        _canceled = _working is not null;
        Refresh();
        try
        {
            if (!entry.Facts.Speech && entry.State == ModelState.Removing) _removal.Cancel();
            else if (!entry.Facts.Speech) await _session.LocalLlmDownload.CancelAndDrainAsync();
            else if (entry.ProviderId == "local" && entry.State == ModelState.Downloading) _session.Models.CancelDownload();
            else await _session.CancelRegistryModelDownloadAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("models.cancel.failed", ex); }
        if (IsLoaded) Refresh();
    }

    private async void Remove(ModelEntry entry)
    {
        var modelId = entry.ModelId!;
        var generation = _session.Models.Generation;
        if (!CanStart) { Say(entry, Busy(ModelState.Removing)); return; }
        if (!await Dialogs.ConfirmAsync(this, Loc.T("Remove {0}?", entry.Name), entry.State == ModelState.InUse
                ? Loc.T("You use this model right now. Without it you have to choose another one. You can download it again later.")
                : Loc.T("Its files are deleted from this PC. You can download it again later."), Loc.T("Remove model"), destructive: true) || !IsLoaded) return;
        // A recording can start while the question is open.
        if (!CanStart) { Say(entry, Busy(ModelState.Removing)); return; }
        await RunAsync(entry, ModelState.Removing, async () =>
        {
            if (!entry.Facts.Speech) return await RemoveTextAsync(entry.PluginId, modelId);
            if (entry.ProviderId == "local")
            {
                var error = await _session.RemoveLocalModelAsync(modelId, generation);
                // It failed instead of stopping.
                if (error is not null && _session.Models.Error is not null) _canceled = false;
                return error;
            }
            var model = _session.PluginRuntime.TranscriptionProviders.Where(provider => provider.PluginId == entry.PluginId).SelectMany(provider => provider.ModelStates).FirstOrDefault(model => model.ModelId == modelId);
            return model is null ? Loc.T("This model is no longer available. Refresh its provider settings.") : await _session.RemoveRegistryModelAsync(model);
        });
    }

    private async Task<string?> RemoveTextAsync(string pluginId, string modelId)
    {
        // A recording needs the plugin more than the removal does.
        _session.RecordingStarting += _removal.Cancel;
        try { await _removal.RunAsync(ct => _session.PluginRuntime.RemoveLocalLlmModelAsync(pluginId, modelId, ct)); return null; }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            AppDiagnostics.WriteFailure("models.text.remove-failed", ex);
            // It failed instead of stopping, and the user should know that some files may be gone.
            _canceled = false;
            return Loc.T("The model could not be removed. Refresh model status; some files may have been removed.");
        }
        finally { _session.RecordingStarting -= _removal.Cancel; }
    }

    // Choices ----------------------------------------------------------------------------------

    private static string Id(bool speech, string provider, string model) => speech ? SpeechModels.Id(provider, model) : "t\n" + provider + "\n" + model;
    private static (bool Speech, string Provider, string Model) Parts(string id) => id.Split('\n', 3) is [var kind, var provider, var model] ? (kind == "s", provider, model) : default;

    private Choice[] SpeechChoices(string? providerId = null) => SpeechModels.Choices(_session, providerId);

    private Choice[] TextChoices(string? providerId = null) => [.. _session.LlmProviders.Where(provider => (provider.Ready || provider.LoadableModels.Count > 0)
            && (providerId is null || provider.SelectionId == providerId) && _session.PluginRuntime.LlmRefusal(provider.SelectionId) is null)
        .SelectMany(provider => provider.Models.Concat(provider.LoadableModels).DistinctBy(model => model.Id).Select(model => new Choice(Id(false, provider.SelectionId, model.Id), TextName(provider, model.Id, model.DisplayName),
            providerId is null ? PluginTexts.Name(provider.PluginId, provider.Name) + ", " + SpeechModels.PlaceName(provider.Locality) : "") { PluginId = providerId is null ? provider.PluginId : null }))];

    private static ChoicePicker Pick(string heading, IReadOnlyList<Choice> choices, string selected, Action<Choice> chosen)
    {
        var picker = new ChoicePicker();
        picker.Configure(heading, "chip", heading);
        picker.SetOptions(choices, selected);
        picker.SelectionChanged += id => { if (choices.FirstOrDefault(choice => choice.Id == id) is { } choice) chosen(choice); };
        return picker;
    }
}
