using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services.NumberNormalization;

namespace TypeWhisper.Core.Services;

/// <summary>
/// Priority-based post-processing pipeline. Steps are sorted by priority (ascending)
/// and executed sequentially. Built-in priorities:
///   Short Utterance Punctuation: 50
///   Number Normalization: 100
///   Dictated Email Addresses: 120
///   Plugin PostProcessors: their own Priority value
///   App Formatting: 150
///   Spoken Formatting: 200
///   LLM Prompt Action: 300
///   Snippet Expansion: 500
///   Vocabulary Boosting: 550
///   Dictionary Corrections: 600
///   Translation: 900
///   Regional English and German Output: always last
/// </summary>
public sealed class PostProcessingPipeline : IPostProcessingPipeline
{
    private const int ShortUtterancePunctuationPriority = 50;
    private const int NumberNormalizationPriority = 100;
    // Before spoken punctuation turns a German "Punkt" into a period and before the app formatter and the LLM see the text.
    private const int EmailAddressPriority = 120;
    private const int FormattingPriority = 150;
    private const int SpokenFormattingPriority = 200;
    private const int LlmPriority = 300;
    private const int SnippetPriority = 500;
    private const int VocabularyBoostingPriority = 550;
    private const int DictionaryPriority = 600;
    private const int TranslationPriority = 900;

    /// <summary>
    /// Processes input text with the selected provider configuration.
    /// </summary>
    public async Task<PostProcessingResult> ProcessAsync(
        string rawText,
        PipelineOptions options,
        CancellationToken ct = default)
    {
        if (options.RequireLlmSuccess && options.LlmHandler is null)
            throw new InvalidOperationException("Required LLM post-processing is not configured.");
        if (options.RequireTranslationSuccess
            && (options.TranslationHandler is null || string.IsNullOrWhiteSpace(options.TranslationTarget)))
        {
            throw new InvalidOperationException("Required translation post-processing is not configured.");
        }

        var steps = BuildSteps(options);
        var text = rawText;

        foreach (var (_, name, executor) in steps)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                text = await executor(text, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"PostProcessingPipeline: Step '{name}' failed: {ex.Message}");
                if (name == "LLM" && options.RequireLlmSuccess)
                    throw;

                if (name == "Translation" && options.RequireTranslationSuccess)
                    throw;

                // Continue with current text — don't let one step break the pipeline
            }
        }

        // The spelling of a region is for words: anna@colour.com stays the address it is.
        text = SpokenEmailAddressRewriter.PreservingWrittenAddresses(text, words => NormalizeRegion(words, options));

        return new PostProcessingResult { Text = text };
    }

    private static string NormalizeRegion(string text, PipelineOptions options)
    {
        text = EnglishOutputNormalizationService.NormalizeText(
            text,
            options.EnglishOutputVariant,
            options.TranscriptionTask,
            options.DetectedLanguage,
            options.ConfiguredLanguage,
            options.ConfiguredLanguageCandidates,
            options.TranslationTarget);

        return GermanOutputNormalizationService.NormalizeText(
            text,
            options.GermanOutputVariant,
            options.TranscriptionTask,
            options.DetectedLanguage,
            options.ConfiguredLanguage,
            options.ConfiguredLanguageCandidates,
            options.TranslationTarget);
    }

    private static List<(int Priority, string Name, Func<string, CancellationToken, Task<string>> Execute)>
        BuildSteps(PipelineOptions options)
    {
        var steps = new List<(int, string, Func<string, CancellationToken, Task<string>>)>();

        steps.Add((ShortUtterancePunctuationPriority, "ShortUtterancePunctuation",
            (text, _) => Task.FromResult(ShortUtterancePunctuationService.NormalizeText(
                text,
                options.ShortUtterancePunctuationEnabled))));

        steps.Add((NumberNormalizationPriority, "NumberNormalization",
            (text, _) => Task.FromResult(TranscriptionNumberNormalizationService.NormalizeText(
                text,
                options.TranscriptionTask,
                options.DetectedLanguage,
                options.ConfiguredLanguage,
                options.ConfiguredLanguageCandidates,
                options.TranscriptionNumberNormalizationEnabled,
                options.NormalizeNumbersOverride,
                options.TranscriptionNumberNormalizationMinimumValue))));

        if (options.EmailAddressRewriter is not null)
        {
            steps.Add((EmailAddressPriority, "EmailAddresses",
                (text, _) => Task.FromResult(options.EmailAddressRewriter(text))));
        }

        // App-aware formatting at priority 150 (after number normalization)
        if (options.AppFormatter is not null)
        {
            var processName = options.TargetProcessName;
            steps.Add((FormattingPriority, "Formatting",
                (text, _) => Task.FromResult(options.AppFormatter(text, processName))));
        }

        if (options.SpokenFormatter is not null)
        {
            steps.Add((SpokenFormattingPriority, "SpokenFormatting",
                (text, _) => Task.FromResult(options.SpokenFormatter(text))));
        }

        // Plugin post-processors at their own priority (context captured in closure)
        if (options.PluginPostProcessors is { Count: > 0 } processors)
        {
            foreach (var processor in processors)
            {
                var p = processor;
                steps.Add((p.Priority, $"Plugin({p.Priority})", p.ProcessAsync));
            }
        }

        // LLM prompt action at priority 300
        if (options.LlmHandler is not null)
        {
            steps.Add((LlmPriority, "LLM",
                async (text, ct) =>
                {
                    if (options.StatusCallback is not null)
                        await options.StatusCallback("AI");
                    return await options.LlmHandler(text, ct);
                }));
        }

        // Snippet expansion at priority 500
        if (options.SnippetExpander is not null)
        {
            steps.Add((SnippetPriority, "Snippets",
                (text, _) => Task.FromResult(options.SnippetExpander(text))));
        }

        // Vocabulary boosting at priority 550
        if (options.VocabularyBooster is not null)
        {
            steps.Add((VocabularyBoostingPriority, "VocabularyBoosting",
                (text, _) => Task.FromResult(options.VocabularyBooster(text))));
        }

        // Dictionary corrections at priority 600
        if (options.DictionaryCorrector is not null)
        {
            steps.Add((DictionaryPriority, "Dictionary",
                (text, _) => Task.FromResult(options.DictionaryCorrector(text))));
        }

        // Translation at priority 900 (always last)
        if (options.TranslationHandler is not null && !string.IsNullOrEmpty(options.TranslationTarget))
        {
            var detectedLang = options.DetectedLanguage;
            var effectiveLang = options.EffectiveSourceLanguage;
            var targetLang = options.TranslationTarget;

            steps.Add((TranslationPriority, "Translation",
                async (text, ct) =>
                {
                    var sourceLang = detectedLang ?? effectiveLang ?? "de";
                    if (sourceLang == targetLang || effectiveLang == targetLang)
                        return text;

                    if (options.StatusCallback is not null)
                        await options.StatusCallback("Translation");
                    return await options.TranslationHandler(text, sourceLang, targetLang, ct);
                }));
        }

        // Sort by priority ascending (lower = runs first)
        return steps.OrderBy(step => step.Item1).ToList();
    }
}
