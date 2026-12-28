using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Telling speakers apart needs a plugin and its model. The switch for it gets both.
internal sealed partial class LocalDictationSession
{
    /// <summary>The plugin that tells speakers apart on this PC.</summary>
    internal const string SpeakerPluginId = "com.typewhisper.nemotron-diarization";
    /// <summary>What the plugin and its model take together. Without the plugin nobody else can say it.</summary>
    internal const string SpeakerPluginSize = "~410 MB";
    /// <summary>What the model takes. The plugin says it itself as soon as it runs.</summary>
    internal const string SpeakerModelSize = "~380 MB";

    /// <summary>Gets what telling speakers apart needs. It goes on when the user leaves the page.</summary>
    internal FeaturePluginSetup SpeakerSetup => field ??= new(new(SpeakerNeed, InstallSpeakerPluginAsync, TurnOnSpeakerPluginAsync, DownloadSpeakersAsync, DescribeSpeakerSetup));

    /// <summary>Why the organization does not allow what is still missing, or null.</summary>
    internal string? SpeakerSetupRefusal => SpeakerSetup.Need switch
    {
        FeaturePluginNeed.Plugin => ProviderPolicy.PluginRefusal(SpeakerPluginId) ?? ProviderPolicy.PluginDownloadRefusal() ?? ModelDownloadRefusal(),
        FeaturePluginNeed.TurnedOn => ProviderPolicy.PluginRefusal(SpeakerPluginId),
        FeaturePluginNeed.Model => ModelDownloadRefusal(),
        _ => null
    };

    private PortableDiarizationProvider? LocalSpeakerProvider => PluginRuntime.DiarizationProviders.Where(item => item is { IsLocal: true, Configured: true }).OrderByDescending(item => item.Ready).FirstOrDefault();

    private FeaturePluginNeed SpeakerNeed() => LocalSpeakerProvider is { } provider ? provider.ModelsInstalled ? FeaturePluginNeed.Nothing : FeaturePluginNeed.Model
        : Packages.Store.IsInstalled(SpeakerPluginId) ? FeaturePluginNeed.TurnedOn : FeaturePluginNeed.Plugin;

    private Task<string?> InstallSpeakerPluginAsync(IProgress<double> progress, CancellationToken ct) => InstallFeaturePluginAsync(SpeakerPluginId, progress, ct);

    private Task<string?> TurnOnSpeakerPluginAsync(CancellationToken ct) => TurnOnFeaturePluginAsync(SpeakerPluginId, () => LocalSpeakerProvider is not null, ct);

    private async Task<string?> InstallFeaturePluginAsync(string plugin, IProgress<double> progress, CancellationToken ct)
    {
        if (ProviderPolicy.PluginDownloadRefusal() is { } refused) return refused;
        var entry = (await Packages.Catalog.FetchAsync(ct).ConfigureAwait(false)).SingleOrDefault(item => item.Id == plugin
            && item.Supports(LocalCtcVocabulary.HostVersion, PortablePluginCatalog.Architecture));
        if (entry is null) return Loc.T("This plugin is not available for this PC.");
        return await Packages.Store.InstallInBackgroundAsync(entry, new Installed(progress), ct).ConfigureAwait(false)
            ? Loc.T("Restart TypeWhisper to finish installing the plugin.") : null;
    }

    private async Task<string?> TurnOnFeaturePluginAsync(string plugin, Func<bool> runs, CancellationToken ct)
    {
        while (true)
        {
            // A dictation, a recording or a transcription goes first.
            while (!CanStartPluginSettingsAction) await Task.Delay(300, ct).ConfigureAwait(false);
            var refused = await OnUiAsync(() => SetRegistryPluginEnabledAsync(plugin, true)).ConfigureAwait(false);
            await PluginRuntime.WaitForRefreshAsync().ConfigureAwait(false);
            if (runs()) return null;
            ct.ThrowIfCancellationRequested();
            // Something else was faster.
            if (refused is not null && !CanStartPluginSettingsAction) continue;
            return refused ?? PluginRuntime.Snapshot().FirstOrDefault(item => item.PluginId == plugin)?.Error ?? Loc.T("The plugin could not be turned on.");
        }
    }

    private async Task<string?> DownloadSpeakersAsync(IProgress<double> progress, CancellationToken ct)
    {
        if (LocalSpeakerProvider is not { } provider) return Loc.T("The plugin could not be turned on.");
        try { await PrepareSpeakerModelAsync(provider.ProviderId, progress, ct).ConfigureAwait(false); return null; }
        // These messages can be shown.
        catch (Exception ex) when (ex is ManagedPolicyDeniedException or InvalidOperationException) { return ex.Message; }
    }

    private static string DescribeSpeakerSetup(Exception error)
    {
        AppDiagnostics.WriteFailure("speaker-setup.failed", error);
        return error is ManagedPolicyDeniedException ? error.Message : DownloadFailure.PluginText(error);
    }

    // Changing a plugin and transcribing tell the pages about it, which expect that on their thread.
    private Task<T> OnUiAsync<T>(Func<Task<T>> action)
    {
        if (_fileDispatcher.HasThreadAccess) return action();
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_fileDispatcher.Enqueue(async () =>
        {
            try { result.SetResult(await action()); }
            catch (OperationCanceledException ex) { result.SetCanceled(ex.CancellationToken); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { result.SetException(ex); }
        })) result.SetCanceled();
        return result.Task;
    }

    private sealed class Installed(IProgress<double> progress) : IProgress<PluginInstallationProgress>
    {
        public void Report(PluginInstallationProgress value) { if (value.Fraction is { } part) progress.Report(part); }
    }
}
