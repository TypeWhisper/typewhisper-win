using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Transcribes a recording or a file in the background. It takes the session gate for one part at a time, a few seconds each. A dictation
// or a new recording can start at any moment and has the engine for itself once that part is done; until then the
// dictation records like while a model loads. Settings that change the engine stay locked for the whole recording.
internal sealed partial class LocalDictationSession
{
    private bool _transcribingRecording;
    // Recordings, files and the watched folder take turns.
    private readonly SemaphoreSlim _recordingTurn = new(1, 1);
    // Whether the gate is held for a part right now.
    private bool _recordingPart;
    private CancellationTokenSource? _recordingCancellation;
    // Ends the text processing of a finished recording, which begins again later.
    private CancellationTokenSource? _recordingProcessing;
    private string? _recordingRefusal;

    /// <summary>The service that receives the sound with the selected model, or null when the model runs on this PC.</summary>
    internal (string Id, string Name)? TranscriptionService =>
        UsesRegistryProvider && ActiveRegistryProvider is { } provider && !PackageIsLocal(provider.PluginId) ? (provider.PluginId, provider.Name) : null;

    /// <param name="allowedService">The service that may receive the sound.</param>
    /// <param name="source">Where the sound comes from.</param>
    /// <param name="with">The model for this one time, or null for the one of dictation.</param>
    internal async Task<FileTranscriptionOutput> TranscribeRecordingAsync(string path, string? allowedService, IProgress<double>? progress, CancellationToken ct, SpokenSource source = SpokenSource.Recording, RecordingModel? with = null)
    {
        await _recordingTurn.WaitAsync(ct);
        try { return await TranscribeInPartsAsync(path, allowedService, progress, ct, source, with); }
        finally { _recordingTurn.Release(); }
    }

    /// <summary>Transcribes a file of the user with the selected model, for the list of recordings and the watched folder.</summary>
    internal Task<FileTranscriptionOutput> TranscribeMediaFileAsync(string path, Action<string> stage, IProgress<double>? progress, CancellationToken ct, RecordingModel? with = null, bool watched = false)
    {
        var engine = EngineFor(with);
        stage(Loc.T("Transcribing with {0}…", engine.ModelName));
        return TranscribeRecordingAsync(path, engine.Service?.Id, progress, ct, watched ? SpokenSource.WatchedFile : SpokenSource.ChosenFile, with);
    }

