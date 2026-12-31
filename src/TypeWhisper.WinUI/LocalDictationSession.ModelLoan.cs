using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Transcribes one recording with another model than the one for dictation. The model is lent for as long as parts of the
// recording follow each other. Whoever needs the engine gets the chosen model back first, and nobody sees the other one.
internal sealed partial class LocalDictationSession
{
    // The selection as it was before a model was lent, while the plugins report the lent one.
    private (PortableTranscriptionProvider? Provider, string? ModelId, string ModelName, IReadOnlyList<string> Languages)? _shownDuringLoan;
    private IAsyncDisposable? _modelLoan;
    // Somebody waits for the engine, so the loan ends after this part.
    private bool _loanEnds;

    /// <summary>What transcribes a part of a recording.</summary>
    private sealed record PartEngine(string ProviderId, string EngineId, string? ModelId, string ModelName, bool Registry, (string Id, string Name)? Service, bool Ready, bool Translates,
        string? Refusal, string Language, IReadOnlyList<string> Hints);

    private PartEngine EngineFor(RecordingModel? with)
    {
        var (language, hints) = with is null ? LanguageRequest : LanguageOfLoan(with);
        if (with is null)
            return new(_providerId, ActiveEngineId, ActiveModelId, ActiveModelName, UsesRegistryProvider, TranscriptionService, IsReady, SupportsTranslation, TranscriptionPolicyRefusal(), language, hints);
        if (DictationProviders.FirstOrDefault(item => item.Id == with.Provider) is not { } provider || provider.Models.FirstOrDefault(item => item.IsNamed(with.Model) || item.Id == with.Model) is not { } model)
            return new(with.Provider, with.Provider, with.Model, with.Model, true, null, false, false, null, language, hints);
        var registry = provider.Id != "local";
        return new(provider.Id, ApiEngineId(provider), model.Id, registry ? provider.Name + " · " + model.Name : model.Name, registry, provider.Cloud ? (provider.PluginId, provider.Name) : null,
            provider.Enabled && (!provider.Cloud || provider.Configured) && model.Ready, registry ? Registered(provider.Id)?.SupportsTranslation == true : Models.SupportsTranslation,
            provider.Refusal ?? SelectionRefusal(provider.Id, model.Id), language, hints);
    }

    /// <summary>The service that receives the sound with this model, or null when it runs on this PC.</summary>
    internal (string Id, string Name)? ServiceOf(RecordingModel with) => EngineFor(with).Service;

    /// <summary>Why this model cannot transcribe now, or null when it can.</summary>
    internal string? WhyNotReady(RecordingModel with) => EngineFor(with) is var engine && engine.Refusal is { } refusal ? refusal
        : engine.Ready ? null : Loc.T("This model is not ready. Choose another one, or set it up under All models.");

    /// <summary>Why the organization does not allow this model, or null.</summary>
    internal string? PolicyRefusal(RecordingModel with) => EngineFor(with).Refusal ?? SelectionRefusal(with.Provider, with.Model);

