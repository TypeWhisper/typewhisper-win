using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What goes on while the user does something else, for the bar at the bottom of the large window.
internal sealed partial class LocalDictationSession
{
    /// <summary>Downloads, models that load, file transcriptions and speaker recognitions that run or just ended.</summary>
    internal OngoingWork Ongoing { get; } = new();
    /// <summary>Whether a dictation or the recorder records.</summary>
    internal bool IsCapturing => RecorderRuns || _recorderReserved || _audio.IsRecording;
    /// <summary>Downloads a model again, given its plugin, its ID, its name and whether it hears the user. Says whether that began.</summary>
    internal Func<string, string, string, bool, bool>? DownloadAgain { get; set; }

    // The downloads say themselves how far they are, whoever started them: the models page, the settings of a plugin, setup or the API.
    private void FollowDownloads()
    {
        Follow(RegistryModelDownload, () => ActiveRegistryModelDownload is { } model
            ? Download(model.PluginId, model.ModelId, SpeechName(provider => provider.PluginId == model.PluginId, model.ModelId, model.DisplayName), true, () => _ = CancelRegistryModelDownloadAsync()) : null);
        Follow(ModelUpdateDownload, () => UpdatingModel is { } update
            ? (new(OngoingWorkKind.Download, ModelKey(update.PluginId, update.ModelId), Loc.T("Updating {0}", update.Name), ["Models"])
                { Stop = () => _ = ModelUpdateDownload.CancelAndDrainAsync(), Retry = () => Began(UpdateModelAsync(update)) }, update.Name) : null);
        Follow(LocalLlmDownload, () => LocalLlmDownloadPluginId is { } plugin && LocalLlmDownloadModelId is { } model
            ? Download(plugin, model, LocalLlmDownloadModelName ?? model, false, () => _ = LocalLlmDownload.CancelAndDrainAsync()) : null);
        Follow(SpeakerModelDownload, () => SpeakerModel is { } speakers
            ? (new(OngoingWorkKind.Download, ModelKey(speakers.PluginId, speakers.ProviderId), Loc.T("Downloading {0}", SpeakerModelName(speakers)), ["Recorder", SettingsPlaces.PluginPage(speakers.PluginId)])
                { Stop = () => _ = SpeakerModelDownload.CancelAndDrainAsync(), Retry = () => DownloadSpeakerModelAgain(speakers.ProviderId) }, SpeakerModelName(speakers)) : null);

        Models.LoadStarting = (id, device) =>
        {
            var name = SpeechName(provider => provider.Id == "local", id, Models.Models.FirstOrDefault(item => item.Model.Id == id)?.Model.DisplayName ?? id);
            return Prepare(LocalTranscriptionPlugin.PluginId, id, name, device ? null : "local", device ? Loc.T("The processing device was not changed") : null);
        };

        var sync = new Lock();
        (string Id, string Name, OngoingWork.Operation Operation)? local = null;
        Models.Changed += () =>
        {
            lock (sync)
            {
                var id = Models.DownloadingModelId;
                if (local is { } ended && ended.Id != id)
                {
                    local = null;
                    if (Models.Error is { } error) ended.Operation.Fail(Loc.T("Download failed"), ended.Name + ": " + error);
                    else if (Models.Models.Any(item => item.Model.Id == ended.Id && item.Downloaded)) Downloaded(ended.Operation, ended.Name);
                    else ended.Operation.End();
                }
                if (id is null) return;
                if (local is null)
                {
                    var name = SpeechName(provider => provider.Id == "local", id, Models.Models.FirstOrDefault(item => item.Model.Id == id)?.Model.DisplayName ?? id);
                    local = (id, name, Ongoing.Begin(Download(LocalTranscriptionPlugin.PluginId, id, name, true, Models.CancelDownload).Start));
                }
                local?.Operation.Report(Models.Progress);
            }
        };
    }

    private void Follow(ModelDownloadController download, Func<(OngoingWorkStart Start, string Name)?> begin)
    {
        var sync = new Lock();
        (OngoingWork.Operation Operation, string Name)? running = null;
        download.Changed += () =>
        {
            lock (sync)
            {
                var state = download.State;
                if (state is { IsBusy: true, IsRemoval: false })
                {
                    if (running is null && begin() is { } started) running = (Ongoing.Begin(started.Start), started.Name);
                    running?.Operation.Report(state.Progress);
                }
                else if (running is { } ended)
                {
                    running = null;
                    if (state.Succeeded) Downloaded(ended.Operation, ended.Name);
                    else if (state.Canceled) ended.Operation.End();
                    else ended.Operation.Fail(Loc.T("Download failed"), ended.Name + ": " + state.Message);
                }
            }
        };
    }

