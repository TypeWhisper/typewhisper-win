using TypeWhisper.Core.Models;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Listens to a recording once more, only for the times of its words. Its text stays as it is.
internal sealed partial class LocalDictationSession : ISpeechTiming
{
    bool ISpeechTiming.IsAvailable => !_disposed && TranscriptionService is null && IsReady && TranscriptionPolicyRefusal() is null;

    // A module asks from any thread. The transcription of recordings lives on the one of the pages.
    Task<IReadOnlyList<ModuleTimedText>> ISpeechTiming.TimeAsync(string audioFilePath, IProgress<double>? progress, CancellationToken cancellationToken) =>
        OnUiAsync(() => TimeRecordingAsync(audioFilePath, progress, cancellationToken));

    private async Task<IReadOnlyList<ModuleTimedText>> TimeRecordingAsync(string path, IProgress<double>? progress, CancellationToken ct)
    {
        await _recordingTurn.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var cancellation = _recordingCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ct = cancellation.Token;
            _recordingRefusal = null;
            _transcribingRecording = true;
            Changed?.Invoke();
            AppDiagnostics.Write("recording-times.start");
            try
            {
                if (!File.Exists(path)) throw new FileNotFoundException(Loc.T("The selected media file no longer exists."), path);
                using var audio = await Task.Run(() => RecordingAudio.TryOpen(path), ct)
                    ?? RecordingAudio.FromSamples(await MediaFoundationFileDecoder.LoadAsync(path, FileTranscriptionQueue.MaximumDuration, ct));
                var (language, hints) = LanguageRequest;
                var result = await RecordingTranscriber.RunAsync(audio, true, DecodeAsync, progress, ct);
                AppDiagnostics.Write("recording-times.complete");
                return [.. (result.Words.Count > 0 ? result.Words : result.Segments).Select(word => new ModuleTimedText(word.Text, word.Start, word.End))];

                async Task<RecordingPart> DecodeAsync(float[] samples, CancellationToken token)
                {
                    await EnterRecordingPartAsync(token);
                    try
                    {
                        // Judged for every part: the user can choose a service while this runs.
                        if (TranscriptionService is not null) throw new InvalidOperationException(Loc.T("The chosen model sends the sound to a service, so the times of the words were not looked up."));
                        if (TranscriptionPolicyRefusal() is { } refusal) throw new ModulePolicyRefusedException(refusal);
                        if (!IsReady) throw new InvalidOperationException(Loc.T("No model is ready. Choose one under All models, then try again."));
                        await _livePreview.StopAsync();
                        var decoded = await DecodeSamplesAsync(samples, UsesRegistryProvider, RegistrySelectionId(_providerId), language, hints, false, null, token);
                        token.ThrowIfCancellationRequested();
                        return new(ActiveEngineId + "/" + ActiveModelId, decoded.Text, decoded.Segments.Select(segment => new TranscriptionSegment(segment.Text, segment.Start, segment.End)).ToArray(), decoded.DetectedLanguage)
                        {
                            Words = RecordingWords.Of([.. decoded.TokenTimings.Select(word => new TranscriptionSegment(word.Text, word.StartSeconds, word.EndSeconds))])
                        };
                    }
                    finally { LeaveRecordingPart(); }
                }
            }
            catch (OperationCanceledException) when (_recordingRefusal is { } refusal) { throw new ModulePolicyRefusedException(refusal); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException)) { AppDiagnostics.WriteFailure("recording-times.failed", ex); throw; }
            finally
            {
                _transcribingRecording = false;
                _recordingCancellation = null;
                Changed?.Invoke();
            }
        }
        finally { _recordingTurn.Release(); }
    }
}
