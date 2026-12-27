using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What goes on while the user does something else, for the bar at the bottom of the large window.
internal sealed partial class LocalDictationSession
{
    /// <summary>Downloads, file transcriptions and speaker recognitions that run or just ended.</summary>
    internal OngoingWork Ongoing { get; } = new();
    /// <summary>Whether a dictation or the recorder records.</summary>
    internal bool IsCapturing => _recorderReserved || _audio.IsRecording;
    /// <summary>Downloads a model again, given its plugin, its ID, its name and whether it hears the user. Says whether that began.</summary>
    internal Func<string, string, string, bool, bool>? DownloadAgain { get; set; }

    // The downloads say themselves how far they are, whoever started them: the models page, the settings of a plugin, setup or the API.
    private void FollowDownloads()
    {
        Follow(RegistryModelDownload, () => ActiveRegistryModelDownload is { } model
            ? Download(model.PluginId, model.ModelId, SpeechName(provider => provider.PluginId == model.PluginId, model.ModelId, model.DisplayName), true, () => _ = CancelRegistryModelDownloadAsync()) : null);
        Follow(LocalLlmDownload, () => LocalLlmDownloadPluginId is { } plugin && LocalLlmDownloadModelId is { } model
            ? Download(plugin, model, LocalLlmDownloadModelName ?? model, false, () => _ = LocalLlmDownload.CancelAndDrainAsync()) : null);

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
                    else if (Models.Models.Any(item => item.Model.Id == ended.Id && item.Downloaded)) ended.Operation.Succeed(Loc.T("{0} is ready", ended.Name));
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
                    if (state.Succeeded) ended.Operation.Succeed(Loc.T("{0} is ready", ended.Name));
                    else if (state.Canceled) ended.Operation.End();
                    else ended.Operation.Fail(Loc.T("Download failed"), ended.Name + ": " + state.Message);
                }
            }
        };
    }

    private (OngoingWorkStart Start, string Name) Download(string pluginId, string modelId, string name, bool speech, Action stop) =>
        (new(OngoingWorkKind.Download, "model:" + pluginId + ":" + modelId, Loc.T("Downloading {0}", name), [speech ? "Models" : SettingsPlaces.TextModels, SettingsPlaces.PluginPage(pluginId), SettingsPlaces.Setup])
        { Stop = stop, Retry = () => DownloadAgain?.Invoke(pluginId, modelId, name, speech) == true }, name);

    private string SpeechName(Func<DictationProviderOption, bool> of, string id, string name) =>
        DictationProviders.FirstOrDefault(of) is { } provider ? SpeechModels.Name(this, provider, id, name) : name;

    /// <summary>Finds out who speaks. The bar can stop that, and the text stays as it is.</summary>
    internal async Task<PluginDiarizationResult> DiarizeAsync(string providerId, PluginDiarizationRequest request, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The history shows the speakers of an entry and how far their recognition is.
        var work = Ongoing.Begin(new(OngoingWorkKind.Speakers, "speakers:" + request.AudioPath, Loc.T("Recognizing speakers"), ["Home"]) { Stop = stop.Cancel });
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
    }

    private sealed class Reported(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
