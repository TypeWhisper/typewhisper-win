using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>
/// Gets a speech recognition ready in one go: installs its plugin, downloads the model and starts using it. It does
/// not belong to a page, so the user can go on, or leave setup, while the download runs.
/// </summary>
internal sealed class SetupInstallation
{
    internal enum Stage { Installing, Downloading, Loading, Ready, Failed, Canceled }

    /// <summary>The running installation, or the one that ended last.</summary>
    internal static SetupInstallation? Latest { get; private set; }
    private static bool _shutDown;

    private readonly LocalDictationSession _session;
    private readonly CancellationTokenSource _cancellation = new();
    private Task _run = Task.CompletedTask;
    // How much of the plugin is there in percent, or -1 while that is unknown.
    private volatile int _installed = -1;
    private string? _languageError;

    private SetupInstallation(LocalDictationSession session, SetupEngine engine, string language)
    {
        _session = session; Engine = engine; Language = language;
    }

    internal SetupEngine Engine { get; }
    /// <summary>The spoken language that is set once the model is ready.</summary>
    internal string Language { get; set; }
    internal Stage State { get; private set; } = Stage.Installing;
    /// <summary>Why it failed, in words for the user.</summary>
    internal string? Error { get; private set; }
    internal bool Running => State is Stage.Installing or Stage.Downloading or Stage.Loading;
    /// <summary>How much of the plugin or the model is downloaded, from 0 to 1, or null while something else happens.</summary>
    internal double? Progress => State switch
    {
        Stage.Installing => _installed < 0 ? null : _installed / 100.0,
        // The last part goes to checking and unpacking the files, which reports nothing and can take a while.
        Stage.Downloading => Downloaded < 0.97 ? Downloaded : null,
        _ => null
    };
    private double Downloaded => Local ? _session.Models.Progress : _session.RegistryModelDownload.State.Progress ?? 0;
    /// <summary>Raised when the stage or the plugin's progress changes, on any thread. The model's download reports
    /// through the session's own events.</summary>
    internal event Action? Changed;
    /// <summary>Raised like <see cref="Changed"/>, for whatever installation is the latest one.</summary>
    internal static event Action? LatestChanged;
    private bool Local => Engine.PluginId == LocalTranscriptionPlugin.PluginId;

    /// <summary>Starts to set up the engine. It takes the place of another one that is still being set up.</summary>
    internal static SetupInstallation Start(LocalDictationSession session, SetupEngine engine, string language)
    {
        var running = Latest is { Running: true } latest ? latest : null;
        if (running?.Engine == engine) { running.Language = language; return running; }
        running?.Cancel();
        var installation = new SetupInstallation(session, engine, language);
        Latest = installation;
        if (_shutDown) installation.Cancel();
        installation._run = installation.RunAsync(running?._run ?? Task.CompletedTask);
        LatestChanged?.Invoke();
        return installation;
    }

    /// <summary>Cancels what runs and waits for it, so nothing writes to the profile afterwards. An installation that
    /// starts later ends at once.</summary>
    internal static Task ShutdownAsync()
    {
        _shutDown = true;
        return GiveWayAsync();
    }

    /// <summary>Cancels what runs and waits for it, because the user chose another speech recognition. Otherwise the
    /// one being set up would replace that choice as soon as it is ready.</summary>
    internal static Task GiveWayAsync()
    {
        Latest?.Cancel();
        // It has waited for the installations before it.
        return Latest?._run ?? Task.CompletedTask;
    }

    // The Models page downloads through the same session. A cancellation here must only end this download.
    private volatile bool _downloadsHere;

    internal void Cancel()
    {
        if (!Running) return;
        _cancellation.Cancel();
        if (_downloadsHere) _ = _session.CancelRegistryModelDownloadAsync();
    }

    private async Task RunAsync(Task before)
    {
        // The session takes one plugin or model at a time.
        await before;
        try
        {
            _cancellation.Token.ThrowIfCancellationRequested();
            var error = Local ? await SetUpLocalAsync(_cancellation.Token) : await SetUpPluginAsync(_cancellation.Token);
            // A cancellation is not a failure, whatever text the operation returned for it.
            if (error is not null && _cancellation.IsCancellationRequested) { Move(Stage.Canceled); return; }
            Error = error;
            if (error is null) SelectLanguage();
            Move(error is null ? Stage.Ready : Stage.Failed);
        }
        catch (OperationCanceledException) { Move(Stage.Canceled); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("setup.engine.failed", ex);
            Error = ex is PremiumPluginDownloadException ? Loc.T("This plugin needs TypeWhisper Premium.") : DownloadFailure.PluginText(ex);
            Move(_cancellation.IsCancellationRequested ? Stage.Canceled : Stage.Failed);
        }
    }

    private void Report()
    {
        Changed?.Invoke();
        if (ReferenceEquals(this, Latest)) LatestChanged?.Invoke();
    }

    private void Move(Stage stage)
    {
        State = stage;
        Report();
    }

    // The store reports after every block it reads; only a new percentage is worth a look at the page.
    private sealed class PluginProgress(SetupInstallation owner, Action? reported = null) : IProgress<PluginInstallationProgress>
    {
        public void Report(PluginInstallationProgress value)
        {
            reported?.Invoke();
            var percent = value.Fraction is { } fraction ? (int)(Math.Clamp(fraction, 0, 1) * 100) : -1;
            if (owner._installed == percent) return;
            owner._installed = percent;
            owner.Report();
        }
    }

