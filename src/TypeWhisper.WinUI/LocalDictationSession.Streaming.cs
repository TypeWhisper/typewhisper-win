using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    private readonly TypeWhisper.Presentation.BufferedAudioHandoff _streamAudio = new();

    /// <summary>Opens the provider's live stream when it has one. Returns whether that stream is to supply the final text.</summary>
    private async Task<bool> StartCloudStreamAsync()
    {
        if (!LivePreviewEnabled || !SupportsLiveTranscription || !UsesRegistryProvider ||
            ActiveRegistryProvider is not { SupportsStreaming: true }) return false;
        var selection = RegistrySelectionId(_providerId);
        var dictionary = _dictionarySnapshot is null ? null : await _dictionarySnapshot;
        var terms = PromptTermsFor(selection, dictionary?.EnabledTerms);
        // Judged again under the lease: the wait for the gate may have outlasted a text-policy change.
        // A provider that cannot stream with the dictionary prompt may still offer a preview stream; the final
        // text then comes from the complete recording with the dictionary (see StreamingDictation.IsPreviewOnly).
        var (streamsFinalText, streamsPreview) = await PluginRuntime.UseTranscriptionAsync(selection, (engine, _) =>
        {
            var prompt = LanguageHintTranscription.CreateDictionaryPrompt(engine, PromptTermsFor(selection, terms));
            return Task.FromResult((engine.SupportsStreamingForPrompt(prompt), engine.SupportsStreamingPreviewForPrompt(prompt)));
        }, _operationCancellation.Token);
        if (!streamsFinalText && !streamsPreview) return false;
        var languages = _languageAtStart != "auto" ? [_languageAtStart] : _hintsAtStart;
        StreamingDictation? stream = null;
        stream = new StreamingDictation((use, ct) => PluginRuntime.UseTranscriptionAsync(selection, use, ct),
            languages, text => _fileDispatcher.TryEnqueue(() =>
            {
                if (_disposed || !ReferenceEquals(_cloudStream, stream) || !_audio.IsRecording) return;
                _hasConfirmedPreviewText |= !string.IsNullOrWhiteSpace(text);
                LivePreviewText = text;
                LivePreviewChanged?.Invoke();
            }), () => _fileDispatcher.TryEnqueue(() =>
            {
                if (_disposed || !ReferenceEquals(_cloudStream, stream) || !_audio.IsRecording) return;
                LivePreviewText = TranscriptionPolicyRefusal() ?? Loc.T("Live connection interrupted. The full recording will be transcribed after stopping.");
                LivePreviewChanged?.Invoke();
            }), _operationCancellation.Token, terms, promptAllowed: () => PluginRuntime.TranscriptionPromptRefusal(selection) is null,
            dictationField: () => DictationFieldFor(selection));
        _cloudStream = stream;
        if (!_streamAudio.Attach(samples => stream.Append(samples)))
        {
            // A bounded startup-buffer overflow falls back to the complete captured recording.
            await StopCloudStreamAsync();
            return false;
        }
        return streamsFinalText;
    }

    // After a pause, the transcription request would first wait for a new connection to the provider. It opens while the
    // user speaks instead. The provider sees a request without audio, text or key, and only the selected one sees it.
    private void PrepareTranscriptionConnection()
    {
        if (UsesRegistryProvider) _ = PluginRuntime.PrepareTranscriptionConnectionAsync(RegistrySelectionId(_providerId), _operationCancellation.Token);
    }

    /// <summary>
    /// The field the dictation started in, offered to an engine that may receive text. A workflow that sends the text to
    /// another app or to an action, a plugin that delivers into its app and TypeWhisper's own windows offer none. Asked under the lease, right
    /// before the stream opens, so a text-policy change during the wait for the gate applies.
    /// </summary>
    private IDictationFieldReader? DictationFieldFor(string selection)
    {
        if (PluginRuntime.TranscriptionPromptRefusal(selection) is not null || TargetAppAtStart is not null
            || !string.IsNullOrWhiteSpace(_workflowAtStart?.TargetActionPluginId) || _targetPlugin is not null
            || StaysInTypeWhisper || _target == IntPtr.Zero) return null;
        return new DictationFieldReader(_target, _targetProcessId);
    }

    private sealed class DictationFieldReader(IntPtr target, uint processId) : IDictationFieldReader
    {
        // More text than any provider takes would only slow the read down.
        private const int MaximumCharacters = 10_000;

        public Task<DictationFieldContext?> ReadAsync(int maximumCharacters, CancellationToken ct) =>
            InsertionContextReader.ReadForPluginAsync(target, processId, Math.Clamp(maximumCharacters, 1, MaximumCharacters), ct);
    }

    private async Task StopCloudStreamAsync()
    {
        _streamAudio.Reset();
        var previous = _cloudStream;
        _cloudStream = null;
        if (previous is not null) await previous.DisposeAsync();
    }
}
