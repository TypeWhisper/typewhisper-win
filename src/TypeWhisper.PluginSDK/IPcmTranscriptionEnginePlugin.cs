using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK;

/// <summary>Optional local-engine input that preserves captured floating-point PCM.</summary>
public interface IPcmTranscriptionEnginePlugin : ITranscriptionEnginePlugin
{
    /// <summary>Transcribes mono 16 kHz PCM, including token timing metadata when available.</summary>
    Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples,
        string? language, bool translate, CancellationToken cancellationToken);

    /// <summary>
    /// Transcribes mono 16 kHz PCM with provider-specific prompt context, such as dictionary terms.
    /// The host passes a prompt only to engines that opt into <see cref="ITranscriptionEnginePlugin.SupportsDictionaryTerms"/>.
    /// The default ignores the prompt, so engines that predate this member keep their behavior.
    /// </summary>
    Task<PluginTranscriptionResult> TranscribePcmWithPromptAsync(ReadOnlyMemory<float> samples,
        string? language, bool translate, string? prompt, CancellationToken cancellationToken) =>
        TranscribePcmAsync(samples, language, translate, cancellationToken);

    /// <summary>
    /// Whether the selected model consumes multiple ordered language hints through
    /// <see cref="TranscribePcmWithLanguageHintsAsync"/>.
    /// </summary>
    /// <remarks>
    /// Plugin API 1.4.1, optional for older hosts: they never read it and pass the one selected language to
    /// <see cref="TranscribePcmAsync"/>, so <c>minHostVersion</c> stays as it is. Implement both members as public
    /// members; with explicit interface implementations the plugin does not load in older hosts.
    /// Independent of <see cref="ITranscriptionEnginePlugin.SupportsLanguageHints"/>, which describes the WAV method:
    /// when both are true, the host passes samples.
    /// </remarks>
    bool SupportsPcmLanguageHints => false;

    /// <summary>
    /// Transcribes mono 16 kHz PCM with ordered language hints and optional prompt context. The host calls it only when
    /// <see cref="SupportsPcmLanguageHints"/> is true; a single selected language arrives through
    /// <see cref="TranscribePcmAsync"/>. The default uses the first hint.
    /// </summary>
    Task<PluginTranscriptionResult> TranscribePcmWithLanguageHintsAsync(ReadOnlyMemory<float> samples,
        IReadOnlyList<string> languageHints, bool translate, string? prompt, CancellationToken cancellationToken)
    {
        var language = languageHints.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
        return prompt is null ? TranscribePcmAsync(samples, language, translate, cancellationToken)
            : TranscribePcmWithPromptAsync(samples, language, translate, prompt, cancellationToken);
    }
}