    private async Task<string?> SetUpLocalAsync(CancellationToken ct)
    {
        var models = _session.Models;
        Task<string?>? install = null;
        if (!models.Enabled || !_session.Packages.Store.IsInstalled(LocalTranscriptionPlugin.PluginId))
        {
            // Once the plugin runs, only the dictionary's model is left, and unpacking that takes half a minute. The
            // speech model downloads meanwhile.
            var runs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            install = _session.InstallSetupPluginAsync(new PluginProgress(this, () => { if (models.Enabled) runs.TrySetResult(); }), ct);
            if (await Task.WhenAny(install, runs.Task) == install)
            {
                // Without the dictionary's model dictation still works, so its error does not stop setup.
                var error = await install;
                ct.ThrowIfCancellationRequested();
                if (error is not null && !models.Enabled) return error;
            }
        }
        try
        {
            var model = models.Models.FirstOrDefault(item => item.Model.Id == Engine.ModelId)
                ?? models.Models.FirstOrDefault(item => item.Model.IsRecommended) ?? models.Models.FirstOrDefault();
            if (model is null) return models.Error ?? Loc.T("This plugin offers no model.");
            if (!model.Downloaded)
            {
                Move(Stage.Downloading);
                try { await models.DownloadAsync(model.Model.Id, ct, propagateErrors: true); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { return models.Error ?? ex.Message; }
            }
            Move(Stage.Loading);
            // The model can be chosen as soon as the plugin's installation is over.
            if (install is not null) await install;
            ct.ThrowIfCancellationRequested();
            return await _session.SelectModelAsync(model.Model.Id, ct);
        }
        finally
        {
            // Another try could not start while this one still installs.
            if (install is not null) await install;
        }
    }

    private async Task<string?> SetUpPluginAsync(CancellationToken ct)
    {
        if (!_session.Packages.Store.IsInstalled(Engine.PluginId))
        {
            var entry = (await _session.Packages.Catalog.FetchAsync(ct)).SingleOrDefault(item => item.Id == Engine.PluginId
                && item.Supports(LocalCtcVocabulary.HostVersion, PortablePluginCatalog.Architecture));
            if (entry is null) return Loc.T("This plugin is not available for this PC.");
            if (await _session.Packages.Store.InstallInBackgroundAsync(entry, new PluginProgress(this), ct))
                return Loc.T("Restart TypeWhisper to finish installing the plugin.");
        }
        ct.ThrowIfCancellationRequested();
        if (_session.GetPluginBinding(Engine.PluginId) is { } binding && !binding.IsEnabled()
            && await binding.ChangeEnabledAsync(true) is { } refused) return refused;
        var model = await FindModelAsync(ct);
        if (model is null) return Loc.T("This plugin offers no model.");
        if (!model.Downloaded)
        {
            Move(Stage.Downloading);
            string? failed;
            _downloadsHere = true;
            try { failed = await _session.DownloadRegistryModelAsync(model); }
            finally { _downloadsHere = false; }
            if (failed is not null) return failed;
            ct.ThrowIfCancellationRequested();
            // The download changed what the plugin reports about its models.
            model = await FindModelAsync(ct) ?? model;
        }
        Move(Stage.Loading);
        return await _session.UseRegistryModelAsync(model, cancellation: ct);
    }

    private async Task<PortableDownloadableModel?> FindModelAsync(CancellationToken ct)
    {
        var provider = _session.PluginRuntime.TranscriptionProviders.FirstOrDefault(item => item.PluginId == Engine.PluginId);
        if (provider is null) return null;
        var models = await _session.PluginRuntime.GetModelStatesAsync(provider.SelectionId, ct);
        // The session refuses the download and the model while the plugins are still being read again.
        await _session.PluginRuntime.WaitForRefreshAsync();
        return models.FirstOrDefault(item => item.ModelId == Engine.ModelId)
            ?? models.FirstOrDefault(item => provider.Models.Any(info => info.Id == item.ModelId && info.IsRecommended)) ?? models.FirstOrDefault();
    }

    // The language chosen before there was a model.
    private void SelectLanguage()
    {
        _languageError = Language == "auto" || Engine.Recognizes(Language) ? ApplyLanguage(_session, Language)
            : Loc.T("This model does not support that language.");
        if (_languageError is not null) AppDiagnostics.Write("setup.language.not-saved");
    }

    /// <summary>Why the chosen language could not be set. The page that shows it takes it.</summary>
    internal string? TakeLanguageError()
    {
        var error = _languageError;
        _languageError = null;
        return error;
    }

    /// <summary>Sets the spoken language of the engine in use. An engine that cannot detect or list languages keeps
    /// its own way. Returns why it failed, in words for the user.</summary>
    internal static string? ApplyLanguage(LocalDictationSession session, string language)
    {
        IReadOnlyList<string> languages = language == "auto" ? [] : [language];
        if (session.SelectedLanguages.SequenceEqual(languages)) return null;
        // Such an engine has a list of the languages the user speaks. Automatic would add every other one its packs know.
        if (languages.Count == 0 && session.UsesLanguagePacks) return null;
        if (languages.Count == 0 ? !session.DetectsLanguage : session.SelectableLanguages.Count == 0) return null;
        return languages.Count > 0 && !session.SelectableLanguages.Contains(language) ? Loc.T("This provider does not support that language.")
            : session.SelectLanguages(languages);
    }
}
