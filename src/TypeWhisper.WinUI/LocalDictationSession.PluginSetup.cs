using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    internal async Task<string?> InstallSetupPluginAsync(IProgress<PluginInstallationProgress> progress, CancellationToken ct)
    {
        if (!CanChangeProvider || Packages.Updates.Busy || !await _gate.WaitAsync(0, ct))
            return Loc.T("Finish the current operation before installing the plugin.");
        try
        {
            SetStatus(Loc.T("Installing NVIDIA Parakeet…"), DictationPhase.Configuring);
            if (!Packages.Store.IsInstalled(LocalTranscriptionPlugin.PluginId))
            {
                var entries = await Packages.Catalog.FetchAsync(ct);
                var entry = entries.SingleOrDefault(item => item.Id == LocalTranscriptionPlugin.PluginId
                    && item.Supports(LocalCtcVocabulary.HostVersion, PortablePluginCatalog.Architecture));
                if (entry is null) return Loc.T("No compatible NVIDIA Parakeet plugin is available. Please try again later.");
                if (await Packages.Store.InstallInBackgroundAsync(entry, progress, ct))
                    return Loc.T("Restart TypeWhisper to finish installing the plugin.");
            }
            ct.ThrowIfCancellationRequested();
            if (_disposed) return Loc.T("The application is shutting down.");
            await _transcriptionPlugin.SetEnabledAsync(true);
            progress.Report(new(Loc.T("Preparing dictionary boosting…")));
            var vocabularyError = await FollowPluginWithBoostingAsync(ct);
            LocalPluginError = Models.Error ?? vocabularyError;
            return LocalPluginError;
        }
        catch (OperationCanceledException) { return Loc.T("Plugin installation cancelled. You can retry at any time."); }
        catch (DownloadStalledException) { return Loc.T("The download stopped because no more data arrived. Check your internet connection and try again."); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return Loc.T("Could not install the plugin: {0}", TypeWhisper.Presentation.DownloadFailure.PluginText(ex)); }
        finally
        {
            SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose and download a model to start dictating."), DictationPhase.Idle);
            _gate.Release();
        }
    }

    // Runs with the gate held, which dictation needs, so the files and the model of the boosting follow beside it.
    private async Task<string?> FollowPluginWithBoostingAsync(CancellationToken ct = default)
    {
        var error = await CtcVocabulary.FollowPluginAsync(Models.Enabled && CtcAllowed, ct);
        if (!CtcVocabulary.Preparation.IsCompleted) _ = ReportBoostingAsync(CtcVocabulary.Preparation);
        return error;
    }

    private async Task ReportBoostingAsync(Task preparation)
    {
        await preparation;
        // Turned off meanwhile, it has nothing to report.
        if (_disposed || !Models.Enabled || CtcVocabulary.Error is not { } error) return;
        LocalPluginError ??= error;
        Changed?.Invoke();
    }
}
