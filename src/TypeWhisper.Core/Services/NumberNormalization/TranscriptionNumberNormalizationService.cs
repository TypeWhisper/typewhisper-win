using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.NumberNormalization;

/// <summary>
/// Applies number word normalization to transcription text and segments.
/// </summary>
public static class TranscriptionNumberNormalizationService
{
    /// <summary>
    /// The smallest whole number written as digits, unless the user chose another one.
    /// </summary>
    public const int DefaultMinimumValue = 10;

    /// <summary>
    /// The values the user can choose from: always, from 10 and from 100.
    /// </summary>
    public static IReadOnlyList<int> MinimumValues { get; } = [0, DefaultMinimumValue, 100];

    /// <summary>
    /// The chosen value, or the default for a missing or unknown one.
    /// </summary>
    public static int MinimumValueOrDefault(int? value) =>
        value is { } chosen && MinimumValues.Contains(chosen) ? chosen : DefaultMinimumValue;

    /// <summary>
    /// Resolves whether number normalization is enabled for a transcription request.
    /// </summary>
    public static bool IsEnabled(bool globalEnabled = true, bool? normalizeNumbersOverride = null) =>
        normalizeNumbersOverride ?? globalEnabled;

    /// <summary>
    /// Normalizes spoken number words in transcription text.
    /// </summary>
    public static string NormalizeText(
        string text,
        TranscriptionTask transcriptionTask,
        string? detectedLanguage,
        string? configuredLanguage,
        IReadOnlyList<string> configuredLanguageCandidates,
        bool globalEnabled = true,
        bool? normalizeNumbersOverride = null,
        int minimumValue = 0)
    {
        return NormalizeText(
            text,
            NormalizationLanguages(
                transcriptionTask,
                detectedLanguage,
                configuredLanguage,
                configuredLanguageCandidates),
            globalEnabled,
            normalizeNumbersOverride,
            minimumValue);
    }

    /// <summary>
    /// Normalizes spoken number words in a transcription result and its segments.
    /// </summary>
    public static TranscriptionResult NormalizeResult(
        TranscriptionResult result,
        TranscriptionTask transcriptionTask,
        string? configuredLanguage,
        IReadOnlyList<string> configuredLanguageCandidates,
        bool globalEnabled = true,
        bool? normalizeNumbersOverride = null,
        int minimumValue = 0)
    {
        var languages = NormalizationLanguages(
            transcriptionTask,
            result.DetectedLanguage,
            configuredLanguage,
            configuredLanguageCandidates);

        return result with
        {
            Text = NormalizeText(
                result.Text,
                languages,
                globalEnabled,
                normalizeNumbersOverride,
                minimumValue),
            Segments = NormalizeSegments(
                result.Segments,
                languages,
                globalEnabled,
                normalizeNumbersOverride,
                minimumValue)
        };
    }

    /// <summary>
    /// Normalizes spoken number words in transcription segments.
    /// </summary>
    public static IReadOnlyList<TranscriptionSegment> NormalizeSegments(
        IReadOnlyList<TranscriptionSegment> segments,
        TranscriptionTask transcriptionTask,
        string? detectedLanguage,
        string? configuredLanguage,
        IReadOnlyList<string> configuredLanguageCandidates,
        bool globalEnabled = true,
        bool? normalizeNumbersOverride = null,
        int minimumValue = 0)
    {
        var languages = NormalizationLanguages(
            transcriptionTask,
            detectedLanguage,
            configuredLanguage,
            configuredLanguageCandidates);

        return NormalizeSegments(segments, languages, globalEnabled, normalizeNumbersOverride, minimumValue);
    }

    internal static IReadOnlyList<string> NormalizationLanguages(
        TranscriptionTask transcriptionTask,
        string? detectedLanguage,
        string? configuredLanguage,
        IReadOnlyList<string> configuredLanguageCandidates)
    {
        if (transcriptionTask == TranscriptionTask.Translate)
            return ["en"];

        var languages = PrioritizedLanguages(
            detectedLanguage,
            [.. new[] { configuredLanguage }.Where(static language => language is not null).Select(static language => language!), .. configuredLanguageCandidates]);

        return languages.Count > 0
            ? languages
            : NumberWordNormalizer.SupportedLanguages;
    }

    private static string NormalizeText(
        string text,
        IReadOnlyList<string> languages,
        bool globalEnabled,
        bool? normalizeNumbersOverride,
        int minimumValue)
    {
        if (!IsEnabled(globalEnabled, normalizeNumbersOverride))
            return text;

        var earlierLanguageWords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var language in languages)
        {
            // A language without a number parser may be the one that was spoken, so a later candidate must not
            // reinterpret its words: Czech "ten" means "this", Portuguese "dos" means "of the".
            if (!NumberWordNormalizer.IsSupportedLanguage(language))
                break;

            var normalized = NumberWordNormalizer.Normalize(text, language, earlierLanguageWords, minimumValue);
            if (!string.Equals(normalized, text, StringComparison.Ordinal))
                return normalized;
            earlierLanguageWords.UnionWith(NumberWordContext.OrdinaryWords(language));
        }

        return text;
    }

    private static IReadOnlyList<TranscriptionSegment> NormalizeSegments(
        IReadOnlyList<TranscriptionSegment> segments,
        IReadOnlyList<string> languages,
        bool globalEnabled,
        bool? normalizeNumbersOverride,
        int minimumValue) =>
        segments
            .Select(segment => segment with
            {
                Text = NormalizeText(segment.Text, languages, globalEnabled, normalizeNumbersOverride, minimumValue)
            })
            .ToList();

    private static IReadOnlyList<string> PrioritizedLanguages(string? primary, IReadOnlyList<string> candidates)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        foreach (var rawLanguage in new[] { primary }.Where(static language => language is not null).Select(static language => language!).Concat(candidates))
        {
            var normalized = NumberWordNormalizer.NormalizeLanguageCode(rawLanguage);
            if (normalized is null || !seen.Add(normalized))
                continue;

            result.Add(normalized);
        }

        return result;
    }
}