    private async Task<FileTranscriptionOutput> TranscribeInPartsAsync(string path, string? allowedService, IProgress<double>? progress, CancellationToken ct, SpokenSource source, RecordingModel? with)
    {
        var file = source != SpokenSource.Recording;
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var cancellation = _recordingCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = cancellation.Token;
        _recordingRefusal = null;
        _transcribingRecording = true;
        Changed?.Invoke();
        AppDiagnostics.Write("recording-text.start");
        try
        {
            if (!File.Exists(path)) throw new FileNotFoundException(Loc.T("The selected media file no longer exists."), path);
            using var audio = await Task.Run(() => RecordingAudio.TryOpen(path), ct)
                ?? RecordingAudio.FromSamples(await MediaFoundationFileDecoder.LoadAsync(path, FileTranscriptionQueue.MaximumDuration, ct));
            if (file && audio.Length / 16000.0 > FileTranscriptionQueue.MaximumDuration.TotalSeconds)
                throw MediaFoundationFileDecoder.TooLong(FileTranscriptionQueue.MaximumDuration);
            var task = TranscriptionTaskPreferences.Current;
            var translate = task == TranscriptionTask.Translate;
            var textPreferences = TextPreferences.Current;
            var outputPreferences = OutputPreferences.Current;
            var processors = PluginRuntime.PostProcessors.ToArray();
            var boostVocabulary = DictionaryBoostingPreferences.Load();
            var lexicon = await Task.Run(() => DictationLexiconSnapshot.Load(
                DictationDictionarySnapshot.StoragePath, DictationSnippetSnapshot.StoragePath), ct);
            var (_, engineId, modelId, modelName, registry, _, _, _, _, language, hints) = EngineFor(with);
            var refined = false;
            var warnings = new List<string>();
            double seconds = 0;

            async Task<RecordingPart> DecodeAsync(float[] samples, CancellationToken token)
            {
                // A lent model stays for the next part, unless somebody wants the engine meanwhile.
                if (_modelLoan is not null && !await KeepsLoanAsync()) await EndPartAsync();
                if (_modelLoan is null) await EnterRecordingPartAsync(token);
                var done = false;
                try
                {
                    var engineNow = EngineFor(with);
                    // Judged for every part, right before its sound leaves this PC.
                    if (engineNow.Service is { } service && service.Id != allowedService) throw new RecordingServiceNotAllowedException(service.Name);
                    if (engineNow.Refusal is { } refusal) throw new InvalidOperationException(refusal);
                    if (!engineNow.Ready) throw new InvalidOperationException(with is null ? Loc.T("No model is ready. Choose one under All models, then try again.")
                        : Loc.T("This model is not ready. Choose another one, or set it up under All models."));
                    if (with is not null) { await LendModelAsync(with, token); engineNow = EngineFor(with); }
                    if (translate && !engineNow.Translates)
                        throw new NotSupportedException(Loc.T("This model cannot translate audio to English. Choose Transcribe or a translation-capable model."));
                    if ((engineId, modelId) != (engineNow.EngineId, engineNow.ModelId)) { refined = false; seconds = 0; }
                    (engineId, modelId, modelName, registry, language, hints) = (engineNow.EngineId, engineNow.ModelId, engineNow.ModelName, engineNow.Registry, engineNow.Language, engineNow.Hints);
                    await _livePreview.StopAsync();
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    var decoded = await DecodeSamplesAsync(samples, registry, RegistrySelectionId(engineNow.ProviderId), language, hints, translate,
                        lexicon.Dictionary?.EnabledTerms, token);
                    seconds += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
                    token.ThrowIfCancellationRequested();
                    var engine = engineId + "/" + modelId;
                    done = true;
                    if (FinalSpeechPolicy.ShouldReject(decoded.Text, decoded.NoSpeechProbability, false, textPreferences.TranscribeShortQuietClipsAggressively))
                        return new(engine, "", [], null);
                    var text = decoded.Text;
                    if (DictationLexiconSnapshot.CanRefineWithCtc(task, registry, modelId, CtcVocabulary.Enabled, decoded.TokenTimings.Count)
                        && lexicon.Dictionary is { EnabledCtcEntries.Count: > 0 } dictionary)
                    {
                        var checkedText = await CtcVocabulary.RefineAsync(Guid.NewGuid(), text, samples, decoded.TokenTimings, dictionary.EnabledCtcEntries, token);
                        (text, refined) = (checkedText.Text, true);
                        if (checkedText.Error is not null && warnings.Count == 0) warnings.Add(Loc.T("Acoustic vocabulary checking was unavailable. The decoded transcript was retained."));
                    }
                    return new(engine, text, decoded.Segments.Select(segment => new TranscriptionSegment(segment.Text, segment.Start, segment.End)).ToArray(), decoded.DetectedLanguage)
                    {
                        Raw = decoded.Text, Words = translate ? [] : RecordingWords.Of([.. decoded.TokenTimings.Select(token => new TranscriptionSegment(token.Text, token.StartSeconds, token.EndSeconds))])
                    };
                }
                finally { if (!done || !await KeepsLoanAsync()) await EndPartAsync(); }
            }

            RecordingPart result;
            try { result = await RecordingTranscriber.RunAsync(audio, EngineFor(with).Service is null, DecodeAsync, progress, ct); }
            // The last part leaves the model with the recording.
            finally { if (_modelLoan is not null) await EndPartAsync(); }
            if (string.IsNullOrWhiteSpace(result.Text)) throw new InvalidOperationException(file ? Loc.T("No speech was recognized in this file.") : Loc.T("No speech was recognized in this recording."));
            var duration = audio.Length / 16000.0;
            var spoken = DictationProvenance.ResolveLanguage(result.Language, language);
            DictationLexiconSnapshot.Result processed;
            TranscriptionRecord? history;
            // Text processors can use a language model, which shares the runtime with dictation. They get the whole text at once
            // and can take long, so a dictation ends them, and they begin again after it.
            var recordingProcessors = RecordingTextProcessors.Wrap(BindTextProcessors(processors, spoken, null, null, duration));
            for (var again = false; ; again = true)
            {
                // Whoever waits for the engine takes it first.
                if (again) await Task.Delay(500, ct);
                await EnterRecordingPartAsync(ct);
                using var turn = _recordingProcessing = CancellationTokenSource.CreateLinkedTokenSource(ct);
                try
                {
                    processed = await lexicon.ProcessAsync(result.Text, textPreferences, language, spoken, boostVocabulary && !refined, SnippetClipboard.For(source, ReadSnippetClipboardAsync), turn.Token,
                        task, null, engineId, modelId, textProcessors: recordingProcessors);
                    turn.Token.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (string.IsNullOrWhiteSpace(processed.Text)) throw new InvalidOperationException(Loc.T("Text processing produced an empty transcript."));
                    warnings.InsertRange(0, processed.Warnings);
                    history = await PrepareFileHistoryAsync(file ? "file" : "recording", outputPreferences, new()
                    {
                        Id = "", Timestamp = default, RawText = result.Raw, FinalText = processed.Text, TextProcessors = processed.TextProcessors?.ToArray(), DurationSeconds = duration,
                        EngineUsed = engineId, ModelUsed = modelId, TranscriptionTaskUsed = translate ? "translate" : "transcribe", TranscriptionSeconds = seconds, Language = spoken
                    }, warnings, ct);
                    break;
                }
                catch (OperationCanceledException) when (turn.IsCancellationRequested && !ct.IsCancellationRequested) { AppDiagnostics.Write("recording-text.gave-way"); }
                finally { _recordingProcessing = null; LeaveRecordingPart(); }
            }
            AppDiagnostics.Write("recording-text.complete");
            return new(processed.Text, engineId, modelId ?? modelName, duration, result.Segments, warnings.Count == 0 ? null : string.Join(" · ", warnings))
            {
                DisplayName = registry ? modelName : "NVIDIA · " + modelName, AppliedSnippetIds = processed.AppliedSnippetIds, PendingHistory = history, Words = result.Words,
                Language = translate ? "en" : spoken
            };
        }
        catch (OperationCanceledException) when (_recordingRefusal is { } refusal) { throw new InvalidOperationException(refusal); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException or RecordingServiceNotAllowedException))
        { AppDiagnostics.WriteFailure("recording-text.failed", ex); throw; }
        finally
        {
            _transcribingRecording = false;
            _recordingCancellation = null;
            Changed?.Invoke();
        }
    }

    // A long recording keeps nobody waiting: a dictation, a file or a rescued dictation goes in between two of its parts.
    // The part itself can keep the plugin runtime busy.
    private bool CanStartBesideRecordingText => (_transcribingRecording || LivePartRuns) && (_recordingPart || !RuntimeIsTaken)
        && SessionOperationRefusal(besideRecordingText: true) is null;

    // Ends what holds the engine for a recording, as far as it can be done again.
    private void GiveWay() { _loanEnds = true; StopLivePart(); _recordingProcessing?.Cancel(); }

    // Takes the session gate, after the part of a recording that is being transcribed. Anything else refuses at once.
    private async Task<bool> EnterBesideRecordingTextAsync(CancellationToken ct)
    {
        if (!_recordingPart) return await _gate.WaitAsync(0, ct);
        GiveWay();
        await _gate.WaitAsync(ct);
        if (SessionOperationRefusal(besideRecordingText: true) is null) return true;
        _gate.Release();
        return false;
    }

    // Whoever talks or records goes first, and so does everything the user waits for.
    private bool RecordingPartMayRun => !_fileBusy && !_recorderReserved && !_workflowReserved && !_earlyCapture && !_audio.IsRecording
        && _phase is not (DictationPhase.Recording or DictationPhase.Processing or DictationPhase.Configuring or DictationPhase.LoadingModel)
        && !Models.Busy && !RuntimeIsTaken;

    private async Task EnterRecordingPartAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RecordingPartMayRun && await _gate.WaitAsync(0, ct))
            {
                if (RecordingPartMayRun) { (_recordingPart, _loanEnds) = (true, false); return; }
                _gate.Release();
            }
            await Task.Delay(500, ct);
        }
    }

    private void LeaveRecordingPart() { _recordingPart = false; _gate.Release(); }
}
