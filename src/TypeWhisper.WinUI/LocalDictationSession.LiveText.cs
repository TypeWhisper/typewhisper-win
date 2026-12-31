using TypeWhisper.Core.Interfaces;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Transcribes a few seconds of the running recording for whoever reads along. Nothing depends on that text, so everything
// else goes first, and what the user asks for meanwhile is never refused because of it.
internal sealed partial class LocalDictationSession
{
    private CancellationTokenSource? _livePart;

    /// <summary>Whether a few seconds of the running recording are transcribed right now.</summary>
    internal bool LivePartRuns => _livePart is not null;

    /// <summary>Transcribes a few seconds of the running recording, or returns null while the engine is needed for something else.</summary>
    /// <param name="samples">The sound.</param>
    /// <param name="allowed">Whether this service may receive it. Null is a model on this PC.</param>
    /// <param name="ct">Ends it.</param>
    internal async Task<string?> TranscribeWhileRecordingAsync(float[] samples, Func<string?, bool> allowed, CancellationToken ct)
    {
        // An earlier recording is transcribed in parts of a few seconds. In between it is its turn, or it would never get one.
        // A model lent to it goes back first.
        if (_recordingPart) { _loanEnds = true; await _gate.WaitAsync(ct); }
        else if (_disposed || !RecordingPartMayRun || !await _gate.WaitAsync(0, ct)) return null;
        _recordingPart = true;
        using var part = _livePart = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // Judged for every part, right before its sound leaves this PC.
            if (_disposed || !RecordingPartMayRun || !IsReady || TranscriptionPolicyRefusal() is not null || !allowed(TranscriptionService?.Id)) return null;
            var (language, hints) = LanguageRequest;
            var decoded = await DecodeSamplesAsync(samples, UsesRegistryProvider, RegistrySelectionId(_providerId), language, hints,
                TranscriptionTaskPreferences.Current == TranscriptionTask.Translate && SupportsTranslation, null, part.Token);
            return FinalSpeechPolicy.ShouldReject(decoded.Text, decoded.NoSpeechProbability, false, TextPreferences.Current.TranscribeShortQuietClipsAggressively) ? "" : decoded.Text;
        }
        // Something else needs the engine. The same sound is transcribed later.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally { _livePart = null; LeaveRecordingPart(); }
    }

    /// <summary>Gives the engine back without waiting for it.</summary>
    internal void StopLivePart() => _livePart?.Cancel();

    /// <summary>Gives the engine back and waits until it is free, before something that would be refused otherwise. An engine
    /// that does not stop in the middle finishes a few seconds of sound first.</summary>
    internal async Task YieldLivePartAsync()
    {
        if (_livePart is not { } part) return;
        part.Cancel();
        for (var attempt = 0; attempt < 100 && ReferenceEquals(_livePart, part); attempt++) await Task.Delay(50);
    }
}
