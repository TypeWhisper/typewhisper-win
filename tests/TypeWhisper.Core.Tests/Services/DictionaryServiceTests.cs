using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Core.Tests.Services;

public class DictionaryServiceTests : IDisposable
{
    private readonly string _filePath;
    private readonly DictionaryService _sut;

    public DictionaryServiceTests()
    {
        _filePath = Path.GetTempFileName();
        _sut = new DictionaryService(_filePath);
    }

    [Fact]
    public void CorrectionTiesDoNotDependOnCatalogOrder()
    {
        var literal = new DictionaryEntry { Id = "literal", EntryType = DictionaryEntryType.Correction, Original = "foo", Replacement = "A" };
        var regex = literal with { Id = "regex", Replacement = "B", IsRegex = true };
        var preceding = literal with { Id = "preceding", Original = "bar", Replacement = "foo" };
        DictionaryEntry[][] orders = [[literal, regex, preceding], [literal, preceding, regex],
            [regex, literal, preceding], [regex, preceding, literal],
            [preceding, literal, regex], [preceding, regex, literal]];
        foreach (var entries in orders)
        {
            Assert.Equal("A A", DictionaryService.ApplyCorrectionsSnapshot("bar foo", entries));
            Assert.Equal("A A", DictionaryService.CompileCorrections(entries).Apply("bar foo"));
            File.WriteAllText(_filePath, JsonSerializer.Serialize(entries));
            Assert.Equal("A A", new DictionaryService(_filePath).ApplyCorrections("bar foo"));
            Assert.Equal("A A", new DictionaryService(_filePath).ApplyCorrections("bar foo"));
        }
    }

    [Fact]
    public void SyncedRegexPatternsAndLiteralModeKeepIndependentStoredEntries()
    {
        var now = DateTime.UtcNow;
        var digit = new UserDataSyncDictionaryEntry(UserDataSyncDictionaryEntryType.Correction, @"\d", "#", false, true, now, now, IsRegex: true);
        var other = digit with { Original = @"\D" };
        var literal = digit with { IsRegex = false };
        _sut.ApplyUserDataSyncMutations([new UserDataSyncMutation.UpsertDictionary(digit),
            new UserDataSyncMutation.UpsertDictionary(other)]);
        Assert.Equal(2, _sut.Entries.Count);
        var legacy = other with { IsRegex = false, IsRegexFieldPresent = false, Replacement = "updated" };
        _sut.ApplyUserDataSyncMutations([new UserDataSyncMutation.UpsertDictionary(legacy)]);
        Assert.Equal("#", Assert.Single(_sut.Entries, entry => entry.Original == @"\D" && entry.IsRegex).Replacement);
        Assert.Equal("updated", Assert.Single(_sut.Entries, entry => !entry.IsRegex).Replacement);
        // Literals ignore case, so this one replaces the literal \D.
        _sut.ApplyUserDataSyncMutations([new UserDataSyncMutation.UpsertDictionary(literal)]);
        Assert.Equal(3, _sut.Entries.Count);
        _sut.ApplyUserDataSyncMutations([new UserDataSyncMutation.DeleteDictionary(
            UserDataSyncIdentity.DictionaryItemId(other.EntryType, other.Original, true))]);
        var reloaded = new DictionaryService(_filePath);
        Assert.Equal(2, reloaded.Entries.Count);
        Assert.Single(reloaded.Entries, entry => entry.IsRegex);
        Assert.Single(reloaded.Entries, entry => !entry.IsRegex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LiteralCrudPreservesRegexWithSameOriginal(bool hasLiteral)
    {
        var regex = new DictionaryEntry { Id = "regex", EntryType = DictionaryEntryType.Correction,
            Original = "teh", Replacement = "regex", IsRegex = true, CaseSensitive = true };
        _sut.AddEntry(regex);
        regex = Assert.Single(_sut.Entries);
        if (hasLiteral) _sut.AddEntry(new DictionaryEntry { Id = "literal", EntryType = DictionaryEntryType.Correction,
            Original = "teh", Replacement = "old" });
        _sut.UpsertCorrection("TEH", "The", caseSensitive: false);
        Assert.Equal(regex, Assert.Single(_sut.Entries, entry => entry.IsRegex));
        Assert.Equal("The", Assert.Single(_sut.Entries, entry => !entry.IsRegex).Replacement);
        Assert.True(_sut.DeleteCorrection("teh"));
        Assert.Equal(regex, Assert.Single(new DictionaryService(_filePath).Entries));
        Assert.False(_sut.DeleteCorrection("teh"));
    }

    [Fact]
    public void AddEntry_AppearsInEntries()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "React"
        });

