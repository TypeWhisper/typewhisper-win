using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Models that load after the start. While another engine is selected, dictation is ready before the local model is
// (LocalTranscriptionPlugin.StartLoad), and the rescoring model never holds up the first dictation.
internal sealed partial class LocalDictationSession
{
    // A load that fails is reported in Integrations, as if the start had waited for it. The status stays as it is: it
    // describes the engine dictation uses.
    private async Task FollowLocalStartLoadAsync()
    {
        if (Models.StartLoad.IsCompleted) return;
        await Models.StartLoad;
        if (_disposed) return;
        AppDiagnostics.Write("startup.model-loaded");
        LocalPluginError ??= Models.Error;
        Changed?.Invoke();
    }

    // For a selection that moves to the local engine while its model still loads; runs with the gate held. As at a start
    // with the local engine, a dictation begun meanwhile records and is transcribed once the model is ready. The
    // caller sets the status afterwards.
    private async Task WaitForLocalStartLoadAsync()
    {
        if (Models.StartLoad.IsCompleted) return;
        if (!_audio.IsRecording) SetStatus(Loc.T("Loading model…"), DictationPhase.LoadingModel);
        await Models.StartLoad;
    }

    // Without dictionary terms, or with a model that is not rescored, the rescoring model stays released; the next
    // dictation that needs it loads it while the user speaks (PrepareTranscriptionModel), as after an idle release.
    private async Task LoadCtcAtStartAsync()
    {
        if (LocalModelIsRescored && await HasCtcTermsAsync() && !_disposed) await CtcVocabulary.LoadReleasedAsync();
    }
}
