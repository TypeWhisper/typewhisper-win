using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    private bool _fileBusy;
    internal string? FileProcessingStatus { get; private set; }
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _fileDispatcher;
    internal bool CanTranscribeFile => CanStartApiFile && IsReady;
    internal bool CanStartApiFile => (CanChangeProvider || CanStartBesideRecordingText) && !Models.Busy;

    internal Task<FileTranscriptionOutput> TranscribeFileAsync(string path, Action<string> stage, CancellationToken ct) =>
        TranscribeFileAsync(path, stage, ct, null);

    internal async Task<FileTranscriptionOutput> TranscribeFileAsync(string path, Action<string> stage, CancellationToken ct, ParsedApiTranscription? apiRequest)
    {
        ct.ThrowIfCancellationRequested();
        if (!(apiRequest is null ? CanTranscribeFile : CanStartApiFile) || !await EnterBesideRecordingTextAsync(ct))
            throw new InvalidOperationException(Loc.T("Finish the current recording or model operation before transcribing a file."));
        IAsyncDisposable? modelOverride = null;
        _fileBusy = true;
        FileProcessingStatus = apiRequest is null ? Loc.T("Loading audio · open Files for progress or cancellation") : Loc.T("Processing HTTP API request");
        void Report(string message)
        {
            void Publish()
            {
                if (ct.IsCancellationRequested) return;
                FileProcessingStatus = (apiRequest is null ? Loc.T("{0} · Files", message) : Loc.T("{0} · HTTP API", message));
                stage(message); Changed?.Invoke();
            }
            if (_fileDispatcher.HasThreadAccess) Publish();
            else _fileDispatcher.Enqueue(Publish);
        }
        try
        {
            ct = _operationCancellation.Begin(ct);
            Changed?.Invoke();
            if (apiRequest is not null) modelOverride = await BeginApiModelOverrideAsync(apiRequest, ct);
            var engineId = ActiveEngineId;
            var modelId = ActiveModelId;
            var modelName = ActiveModelName;
            var providerSelection = RegistrySelectionId(_providerId);
            var registryProvider = UsesRegistryProvider;
            var (language, hints) = apiRequest is null ? LanguageRequest : new(apiRequest.Language ?? "auto", apiRequest.LanguageHints ?? []);
            if (apiRequest is not null && hints.Count > 0 && !AcceptsLanguageHints)
                throw new LocalApiRequestException(422, "This provider does not support language hints. Use --language or automatic detection.");
            var translation = apiRequest?.TargetLanguage is { } target ? ApiTranslationProcessor(target) : null;
            var segmentTranslation = apiRequest?.TargetLanguage is { } segmentTarget
                ? ApiTranslationProcessor(segmentTarget, segmented: true) : null;
            if (apiRequest?.Language is { } requestedLanguage && requestedLanguage != "auto" &&
                !SupportedLanguages.Contains(requestedLanguage, StringComparer.OrdinalIgnoreCase))
                throw new LocalApiRequestException(422, "The selected model does not support this language.");
            if (apiRequest?.Language is not null && language != "auto")
                language = SupportedLanguages.First(code => code.Equals(language, StringComparison.OrdinalIgnoreCase));
            var task = apiRequest?.Task is { } requestedTask
                ? requestedTask == "translate" ? TranscriptionTask.Translate : TranscriptionTask.Transcribe
                : TranscriptionTaskPreferences.Current;
            var textPreferences = TextPreferences.Current;
            var processors = PluginRuntime.PostProcessors.ToArray();
            var outputPreferences = OutputPreferences.Current;
            var ctcReady = CtcVocabulary.Enabled;
            var boostVocabulary = DictionaryBoostingPreferences.Load();
            var lexicon = await Task.Run(() => DictationLexiconSnapshot.Load(
                DictationDictionarySnapshot.StoragePath, DictationSnippetSnapshot.StoragePath), ct);
            var translate = task == TranscriptionTask.Translate;
            if (translate && !SupportsTranslation)
                throw new NotSupportedException(Loc.T("This model cannot translate audio to English. Choose Transcribe or a translation-capable model."));
            await _livePreview.StopAsync();
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            Report(Loc.T("Loading audio…"));
            float[] samples;
            if (apiRequest?.LocalFileUnreadable == true) throw new LocalApiRequestException(422, LocalApiTranscription.UnreadableAudio);
            // Local API requests keep their documented 60-minute limit.
            try { samples = await MediaFoundationFileDecoder.LoadAsync(path, apiRequest is null ? FileTranscriptionQueue.MaximumDuration : MediaFoundationFileDecoder.DefaultMaximum, ct); }
            catch (Exception ex) when (apiRequest is not null && ex is InvalidOperationException or System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException)
            { throw new LocalApiRequestException(422, LocalApiTranscription.UnreadableAudio); }
            ct.ThrowIfCancellationRequested();
            Report(Loc.T("Transcribing with {0}…", modelName));
            var transcriptionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var decoded = await DecodeSamplesAsync(samples, registryProvider, providerSelection, language, hints, translate,
                lexicon.Dictionary?.EnabledTerms, ct);
            var transcriptionSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(transcriptionStarted).TotalSeconds;
            // Keep the gate until non-interruptible native work has actually drained.
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (FinalSpeechPolicy.ShouldReject(decoded.Text, decoded.NoSpeechProbability, false,
                textPreferences.TranscribeShortQuietClipsAggressively) || string.IsNullOrWhiteSpace(decoded.Text))
                throw new InvalidOperationException(Loc.T("No speech was recognized in this file."));
            Report(Loc.T("Formatting transcript…"));
            var refinedText = decoded.Text;
            var useCtc = DictationLexiconSnapshot.CanRefineWithCtc(task, registryProvider, modelId,
                ctcReady && CtcVocabulary.Enabled, decoded.TokenTimings.Count);
            var ctcWarnings = new List<string>();
            if (useCtc && lexicon.Dictionary is { EnabledCtcEntries.Count: > 0 } dictionary)
            {
                Report(Loc.T("Checking vocabulary with CTC…"));
                var refined = await CtcVocabulary.RefineAsync(Guid.NewGuid(), decoded.Text, samples,
                    decoded.TokenTimings, dictionary.EnabledCtcEntries, ct);
                refinedText = refined.Text;
                if (refined.Error is not null) ctcWarnings.Add(Loc.T("Acoustic vocabulary checking was unavailable. The decoded transcript was retained."));
            }
            IReadOnlyList<TranscriptionSegment> segments = decoded.Segments
                .Select(segment => new TranscriptionSegment(segment.Text, segment.Start, segment.End)).ToArray();
            DictationLexiconSnapshot.Result processed;
            if (apiRequest is not null)
            {
                var apiText = await LocalApiTextProcessing.ProcessTranscriptAsync(refinedText,
                    apiRequest.ResponseFormat == "text" ? [] : segments,
                    apiRequest.ApplyCorrections, translation,
                    segmentTranslation,
                    lexicon.Dictionary is { } apiDictionary ? text => apiDictionary.ApplyCorrections(apiDictionary.WriteEmailAddresses(text)) : null, ct);
                segments = apiText.Segments;
                processed = new(apiText.Text, [], []);
            }
            else processed = await lexicon.ProcessAsync(refinedText, textPreferences, language,
                DictationProvenance.ResolveLanguage(decoded.DetectedLanguage, language), boostVocabulary && !useCtc,
                apiRequest is null ? ReadSnippetClipboardAsync : _ => Task.FromResult(""), ct, task, null, engineId, modelId, textProcessors:
                    BindTextProcessors(processors, DictationProvenance.ResolveLanguage(decoded.DetectedLanguage, language),
                        null, null, samples.Length / 16000.0));
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            var warnings = processed.Warnings.ToList();
            if (string.IsNullOrWhiteSpace(processed.Text))
                throw new InvalidOperationException(Loc.T("Text processing produced an empty transcript."));
            warnings.AddRange(ctcWarnings);
            var duration = samples.Length / 16000.0;
            Report(Loc.T("Preparing History…"));
            var pendingHistory = apiRequest is not null ? null : await PrepareFileHistoryAsync("file", outputPreferences, new()
            {
                Id = "", Timestamp = default, RawText = decoded.Text, FinalText = processed.Text, TextProcessors = processed.TextProcessors?.ToArray(), DurationSeconds = duration,
                EngineUsed = engineId, ModelUsed = modelId, TranscriptionTaskUsed = translate ? "translate" : "transcribe", TranscriptionSeconds = transcriptionSeconds,
                Language = DictationProvenance.ResolveLanguage(decoded.DetectedLanguage, language)
            }, warnings, ct);
            return new(processed.Text, engineId, modelId ?? modelName, duration,
                segments,
                warnings.Count == 0 ? null : string.Join(" · ", warnings))
            {
                DisplayName = registryProvider ? modelName : "NVIDIA · " + modelName,
                AppliedSnippetIds = processed.AppliedSnippetIds,
                PendingHistory = pendingHistory,
                Language = apiRequest?.TargetLanguage ?? (translate ? "en" : DictationProvenance.ResolveLanguage(decoded.DetectedLanguage, language))
            };
        }
        finally
        {
            try { if (modelOverride is not null) await modelOverride.DisposeAsync(); }
            finally
            {
                _fileBusy = false;
                FileProcessingStatus = null;
                _gate.Release();
                Changed?.Invoke();
            }
        }
    }

    // The History record of a file or recording, or null when History does not save it. A failure adds a warning.
    private async Task<TranscriptionRecord?> PrepareFileHistoryAsync(string source, DictationOutputPreferences atStart, TranscriptionRecord record,
        List<string> warnings, CancellationToken ct)
    {
        if (!atStart.RestrictedBy(OutputPreferences.Current).SaveToHistory) return null;
        try
        {
            await _history.EnsureLoadedAsync();
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return !atStart.RestrictedBy(OutputPreferences.Current).SaveToHistory ? null : record with
            {
                Id = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, SourceKind = source,
                Status = record.TextProcessors?.Any(item => item.Status == "failed") == true ? TranscriptionRecordStatus.TextProcessorFailed : TranscriptionRecordStatus.Succeeded
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (ObjectDisposedException) when (_disposed) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { warnings.Add(Loc.T("History could not be saved. Your transcript remains available here for export.")); return null; }
    }

    // The transcript of 16 kHz audio from the engine chosen at the start of an operation. The registry judges its
    // providers by the policy; the local engine is judged here. Dictionary terms reach the engine as a prompt only
    // where the policy allows text for it.
    private Task<TypeWhisper.PluginSDK.Models.PluginTranscriptionResult> DecodeSamplesAsync(float[] samples, bool registryProvider,
        string providerSelection, string language, IReadOnlyList<string> hints, bool translate, IReadOnlyList<string>? dictionaryTerms,
        CancellationToken ct)
    {
        var spoken = language == "auto" ? null : language;
        if (registryProvider)
            return PluginRuntime.UseTranscriptionAsync(providerSelection, (engine, token) =>
                LanguageHintTranscription.DecodeAsync(engine, samples,
                    () => PcmWaveEncoder.Encode(samples, engine.MaximumAudioUploadBytes),
                    spoken, hints, translate, token, PromptTermsFor(providerSelection, dictionaryTerms)), ct);
        DenyLocalTranscriptionIfRefused();
        return _transcriptionPlugin.DecodeResultAsync(samples, spoken, translate, ct, hints);
    }

    // savedRecordId is the History record saved for the result, or null when History did not save it.
    internal string? AcceptFileResult(FileTranscriptionOutput result, out string? savedRecordId) => FileTranscriptionAcceptance.Commit(
        result, _history, OutputPreferences.Current,
        ids => DictationLexiconSnapshot.RecordUsage(DictationSnippetSnapshot.StoragePath, ids), out savedRecordId);

    private static async Task<string> ReadSnippetClipboardAsync(CancellationToken ct)
    {
        // A previous paste holds its dictated text on the clipboard until the restore finishes.
        await ClipboardTextInserter.TransactionGate.WaitAsync(ct);
        try
        {
            var clipboard = global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            return clipboard.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)
                ? await clipboard.GetTextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct) : "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Snippet expansion continues without the clipboard; it is compiled into tests without the app log.
            AppDiagnostics.Write("snippet.clipboard.failed", ex);
            throw;
        }
        finally { ClipboardTextInserter.TransactionGate.Release(); }
    }
}