    private (OngoingWorkStart Start, string Name) Download(string pluginId, string modelId, string name, bool speech, Action stop) =>
        (new(OngoingWorkKind.Download, ModelKey(pluginId, modelId), Loc.T("Downloading {0}", name), [speech ? "Models" : SettingsPlaces.TextModels, SettingsPlaces.PluginPage(pluginId), SettingsPlaces.Setup])
        { Stop = stop, Retry = () => DownloadAgain?.Invoke(pluginId, modelId, name, speech) == true }, name);

    // Most models load right after their download, and that stays the same bar. Only when nothing follows, it is ready.
    private static async void Downloaded(OngoingWork.Operation download, string name)
    {
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        download.Succeed(Loc.T("{0} is ready", name));
    }

    // A model that loads. No engine says how far it is, so there is no share.
    // providerId: Chosen again to retry, or null when that would do something else.
    private Action<Exception?> Prepare(string pluginId, string modelId, string name, string? providerId, string? failure = null)
    {
        var work = Ongoing.Begin(new(OngoingWorkKind.Preparation, ModelKey(pluginId, modelId), Loc.T("Preparing {0}", name), ["Models", SettingsPlaces.PluginPage(pluginId), SettingsPlaces.Setup])
        { Retry = providerId is null ? null : () => Began(SelectProviderModelAsync(providerId, modelId)) });
        return error => Prepared(work, name, error, failure);
    }

    // What an engine says itself can hold private data. The page and the support report keep it.
    private static void Prepared(OngoingWork.Operation work, string name, Exception? error, string? failure = null)
    {
        if (error is null) work.Succeed(Loc.T("{0} is ready", name));
        else if (error is OperationCanceledException) work.End();
        else work.Fail(failure ?? Loc.T("{0} could not be loaded", name), ModelTexts.NotStarted(error, name));
    }

    // What is refused says so at once.
    private static bool Began(Task<string?> selection) => !selection.IsCompletedSuccessfully || selection.Result is null;

    private static string SpeakerModelName(PluginHost.PortableDiarizationProvider provider) => provider.Model?.DisplayName ?? provider.Name;

    private static string ModelKey(string pluginId, string modelId) => "model:" + pluginId + ":" + modelId;

    private string SpeechName(Func<DictationProviderOption, bool> of, string id, string name) =>
        DictationProviders.FirstOrDefault(of) is { } provider ? SpeechModels.Name(this, provider, id, name) : name;

    private readonly HashSet<string> _speakerRuns = [];

    /// <summary>Finds out who speaks. The bar can stop that, and the text stays as it is.</summary>
    internal async Task<PluginDiarizationResult> DiarizeAsync(string providerId, PluginDiarizationRequest request, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Another attempt takes the place of the one before, but not of one that still runs and can be stopped there.
        var key = "speakers:" + request.AudioPath;
        lock (_speakerRuns) while (!_speakerRuns.Add(key)) key += "+";
        // The history and the recordings show the speakers of an entry and how far their recognition is.
        var work = Ongoing.Begin(new(OngoingWorkKind.Speakers, key, Loc.T("Recognizing speakers"), ["Home", "Recorder"]) { Stop = stop.Cancel });
        try
        {
            var result = await PluginRuntime.DiarizeAsync(providerId, request, new Reported(value =>
            {
                progress?.Report(value);
                // Many plugins only say when they begin and end, which is no share.
                if (value is > 0 and < 1) work.Report(value);
            }), stop.Token).ConfigureAwait(false);
            work.Succeed(Loc.T("The speakers are ready"));
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            work.End();
            if (cancellationToken.IsCancellationRequested) throw;
            // Whoever asked did not stop it and needs a reason to show.
            throw new InvalidOperationException(Loc.T("The speaker recognition was stopped. The text is unchanged."));
        }
        catch (Exception ex)
        {
            work.Fail(Loc.T("The speakers were not recognized"), ex is InvalidOperationException or Core.Models.ManagedPolicyDeniedException ? ex.Message : null);
            throw;
        }
        finally { lock (_speakerRuns) _speakerRuns.Remove(key); }
    }

    private sealed class Reported(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