    private PortableTranscriptionProvider? Registered(string providerId) => PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => provider.SelectionId == RegistrySelectionId(providerId));

    // The languages chosen for dictation, as far as the lent model takes them, and otherwise what is set for that model.
    private SpokenLanguageRequest LanguageOfLoan(RecordingModel with)
    {
        var registered = with.Provider == "local" ? null : Registered(with.Provider);
        var (supported, hints) = with.Provider == "local" ? (SpokenLanguageChoices.For(Models.SupportedLanguages), Models.AcceptsLanguageHints) : (registered?.SupportedLanguages ?? [], registered?.SupportsLanguageHints == true);
        var chosen = SpokenLanguageSelection.Resolve(SelectedLanguages, supported, hints);
        if (chosen != SpokenLanguageRequest.Automatic && !(SelectedLanguages.Count > 1 && supported.Count == 0 && !hints)) return chosen;
        return registered is null ? Models.LanguageRequest : SpokenLanguageSelection.Resolve(registered.ModelsAreLanguagePacks ? LanguagesOf(registered)
            : SpokenLanguageSelection.Read(WinUIPluginPackages.CreateServices(registered.PluginId), null), supported, hints);
    }

    // The caller holds the gate for a part. Nothing has to be lent when the model is the one in use anyway.
    private async Task LendModelAsync(RecordingModel with, CancellationToken ct)
    {
        if (_modelLoan is not null) return;
        _shownDuringLoan = (ActiveRegistryProvider, ActiveModelId, ActiveModelName, [.. SelectedLanguages]);
        var before = with.Provider == "local" ? null : Registered(with.Provider)?.SelectedModelId;
        if (before is not null) _selection.SetSetting(LentFrom, with.Provider + "\n" + before);
        try { _modelLoan = await BeginApiModelOverrideAsync(with.Provider, with.Model, awaitDownload: false, ct, lent: true); }
        catch (Exception ex) when (ex is LocalApiRequestException)
        {
            AppDiagnostics.WriteFailure("recording-text.model-failed", ex);
            throw new InvalidOperationException(Loc.T("This model is not ready. Choose another one, or set it up under All models."));
        }
        finally
        {
            if (_modelLoan is null)
            {
                _shownDuringLoan = null;
                // When the model before could not be put back either, the next start tries again.
                if (before is null || Registered(with.Provider)?.SelectedModelId == before) ForgetLoan();
            }
        }
    }

    // A plugin can save the model that is only lent to it. Should the app end meanwhile, the next start puts the one before back.
    private const string LentFrom = "LentFromModel";
    private void ForgetLoan() { if (_selection.GetSetting<string>(LentFrom) is { Length: > 0 }) _selection.SetSetting(LentFrom, ""); }

    // The user chose a model of this provider, so an older one is not put back any more.
    private void ForgetLoanBefore(string provider, string model)
    {
        if (_selection.GetSetting<string>(LentFrom)?.Split('\n', 2) is [var lender, var before] && lender == provider && before != model) ForgetLoan();
    }

    private async Task EndLoanOfLastSessionAsync()
    {
        if (_selection.GetSetting<string>(LentFrom)?.Split('\n', 2) is not [var provider, var model]) return;
        try
        {
            if (Registered(provider) is { } registered && registered.SelectedModelId != model && SelectionRefusal(provider, model) is null
                && registered.ModelStates.FirstOrDefault(state => state.ModelId == model && (!state.SupportsDownload || state.Downloaded)) is { } before)
            {
                await PluginRuntime.SelectModelAsync(before, CancellationToken.None);
                await PluginRuntime.RefreshCapabilitiesAsync();
                AppDiagnostics.Write("recording-text.model-put-back");
            }
            ForgetLoan();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recording-text.model-restore-failed", ex); }
    }

    // Goes on with the gate when the next part of the same recording may follow at once.
    private async Task<bool> KeepsLoanAsync()
    {
        // A plugin is still busy for a moment after its part. Loading two models again for every part would take far longer.
        for (var waited = 0; waited < 40 && _modelLoan is not null && !_loanEnds && RuntimeIsTaken; waited++) await Task.Delay(25);
        return _modelLoan is not null && !_loanEnds && _recordingPart && RecordingPartMayRun;
    }

    // Gives the chosen model back, and only then lets anybody else in.
    private async Task EndPartAsync()
    {
        var loan = _modelLoan;
        _modelLoan = null;
        try { if (loan is not null) { await loan.DisposeAsync(); ForgetLoan(); } }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("recording-text.model-restore-failed", ex);
            SetStatus(Loc.T("Your selected transcription model could not be restored. Select it again under All models."), DictationPhase.Error);
        }
        finally { _shownDuringLoan = null; LeaveRecordingPart(); }
    }
}