        Assert.Single(_sut.Entries);
        Assert.Equal("React", _sut.Entries[0].Original);
    }

    [Fact]
    public void DeleteEntry_RemovesFromEntries()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "React"
        });

        _sut.DeleteEntry("1");

        Assert.Empty(_sut.Entries);
    }

    [Fact]
    public void DeleteEntries_BatchRemove()
    {
        _sut.AddEntry(new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "A" });
        _sut.AddEntry(new DictionaryEntry { Id = "2", EntryType = DictionaryEntryType.Term, Original = "B" });
        _sut.AddEntry(new DictionaryEntry { Id = "3", EntryType = DictionaryEntryType.Term, Original = "C" });

        _sut.DeleteEntries(["1", "3"]);

        Assert.Single(_sut.Entries);
        Assert.Equal("B", _sut.Entries[0].Original);
    }

    [Fact]
    public void ActivatePack_InsertsTerms()
    {
        var pack = new TermPack("test", "Test Pack", "T", ["React", "Vue", "Angular"]);

        _sut.ActivatePack(pack);

        Assert.Equal(3, _sut.Entries.Count);
        Assert.All(_sut.Entries, e => Assert.Equal(DictionaryEntryType.Term, e.EntryType));
        Assert.All(_sut.Entries, e => Assert.StartsWith("pack:test:", e.Id));
    }

    [Fact]
    public void ActivatePack_SkipsDuplicates()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "existing",
            EntryType = DictionaryEntryType.Term,
            Original = "React"
        });

        var pack = new TermPack("test", "Test Pack", "T", ["React", "Vue"]);
        _sut.ActivatePack(pack);

        // Should have 2 entries: the existing "React" and the new "Vue"
        Assert.Equal(2, _sut.Entries.Count);
    }

    [Fact]
    public void DeactivatePack_RemovesPackTerms()
    {
        var pack = new TermPack("test", "Test Pack", "T", ["React", "Vue"]);
        _sut.ActivatePack(pack);

        // Add a manual entry that shouldn't be removed
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "manual",
            EntryType = DictionaryEntryType.Term,
            Original = "TypeScript"
        });

        _sut.DeactivatePack("test");

        Assert.Single(_sut.Entries);
        Assert.Equal("TypeScript", _sut.Entries[0].Original);
    }

    [Fact]
    public void ApplyCorrections_ReplacesText()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Correction,
            Original = "kubernets",
            Replacement = "Kubernetes"
        });

        var result = _sut.ApplyCorrections("I deployed to kubernets");
        Assert.Equal("I deployed to Kubernetes", result);
    }

    [Theory]
    [InlineData(@"\s", " ")]
    [InlineData(@"\s-\s", " - ")]
    [InlineData(@"\s\n", " \n")]
    [InlineData(@"\s\\n", @" \n")]
    [InlineData(@"\s\x", @" \x")]
    [InlineData(" \r\n\t", " \r\n\t")]
    [InlineData(@"\n", "\n")]
    [InlineData(@"\n\n", "\n\n")]
    [InlineData(@"\r\n", "\r\n")]
    [InlineData(@"\t", "\t")]
    [InlineData(@"\\", "\\")]
    [InlineData(@"\x", @"\x")]
    public void ApplyCorrections_DecodesSupportedReplacementEscapes(string replacement, string expected)
    {
        _sut.UpsertCorrection("command", replacement, caseSensitive: false);

        var result = _sut.ApplyCorrections("before command after");

        Assert.Equal($"before {expected} after", result);
    }

    [Theory]
    [InlineData("$1")]
    [InlineData("$&")]
    public void ApplyCorrections_TreatsRegexReplacementTokensLiterally(string replacement)
    {
        _sut.UpsertCorrection("command", replacement, caseSensitive: false);

        var result = _sut.ApplyCorrections("before command after");

        Assert.Equal($"before {replacement} after", result);
    }

    [Theory]
    [InlineData("Hello, new line.", @"\n", "Hello, \n")]
    [InlineData("Hello new line.  ", @"\r\n", "Hello \r\n")]
    [InlineData("new line.", @"\n\n", "\n\n")]
    [InlineData("new line", @"\n", "\n")]
    [InlineData("new line Hello.", @"\n", "\n Hello.")]
    [InlineData("Hello new line. Next sentence.", @"\n", "Hello \nNext sentence.")]
    [InlineData("Hello, new line, next item", @"\n", "Hello, \nnext item")]
    [InlineData("Hello new line.", "replacement", "Hello replacement.")]
    [InlineData("Hello new line.", @"\nItem", "Hello \nItem.")]
    [InlineData("Hello new line.", @"\\n", @"Hello \n.")]
    public void ApplyCorrections_RemovesCommandPunctuationForStructuralNewline(
        string input, string replacement, string expected)
    {
        _sut.UpsertCorrection("new line", replacement, caseSensitive: false);
        Assert.Equal(expected, _sut.ApplyCorrections(input));
        Assert.Equal(expected, DictionaryService.ApplyCorrectionsSnapshot(input, _sut.Entries.ToArray()));
    }

    [Fact]
    public void ApplyCorrections_RegexLayoutCommandKeepsExplicitMatchSemantics()
    {
        _sut.AddEntry(new DictionaryEntry { Id = "regex-layout", EntryType = DictionaryEntryType.Correction,
            Original = "new line", Replacement = @"\n", IsRegex = true });
        Assert.Equal("Hello \n.", _sut.ApplyCorrections("Hello new line."));
    }

    [Fact]
    public void ApplyCorrections_DoesNotInterpretOriginalAsRegex()
    {
        _sut.UpsertCorrection(@"\sDoppelpunkt", ":", caseSensitive: false);

        var result = _sut.ApplyCorrections("Text Doppelpunkt Beispiel");

        Assert.Equal("Text Doppelpunkt Beispiel", result);
    }

    [Theory]
    [InlineData(@"\s+Doppelpunkt\b", ":", "Text  Doppelpunkt Beispiel", "Text: Beispiel")]
    [InlineData(@"\s+Neue Zeile\s+", @"\n", "Erste Neue Zeile Zweite", "Erste\nZweite")]
    [InlineData(@"\d{2,}", "#", "Code 123 Ende", "Code # Ende")]
    public void ApplyCorrections_UsesRegexForOptInEntries(
        string pattern,
        string replacement,
        string input,
        string expected)
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "regex",
            EntryType = DictionaryEntryType.Correction,
            Original = pattern,
            Replacement = replacement,
            IsRegex = true
        });

        var result = _sut.ApplyCorrections(input);

        Assert.Equal(expected, result);
        Assert.Equal(1, Assert.Single(_sut.Entries).UsageCount);
    }

    [Fact]
    public void ApplyCorrections_SkipsInvalidPersistedRegex()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "invalid-regex",
            EntryType = DictionaryEntryType.Correction,
            Original = "[",
            Replacement = "replacement",
            IsRegex = true
        });

        var result = _sut.ApplyCorrections("keep this text");

        Assert.Equal("keep this text", result);
        Assert.Equal(0, Assert.Single(_sut.Entries).UsageCount);
    }

    [Fact]
    public void CompiledCorrections_AreReusableAndSkipInvalidRegex()
    {
        _sut.AddEntry(new DictionaryEntry { Id = "invalid-regex", EntryType = DictionaryEntryType.Correction,
            Original = "[", Replacement = "replacement", IsRegex = true });
        _sut.UpsertCorrection("kubernets", "Kubernetes", caseSensitive: false);
        _sut.UpsertCorrection("teh", "the", caseSensitive: false);

        var corrections = DictionaryService.CompileCorrections(_sut.Entries.ToArray());

        Assert.Equal("the Kubernetes cluster", corrections.Apply("teh kubernets cluster"));
        Assert.Equal("keep [this]", corrections.Apply("keep [this]"));
        Assert.All(_sut.Entries, entry => Assert.Equal(0, entry.UsageCount));
    }

    [Fact]
    public void CorrectionThatWouldMultiplyTheTextIsSkipped()
    {
        var expansion = new string('x', 10_000);
        DictionaryEntry[] entries =
        [
            new() { Id = "everywhere", EntryType = DictionaryEntryType.Correction, Original = "(?:)", Replacement = expansion, IsRegex = true },
            new() { Id = "typo", EntryType = DictionaryEntryType.Correction, Original = "teh", Replacement = "the" },
        ];

        var corrections = DictionaryService.CompileCorrections(entries);

        Assert.Equal("the text stays short", corrections.Apply("teh text stays short"));
        Assert.Equal(0, corrections.SuspendedRules);
    }

    [Fact]
    public void LongReplacementOfAShortDictationIsStillApplied()
    {
        var signature = new string('s', 10_000);
        var corrections = DictionaryService.CompileCorrections([new DictionaryEntry
            { Id = "signature", EntryType = DictionaryEntryType.Correction, Original = "my signature", Replacement = signature }]);

        Assert.Equal(signature, corrections.Apply("my signature"));
    }

    [Fact]
    public void CorrectionThatRanOutOfTimeIsSetAsideForLaterTexts()
    {
        DictionaryEntry[] entries =
        [
            new() { Id = "slow", EntryType = DictionaryEntryType.Correction, Original = "(a+)+$", Replacement = "b", IsRegex = true },
            new() { Id = "typo", EntryType = DictionaryEntryType.Correction, Original = "teh", Replacement = "the" },
        ];
        var corrections = DictionaryService.CompileCorrections(entries);
        var input = "teh " + new string('a', 40) + "!";

        Assert.Equal("the " + new string('a', 40) + "!", corrections.Apply(input));
        Assert.Equal(1, corrections.SuspendedRules);
        Assert.Equal("the " + new string('a', 40) + "!", corrections.Apply(input));
        Assert.Equal(1, corrections.SuspendedRules);
    }

    [Fact]
    public void CorrectionsStopOnceTheirTimeBudgetIsSpent()
    {
        var entries = Enumerable.Range(0, 8).Select(index => new DictionaryEntry
        {
            Id = "slow" + index, EntryType = DictionaryEntryType.Correction, Original = "(a+)+" + new string('$', index + 1),
            Replacement = "b", IsRegex = true
        }).ToArray();
        var corrections = DictionaryService.CompileCorrections(entries);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        corrections.Apply(new string('a', 40) + "!");

        // Each rule may take 250 ms; the budget of one second leaves the rest out.
        Assert.InRange(corrections.SuspendedRules, 1, 6);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.9), clock.Elapsed.ToString());
    }

    [Fact]
    public void ApplyCorrections_TreatsReplacementTokensLiterallyInRegexMode()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "regex",
            EntryType = DictionaryEntryType.Correction,
            Original = "(command)",
            Replacement = "$1",
            IsRegex = true
        });

        var result = _sut.ApplyCorrections("before command after");

        Assert.Equal("before $1 after", result);
    }

    [Fact]
    public void ApplyCorrections_OnlyIncrementsUsageForWholePatternMatch()
    {
        _sut.UpsertCorrection("he", "HE", caseSensitive: false);

        var result = _sut.ApplyCorrections("theater");

        Assert.Equal("theater", result);
        Assert.Equal(0, Assert.Single(_sut.Entries).UsageCount);
    }

    [Fact]
    public void ApplyCorrections_ReplacesChinesePhraseWithoutWhitespace()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Correction,
            Original = "北京",
            Replacement = "上海"
        });

        var result = _sut.ApplyCorrections("我想去北京吃饭");

        Assert.Equal("我想去上海吃饭", result);
    }

    [Fact]
    public void ApplyCorrections_ReplacesCjkCompatibilityIdeographWithoutWhitespace()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Correction,
            Original = "\uF900",
            Replacement = "compat"
        });

        var result = _sut.ApplyCorrections("before\uF900after");

        Assert.Equal("beforecompatafter", result);
    }

    [Fact]
    public void GetTermsForPrompt_ReturnsCommaSeparated()
    {
        _sut.AddEntry(new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "React" });
        _sut.AddEntry(new DictionaryEntry { Id = "2", EntryType = DictionaryEntryType.Term, Original = "Vue" });

        var result = _sut.GetTermsForPrompt();
        Assert.Equal("React, Vue", result);
    }

    [Fact]
    public void GetTermsForPrompt_ReturnsNull_WhenNoTerms()
    {
        Assert.Null(_sut.GetTermsForPrompt());
    }

    [Fact]
    public void SetTerms_AppendsNormalizedTerms()
    {
        _sut.SetTerms([" TypeWhisper ", "WhisperKit", "typewhisper"], replaceExisting: false);
        _sut.SetTerms(["Kubernetes"], replaceExisting: false);

        Assert.Equal(["TypeWhisper", "WhisperKit", "Kubernetes"], _sut.GetEnabledTerms());
    }

    [Fact]
    public void SetTerms_ReplacesExistingTerms()
    {
        _sut.SetTerms(["TypeWhisper", "WhisperKit"], replaceExisting: false);
        _sut.SetTerms(["Kubernetes"], replaceExisting: true);

        Assert.Equal(["Kubernetes"], _sut.GetEnabledTerms());
    }

    [Fact]
    public void RemoveAllTerms_LeavesCorrections()
    {
        _sut.SetTerms(["TypeWhisper"], replaceExisting: false);
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "correction",
            EntryType = DictionaryEntryType.Correction,
            Original = "typo",
            Replacement = "term"
        });

        _sut.RemoveAllTerms();

        Assert.Empty(_sut.GetEnabledTerms());
        Assert.Single(_sut.Entries);
        Assert.Equal(DictionaryEntryType.Correction, _sut.Entries[0].EntryType);
    }

    [Fact]
    public void DeleteTerm_RemovesSingleTermCaseInsensitively()
    {
        _sut.SetTerms(["TypeWhisper", "WhisperKit", "Raycast"], replaceExisting: true);

        var deleted = _sut.DeleteTerm("typewhisper");

        Assert.True(deleted);
        Assert.Equal(["WhisperKit", "Raycast"], _sut.GetEnabledTerms());
    }

    [Fact]
    public void UpsertCorrection_UpdatesExistingCaseInsensitivelyAndEnablesIt()
    {
        _sut.UpsertCorrection("teh", "the", caseSensitive: false);
        _sut.UpsertCorrection("TEH", "The", caseSensitive: true);

        var correction = Assert.Single(_sut.GetEnabledCorrections());
        Assert.Equal("TEH", correction.Original);
        Assert.Equal("The", correction.Replacement);
        Assert.True(correction.CaseSensitive);
        Assert.True(correction.IsEnabled);
    }

    [Fact]
    public void DeleteCorrection_RemovesSingleCorrectionCaseInsensitively()
    {
        _sut.UpsertCorrection("teh", "the", caseSensitive: false);
        _sut.UpsertCorrection("um", "", caseSensitive: false);

        var deleted = _sut.DeleteCorrection("TEH");

        Assert.True(deleted);
        var remaining = Assert.Single(_sut.GetEnabledCorrections());
        Assert.Equal("um", remaining.Original);
    }

    [Fact]
    public void LearnedLiteralCorrectionsDoNotUpdateOrSuppressRegexRules()
    {
        var regex = new DictionaryEntry
        {
            Id = "regex", EntryType = DictionaryEntryType.Correction,
            Original = "teh", Replacement = "regex replacement", IsRegex = true, UsageCount = 7
        };
        _sut.AddEntry(regex);
        regex = Assert.Single(_sut.Entries);
        _sut.LearnCorrection("teh", "the");
        _sut.LearnCorrection("TEH", "The");
        Assert.Equal(regex, Assert.Single(_sut.Entries, entry => entry.IsRegex));
        var literal = Assert.Single(_sut.Entries, entry => !entry.IsRegex);
        Assert.Equal("The", literal.Replacement);
        Assert.Equal(1, literal.UsageCount);

        _sut.DeleteEntry(literal.Id);
        var learned = _sut.LearnCorrections([new CorrectionSuggestion("teh", "the")]);
        Assert.Single(learned);
        var reloaded = new DictionaryService(_filePath);
        Assert.Equal(regex, Assert.Single(reloaded.Entries, entry => entry.IsRegex));
        Assert.Equal("the", Assert.Single(reloaded.Entries, entry => !entry.IsRegex).Replacement);
    }

    [Fact]
    public void LearnCorrection_AddsNewCorrection()
    {
        _sut.LearnCorrection("kubernets", "Kubernetes");

        Assert.Single(_sut.Entries);
        Assert.Equal(DictionaryEntryType.Correction, _sut.Entries[0].EntryType);
        Assert.Equal("kubernets", _sut.Entries[0].Original);
        Assert.Equal("Kubernetes", _sut.Entries[0].Replacement);
        Assert.Equal(DictionaryEntrySource.Manual, _sut.Entries[0].Source);
    }

    [Fact]
    public void LearnCorrection_UpdatesExisting()
    {
        _sut.LearnCorrection("kubernets", "Kubernets");
        _sut.LearnCorrection("kubernets", "Kubernetes");

        Assert.Single(_sut.Entries);
        Assert.Equal("Kubernetes", _sut.Entries[0].Replacement);
        Assert.Equal(1, _sut.Entries[0].UsageCount);
    }

    [Fact]
    public void LearnCorrections_AddsOnlyNewCorrectionsAndReturnsLearned()
    {
        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("teh", "the"),
            new CorrectionSuggestion("recieve", "receive")
        ]);

        Assert.Equal(2, learned.Count);
        Assert.Equal(["teh", "recieve"], learned.Select(c => c.Original).ToArray());
        Assert.Equal(["the", "receive"], learned.Select(c => c.Replacement).ToArray());
        Assert.Equal(2, _sut.Entries.Count);
        Assert.All(_sut.Entries, entry => Assert.Equal(DictionaryEntryType.Correction, entry.EntryType));
        Assert.All(_sut.Entries, entry => Assert.Equal(DictionaryEntrySource.AutoLearned, entry.Source));
    }

    [Fact]
    public void AutoLearnedSource_SurvivesRestart()
    {
        _sut.LearnCorrections([new CorrectionSuggestion("teh", "the")]);

        var reloaded = new DictionaryService(_filePath);

        Assert.Equal(DictionaryEntrySource.AutoLearned, Assert.Single(reloaded.Entries).Source);
    }

    [Fact]
    public void LearnCorrections_AllowsInternalHyphenatedWords()
    {
        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("Premium-Funktionalität", "Premiun-Funktionalität")
        ]);

        var correction = Assert.Single(learned);
        Assert.Equal("Premium-Funktionalität", correction.Original);
        Assert.Equal("Premiun-Funktionalität", correction.Replacement);
        var entry = Assert.Single(_sut.Entries);
        Assert.Equal("Premium-Funktionalität", entry.Original);
        Assert.Equal("Premiun-Funktionalität", entry.Replacement);
    }

    [Fact]
    public void LearnCorrections_SkipsExistingAndDoesNotOverwrite()
    {
        _sut.LearnCorrection("teh", "THE");

        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("TEH", "the"),
            new CorrectionSuggestion("kubernets", "Kubernetes")
        ]);

        Assert.Single(learned);
        Assert.Equal("kubernets", learned[0].Original);
        Assert.Equal(2, _sut.Entries.Count);
        Assert.Equal("THE", _sut.Entries.First(e => e.Original == "teh").Replacement);
    }

    [Fact]
    public void LearnCorrections_SkipsDuplicateSuggestions()
    {
        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("teh", "the"),
            new CorrectionSuggestion("TEH", "the")
        ]);

        Assert.Single(learned);
        Assert.Single(_sut.Entries);
    }

    [Fact]
    public void LearnCorrections_SkipsCaseOnlySuggestions()
    {
        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("hello", "Hello"),
            new CorrectionSuggestion("teh", "the")
        ]);

        var correction = Assert.Single(learned);
        Assert.Equal("teh", correction.Original);
        var entry = Assert.Single(_sut.Entries);
        Assert.Equal("teh", entry.Original);
    }

    [Fact]
    public void LearnCorrections_SkipsUnsafeReplacementExpansion()
    {
        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("Premium", "Premium.\rhjk"),
            new CorrectionSuggestion("teh", "the")
        ]);

        var correction = Assert.Single(learned);
        Assert.Equal("teh", correction.Original);
        Assert.Equal("the", correction.Replacement);
        var entry = Assert.Single(_sut.Entries);
        Assert.Equal("teh", entry.Original);
    }

    [Fact]
    public void LearnCorrections_ReturnsLearnedWhenEntriesChangedSubscriberThrows()
    {
        _sut.EntriesChanged += () => throw new InvalidOperationException("UI thread mismatch");

        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("teh", "the")
        ]);

        var correction = Assert.Single(learned);
        Assert.Equal("teh", correction.Original);
        Assert.Equal("the", correction.Replacement);
    }

    [Fact]
    public void UndoLearnedCorrections_RemovesOnlyLearnedEntries()
    {
        _sut.LearnCorrection("existing", "Existing");
        var learned = _sut.LearnCorrections([
            new CorrectionSuggestion("teh", "the"),
            new CorrectionSuggestion("recieve", "receive")
        ]);

        _sut.UndoLearnedCorrections([learned[0], learned[1] with { Replacement = "different" }]);

        var remaining = Assert.Single(_sut.Entries);
        Assert.Equal("existing", remaining.Original);
    }

    [Fact]
    public void UpdateEntry_ModifiesEntry()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "React"
        });

        _sut.UpdateEntry(_sut.Entries[0] with { Original = "React.js", CaseSensitive = true });

        Assert.Equal("React.js", _sut.Entries[0].Original);
        Assert.True(_sut.Entries[0].CaseSensitive);
    }

    [Fact]
    public void UpdateEntry_RefreshesUpdatedAt()
    {
        var originalUpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "React",
            UpdatedAt = originalUpdatedAt
        });

        _sut.UpdateEntry(_sut.Entries[0] with { Original = "React.js" });

        Assert.True(_sut.Entries[0].UpdatedAt > originalUpdatedAt);
    }

    [Fact]
    public void UpdateEntry_KeepsUpdatedAtMonotonic()
    {
        var futureUpdatedAt = DateTime.UtcNow.Date.AddHours(DateTime.UtcNow.Hour + 2);
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "React",
            UpdatedAt = futureUpdatedAt
        });

        _sut.UpdateEntry(_sut.Entries[0] with { Original = "React.js" });

        Assert.Equal(futureUpdatedAt.AddMilliseconds(2), _sut.Entries[0].UpdatedAt);
    }

    [Fact]
    public void LegacyEntriesMissingUpdatedAtUseCreatedAt()
    {
        var createdAt = new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.WriteAllText(_filePath, $$"""
        [
          {
            "Id": "legacy",
            "EntryType": 0,
            "Original": "React",
            "CreatedAt": "{{createdAt:O}}"
          }
        ]
        """);
        var sut = new DictionaryService(_filePath);

        var entry = Assert.Single(sut.Entries);

        Assert.Equal(createdAt, entry.UpdatedAt);
    }

    [Fact]
    public void MissingAndUnknownSourcesDefaultToManual()
    {
        File.WriteAllText(_filePath, """
        [
          { "Id": "missing", "EntryType": 1, "Original": "teh", "Replacement": "the" },
          { "Id": "unknown", "EntryType": 1, "Original": "recieve", "Replacement": "receive", "Source": "futureValue" }
        ]
        """);

        var entries = new DictionaryService(_filePath).Entries;

        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal(DictionaryEntrySource.Manual, entry.Source));
        Assert.All(entries, entry => Assert.False(entry.IsRegex));
    }

    [Fact]
    public void ApplyCorrections_IncrementsUsageWithoutChangingUpdatedAt()
    {
        var updatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Correction,
            Original = "teh",
            Replacement = "the",
            UpdatedAt = updatedAt
        });

        _sut.ApplyCorrections("teh");

        Assert.Equal(1, _sut.Entries[0].UsageCount);
        Assert.Equal(updatedAt, _sut.Entries[0].UpdatedAt);
    }

    [Fact]
    public void EntriesChanged_FiresOnModification()
    {
        var fired = 0;
        _sut.EntriesChanged += () => fired++;

        _sut.AddEntry(new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "React" });
        _sut.DeleteEntry("1");

        Assert.Equal(2, fired);
    }

    [Fact]
    public void CorruptFile_ReportsLoadFailureAndRefusesEveryWrite()
    {
        File.WriteAllText(_filePath, "{ not a dictionary");
        var original = File.ReadAllBytes(_filePath);
        var service = new DictionaryService(_filePath);
        var changed = 0;
        service.EntriesChanged += () => changed++;

        Assert.Empty(service.Entries);
        Assert.IsType<JsonException>(service.LoadError);

        service.AddEntry(new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "React" });
        service.SetTerms(["Vue"], replaceExisting: true);
        Assert.Empty(service.LearnCorrections([new CorrectionSuggestion("teh", "the")]));
        Assert.False(service.DeleteTerm("React"));
        Assert.False(service.TryReplaceAll([new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "React" }]));

        Assert.Equal(original, File.ReadAllBytes(_filePath));
        Assert.Empty(service.Entries);
        Assert.NotNull(service.LastSaveError);
        Assert.Equal(0, changed);
    }

    [Fact]
    public void CorruptFile_AcceptsWritesAgainOnceRepairedAndReloaded()
    {
        File.WriteAllText(_filePath, "{ not a dictionary");
        var service = new DictionaryService(_filePath);
        Assert.Empty(service.Entries);
        Assert.NotNull(service.LoadError);
        Assert.False(service.Reload());

        File.WriteAllText(_filePath, "[]");
        Assert.True(service.Reload());
        Assert.Null(service.LoadError);

        service.AddEntry(new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "React" });

        Assert.Null(service.LastSaveError);
        Assert.Equal("React", Assert.Single(new DictionaryService(_filePath).Entries).Original);
    }

    [Fact]
    public void LockedFile_ReportsLoadFailureAndIsNotOverwrittenOnceReleased()
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows enforces an exclusive open.
        _sut.AddEntry(new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "React" });
        var original = File.ReadAllBytes(_filePath);
        var service = new DictionaryService(_filePath);
        var changed = 0;
        service.EntriesChanged += () => changed++;

        using (new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(service.Entries);
            Assert.IsAssignableFrom<IOException>(service.LoadError);
            Assert.False(service.Reload());
        }

        // The sync client let go, but the catalog was never read: writing now would keep only the new entry.
        service.AddEntry(new DictionaryEntry { Id = "2", EntryType = DictionaryEntryType.Term, Original = "Vue" });
        Assert.False(service.TryReplaceAll([]));
        Assert.Equal(original, File.ReadAllBytes(_filePath));
        Assert.Empty(service.Entries);
        Assert.Equal(0, changed);

        Assert.True(service.Reload());
        Assert.Null(service.LoadError);
        Assert.Equal(1, changed);
        Assert.Equal("React", Assert.Single(service.Entries).Original);

        service.AddEntry(new DictionaryEntry { Id = "2", EntryType = DictionaryEntryType.Term, Original = "Vue" });
        Assert.Null(service.LastSaveError);
        Assert.Equal(2, changed);
        Assert.Equal(2, new DictionaryService(_filePath).Entries.Count);
    }

    [Fact]
    public void FailedSave_RestoresTheCacheAndRaisesNoEvent()
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows refuses to replace an open file.
        _sut.AddEntry(new DictionaryEntry { Id = "1", EntryType = DictionaryEntryType.Term, Original = "React" });
        var changed = 0;
        _sut.EntriesChanged += () => changed++;

        using (new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            _sut.AddEntry(new DictionaryEntry { Id = "2", EntryType = DictionaryEntryType.Term, Original = "Vue" });

        Assert.NotNull(_sut.LastSaveError);
        Assert.Equal(0, changed);
        Assert.Equal("React", Assert.Single(_sut.Entries).Original);
        Assert.Equal("React", Assert.Single(new DictionaryService(_filePath).Entries).Original);
    }

    public void Dispose()
    {
        if (File.Exists(_filePath)) File.Delete(_filePath);
    }
}
