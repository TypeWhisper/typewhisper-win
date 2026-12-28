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

    private PortableTranscriptionProvider? Registered(string providerId) => PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => provider.SelectionId == RegistrySelectionId(providerId));

    // The languages chosen for dictation, as far as the lent model takes them, and otherwise what is set for that model.
    private SpokenLanguageRequest LanguageOfLoan(RecordingModel with)
    {
        var registered = with.Provider == "local" ? null : Registered(with.Provider);
        var (supported, hints) = with.Provider == "local" ? (SpokenLanguageChoices.For(Models.SupportedLanguages), Models.AcceptsLanguageHints) : (registered?.SupportedLanguages ?? [], registered?.SupportsLanguageHints == true);
        var chosen = SpokenLanguageSelection.Resolve(SelectedLanguages, supported, hints);
        if (chosen != SpokenLanguageRequest.Automatic && !(SelectedLanguages.Count > 1 && supported.Count == 0 && !hints)) return chosen;
        return registered is null ? Models.LanguageRequest : SpokenLanguageSelection.Resolve(SpokenLanguageSelection.Read(WinUIPluginPackages.CreateServices(registered.PluginId), null), supported, hints);
    }

    // The caller holds the gate for a part. Nothing has to be lent when the model is the one in use anyway.
    private async Task LendModelAsync(RecordingModel with, CancellationToken ct)
    {
        if (_modelLoan is not null) return;
        _shownDuringLoan = (ActiveRegistryProvider, ActiveModelId, ActiveModelName, [.. SelectedLanguages]);
        try { _modelLoan = await BeginApiModelOverrideAsync(with.Provider, with.Model, awaitDownload: false, ct, lent: true); }
        catch (Exception ex) when (ex is LocalApiRequestException)
        {
            AppDiagnostics.WriteFailure("recording-text.model-failed", ex);
            throw new InvalidOperationException(Loc.T("This model is not ready. Choose another one, or set it up under All models."));
        }
        finally { if (_modelLoan is null) _shownDuringLoan = null; }
    }

    // Goes on with the gate when the next part of the same recording may follow at once.
    private bool KeepsLoan => _modelLoan is not null && !_loanEnds && _recordingPart && RecordingPartMayRun;

    // Gives the chosen model back, and only then lets anybody else in.
    private async Task EndPartAsync()
    {
        var loan = _modelLoan;
        _modelLoan = null;
        try { if (loan is not null) await loan.DisposeAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("recording-text.model-restore-failed", ex);
            SetStatus(Loc.T("Your selected transcription model could not be restored. Select it again under All models."), DictationPhase.Error);
        }
        finally { _shownDuringLoan = null; LeaveRecordingPart(); }
    }
}
