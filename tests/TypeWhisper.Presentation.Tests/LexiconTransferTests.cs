using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Sync;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI;
using Xunit;

public sealed class LexiconTransferTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "typewhisper-lexicon-transfer-" + Guid.NewGuid().ToString("N"));
    private string DictionaryPath => Path.Combine(_directory, "dictionary.json");
    private string SnippetPath => Path.Combine(_directory, "snippets.json");
    private static readonly DateTime SavedAt = new(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc);
    private static DictionaryEntry Word(string id, string value) => new() { Id = id, Original = value, EntryType = DictionaryEntryType.Term, CreatedAt = SavedAt, UpdatedAt = SavedAt };
    private static Snippet Snippet(string id, string trigger) => new() { Id = id, Trigger = trigger, Replacement = "Hello\n{date}", CreatedAt = SavedAt, UpdatedAt = SavedAt };

    [Fact]
    public void WindowsExportRoundTripPreservesFieldsAndRemainsReadableByCore()
    {
        var entry = Word("word", "TypeWhisper") with { CtcMinSimilarity = .65f, IsEnabled = false, UsageCount = 7 };
        var json = LexiconTransfer.WriteDictionary([entry]);
        Assert.Equal(entry, Assert.Single(LexiconTransfer.ReadDictionary(json)));
        Assert.Equal(entry, Assert.Single(JsonSerializer.Deserialize<DictionaryEntry[]>(json)!));
        var snippet = Snippet("snippet", "signature") with { CaseSensitive = true, Tags = "mail, work", UsageCount = 11 };
        Assert.Equal(snippet, Assert.Single(LexiconTransfer.ReadSnippets(LexiconTransfer.WriteSnippets([snippet]))));
    }

    [Fact]
    public void VerifiedMacDictionaryExportPreservesEnabledProvenanceAndCtcThreshold()
    {
        const string json = """
            [{"type":"term","original":"TypeWhisper","caseSensitive":false,"isEnabled":false,"ctcMinSimilarity":0.65},
             {"type":"correction","original":"type whisper","replacement":"TypeWhisper","caseSensitive":true,"isEnabled":true,"source":"autoLearned"}]
            """;
        var entries = LexiconTransfer.ReadDictionary(json);
        Assert.Equal(2, entries.Length);
        Assert.Equal(DictionaryEntryType.Term, entries[0].EntryType);
        Assert.False(entries[0].IsEnabled);
        Assert.Equal(.65f, entries[0].CtcMinSimilarity);
        Assert.Equal(DictionaryEntrySource.AutoLearned, entries[1].Source);
        Assert.True(entries[1].CaseSensitive);
        Assert.Equal("TypeWhisper", entries[1].Replacement);
        Assert.NotEqual(entries[0].Id, entries[1].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportedTermsIgnoreRegexFlag(bool macFormat)
    {
        var json = macFormat ? """[{"type":"term","original":"[","isRegex":true}]"""
            : LexiconTransfer.WriteDictionary([Word("term", "[") with { IsRegex = true }]);
        var term = Assert.Single(LexiconTransfer.ReadDictionary(json));
        Assert.Equal(DictionaryEntryType.Term, term.EntryType);
        Assert.Equal("[", term.Original);
        Assert.False(term.IsRegex);
    }

    [Fact]
    public void RegexPatternsStayDistinctThroughImportAndEditing()
    {
        var digit = Word("digit", @"\d") with { EntryType = DictionaryEntryType.Correction, Replacement = "#", IsRegex = true };
        var other = digit with { Id = "other", Original = @"\D" };
        var literal = digit with { Id = "literal", IsRegex = false };
        var entries = LexiconTransfer.ReadDictionary(LexiconTransfer.WriteDictionary([digit, other, literal]));
        Assert.Equal(3, entries.Length);
        var macEntries = LexiconTransfer.ReadDictionary("""
            [{"type":"correction","original":"\\d","replacement":"#","isRegex":true},
             {"type":"correction","original":"\\D","replacement":"#","isRegex":true},
             {"type":"correction","original":"\\d","replacement":"literal","isRegex":false}]
            """);
        Assert.Equal(3, macEntries.Length);
        Assert.Equal(2, macEntries.Count(entry => entry.IsRegex));
        Directory.CreateDirectory(_directory);
        File.WriteAllText(DictionaryPath, LexiconTransfer.WriteDictionary(entries));
        var store = new Lexicon(DictionaryPath, SnippetPath);
        var draft = Assert.Single(store.Entries, entry => entry.IsRegex && entry.Key == @"\D");
        Assert.Null(store.Save(draft with { Value = "changed" }));
        Assert.Equal(3, store.Entries.Count);
        Assert.Equal(2, store.Entries.Count(entry => entry.IsRegex));
        Assert.NotNull(store.Save(draft with { Key = @"\d" }));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"Id\":\"a\",\"EntryType\":99,\"Original\":\"word\"}]")]
    [InlineData("[{\"Id\":\"a\",\"EntryType\":0,\"Original\":\"word\",\"FutureFlag\":true}]")]
    [InlineData("[{\"Id\":\"a\",\"EntryType\":0,\"Original\":\"word\",\"original\":\"other\"}]")]
    [InlineData("[{\"Id\":\"a\",\"EntryType\":0,\"Original\":\"word\",\"Source\":\"future\"}]")]
    [InlineData("[{\"type\":\"future\",\"original\":\"word\"}]")]
    [InlineData("[{\"type\":\"term\",\"original\":\"word\",\"ctcMinSimilarity\":1.01}]")]
    [InlineData("[{\"type\":\"term\",\"original\":\"word\",\"ctcMinSimilarity\":-0.01}]")]
    [InlineData("[{\"Id\":\"a\",\"EntryType\":1,\"Original\":\"word\"}]")]
    public void UnknownOrMalformedDictionaryInputFailsWithoutPartialImport(string json)
    {
        Directory.CreateDirectory(_directory);
        var original = LexiconTransfer.WriteDictionary([Word("existing", "Existing")]);
        File.WriteAllText(DictionaryPath, original);
        var store = new Lexicon(DictionaryPath, SnippetPath);
        Assert.NotNull(store.Import(json, snippets: false, replace: true));
        Assert.Equal(original, File.ReadAllText(DictionaryPath));
        Assert.Equal("Existing", Assert.Single(store.Entries).Key);
    }

    [Fact]
    public void AddSkipsExistingEntriesAndReplacePreservesTermPacks()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(DictionaryPath, LexiconTransfer.WriteDictionary([Word("existing", "Existing"), Word("pack:test:term", "Packed")]));
        var store = new Lexicon(DictionaryPath, SnippetPath);
        var import = LexiconTransfer.WriteDictionary([Word("new", "existing")]);
        Assert.Null(store.Import(import, snippets: false, replace: false));
        Assert.Equal((0, 1), store.LastImport);
        Assert.Contains(store.Entries, entry => !entry.FromPack && entry.Key == "Existing");
        Assert.Equal(2, store.Entries.Count);
        Assert.Null(store.Import(import, snippets: false, replace: true));
        Assert.Equal(2, store.Entries.Count);
        Assert.Contains(store.Entries, entry => entry.FromPack && entry.Key == "Packed");
        Assert.Contains(store.Entries, entry => !entry.FromPack && entry.Key == "existing");
    }

    [Fact]
    public void SnippetImportPreservesCountersAndRejectsUnknownFieldsDuplicatesAndInvalidDates()
    {
        var entry = Snippet("one", "signature") with { UsageCount = 9 };
        Assert.Equal(9, Assert.Single(LexiconTransfer.ReadSnippets(LexiconTransfer.WriteSnippets([entry]))).UsageCount);
        Assert.Throws<JsonException>(() => LexiconTransfer.AddSnippet([entry], Snippet("two", "SIGNATURE")));
        Assert.Throws<JsonException>(() => LexiconTransfer.ReadSnippets("[{\"Id\":\"s\",\"Trigger\":\"hello\",\"Replacement\":\"world\",\"Future\":true}]"));
        Assert.Throws<JsonException>(() => LexiconTransfer.ReadSnippets(LexiconTransfer.WriteSnippets([entry with { Replacement = "{date:%}" }])));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddedEntriesGetTheCurrentDateAndExistingOnesStayAsTheyAre(bool snippets)
    {
        Directory.CreateDirectory(_directory);
        // "renamed" has the ID that the file still uses for the phrase it had before.
        File.WriteAllText(DictionaryPath, LexiconTransfer.WriteDictionary([Word("one", "Kept"), Word("two", "renamed")]));
        File.WriteAllText(SnippetPath, LexiconTransfer.WriteSnippets([Snippet("one", "Kept"), Snippet("two", "renamed")]));
        var store = new Lexicon(DictionaryPath, SnippetPath);
        var before = DateTime.UtcNow;
        Assert.Null(store.Import(snippets
            ? LexiconTransfer.WriteSnippets([Snippet("one", "kept") with { Replacement = "other" }, Snippet("two", "before") with { UsageCount = 4 }, Snippet("three", "deleted")])
            : LexiconTransfer.WriteDictionary([Word("one", "kept") with { IsEnabled = false }, Word("two", "before") with { UsageCount = 4 }, Word("three", "deleted")]),
            snippets, replace: false));

        Assert.Equal((2, 1), store.LastImport);
        var entries = Read(snippets);
        Assert.Equal(["Kept", "renamed", "before", "deleted"], entries.Select(entry => entry.Key));
        Assert.Equal(4, entries.Select(entry => entry.Id).Distinct().Count());
        Assert.Equal(["one", "two", "three"], new[] { entries[0].Id, entries[1].Id, entries[3].Id });
        Assert.All(entries[..2], entry => Assert.Equal(SavedAt, entry.UpdatedAt));
        Assert.All(entries[2..], entry => { Assert.InRange(entry.UpdatedAt, before, DateTime.UtcNow); Assert.Equal(SavedAt, entry.CreatedAt); });
        Assert.Equal(4, entries[2].UsageCount);
        Assert.Equal(new[] { true, true, true, true }, entries.Select(entry => entry.IsEnabled));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacingKeepsTheDateOfUnchangedEntriesAndRaisesThatOfChangedOnes(bool snippets)
    {
        Directory.CreateDirectory(_directory);
        // Another device's clock can be ahead.
        var ahead = DateTime.UtcNow.Date.AddHours(DateTime.UtcNow.Hour + 2);
        File.WriteAllText(DictionaryPath, LexiconTransfer.WriteDictionary([Word("one", "same"), Word("two", "changed"), Word("three", "ahead") with { UpdatedAt = ahead }, Word("four", "gone")]));
        File.WriteAllText(SnippetPath, LexiconTransfer.WriteSnippets([Snippet("one", "same"), Snippet("two", "changed"), Snippet("three", "ahead") with { UpdatedAt = ahead }, Snippet("four", "gone")]));
        var store = new Lexicon(DictionaryPath, SnippetPath);
        var old = SavedAt.AddYears(-1); var before = DateTime.UtcNow.AddMilliseconds(-1);
        Assert.Null(store.Import(snippets
            ? LexiconTransfer.WriteSnippets([Snippet("one", "same") with { CreatedAt = old, UpdatedAt = old, UsageCount = 3 }, Snippet("two", "changed") with { Tags = "mail" }, Snippet("three", "ahead") with { Tags = "mail" }])
            : LexiconTransfer.WriteDictionary([Word("one", "same") with { CreatedAt = old, UpdatedAt = old, UsageCount = 3 }, Word("two", "changed") with { IsEnabled = false }, Word("three", "ahead") with { IsEnabled = false }]),
            snippets, replace: true));

        var entries = Read(snippets);
        Assert.Equal(["same", "changed", "ahead"], entries.Select(entry => entry.Key));
        Assert.Equal((SavedAt, old, 3), (entries[0].UpdatedAt, entries[0].CreatedAt, entries[0].UsageCount));
        Assert.InRange(entries[1].UpdatedAt, before, DateTime.UtcNow.AddMilliseconds(1));
        Assert.Equal(ahead.AddMilliseconds(1), entries[2].UpdatedAt);
    }

    // Another device's clock can be ahead. An edit dated before the entry would lose on every other device.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedEditIsNewerThanAnEntryDatedAhead(bool snippets)
    {
        Directory.CreateDirectory(_directory);
        var ahead = DateTime.UtcNow.Date.AddHours(DateTime.UtcNow.Hour + 2);
        File.WriteAllText(DictionaryPath, LexiconTransfer.WriteDictionary([Word("one", "entry") with { UpdatedAt = ahead }]));
        File.WriteAllText(SnippetPath, LexiconTransfer.WriteSnippets([Snippet("one", "entry") with { UpdatedAt = ahead }]));
        var store = new Lexicon(DictionaryPath, SnippetPath);

        Assert.Null(store.Save(store.Entries.Single(entry => entry.Kind == LexiconKind.Snippet == snippets) with { Enabled = false }));

        var saved = Assert.Single(Read(snippets));
        Assert.Equal((ahead.AddMilliseconds(1), false), (saved.UpdatedAt, saved.IsEnabled));
    }

    [Fact]
    public void ImportedRegularExpressionsExistOnlyWithTheSamePattern()
    {
        DictionaryEntry Regex(string id, string pattern) => Word(id, pattern) with { EntryType = DictionaryEntryType.Correction, Replacement = "x", IsRegex = true };
        var result = LexiconTransfer.ImportDictionary([Regex("one", @"\d"), Word("word", @"\S")], [Regex("a", @"\D"), Regex("b", @"\d"), Regex("c", @"\S")], replace: false);
        Assert.Equal([@"\d", @"\S", @"\D", @"\S"], result.Entries.Select(entry => entry.Original));
        Assert.Equal((2, 1), (result.Added, result.Skipped));
    }

    // The deletion is in the sync folder, and the export is older. Importing must bring the entry back everywhere.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportedEntryWinsAgainstItsEarlierDeletion(bool snippets, bool replace)
    {
        var cloud = Path.Combine(_directory, "cloud"); Directory.CreateDirectory(cloud);
        PersistedCloudFolderSync Client(string name)
        {
            Directory.CreateDirectory(Path.Combine(_directory, name));
            var client = new PersistedCloudFolderSync(Path.Combine(_directory, name)); client.Configure(cloud, true); return client;
        }
        var file = snippets ? "snippets.json" : "dictionary.json"; var export = Path.Combine(_directory, "export.json");
        var store = new Lexicon(Path.Combine(_directory, "a", "dictionary.json"), Path.Combine(_directory, "a", "snippets.json"));
        var (a, b) = (Client("a"), Client("b"));
        var json = snippets ? LexiconTransfer.WriteSnippets([Snippet("one", "word")]) : LexiconTransfer.WriteDictionary([Word("one", "word")]);
        Assert.Null(store.Import(json, snippets, replace: false)); await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Assert.Null(store.Export(export, snippets)); Assert.Null(store.Import("[]", snippets, replace: true));
        await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Assert.Equal("[]", File.ReadAllText(Path.Combine(_directory, "b", file)));

        await Task.Delay(5);
        Assert.Null(store.Import(File.ReadAllText(export), snippets, replace));
        await a.SyncAsync(() => true); await b.SyncAsync(() => true); await a.SyncAsync(() => true);

        foreach (var device in new[] { "a", "b" }) Assert.Contains("\"word\"", File.ReadAllText(Path.Combine(_directory, device, file)));
    }

    private (string Id, string Key, bool IsEnabled, int UsageCount, DateTime CreatedAt, DateTime UpdatedAt)[] Read(bool snippets) => snippets
        ? LexiconTransfer.ReadSnippets(File.ReadAllText(SnippetPath)).Select(entry => (entry.Id, entry.Trigger, entry.IsEnabled, entry.UsageCount, entry.CreatedAt, entry.UpdatedAt)).ToArray()
        : LexiconTransfer.ReadDictionary(File.ReadAllText(DictionaryPath)).Select(entry => (entry.Id, entry.Original, entry.IsEnabled, entry.UsageCount, entry.CreatedAt, entry.UpdatedAt)).ToArray();

    [Fact]
    public void ImportWriteFailurePreservesInMemoryEntries()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(SnippetPath, LexiconTransfer.WriteSnippets([Snippet("old", "old phrase")]));
        var store = new Lexicon(DictionaryPath, SnippetPath);
        File.Delete(SnippetPath); Directory.CreateDirectory(SnippetPath);
        Assert.NotNull(store.Import(LexiconTransfer.WriteSnippets([Snippet("new", "new phrase")]), snippets: true, replace: true));
        Assert.Equal("old phrase", Assert.Single(store.Entries).Key);
    }

    [Fact]
    public void ExistingUnknownMetadataBlocksWritesInsteadOfDiscardingIt()
    {
        Directory.CreateDirectory(_directory);
        const string original = "[{\"Id\":\"s\",\"Trigger\":\"hello\",\"Replacement\":\"world\",\"Future\":true}]";
        File.WriteAllText(SnippetPath, original);
        var store = new Lexicon(DictionaryPath, SnippetPath);
        Assert.NotNull(store.Import("[]", snippets: true, replace: true));
        Assert.Equal(original, File.ReadAllText(SnippetPath));
    }

    [Fact]
    public void ExportExcludesPacksPreservesPersonalMetadataAndRejectsLiveStorageDestination()
    {
        Directory.CreateDirectory(_directory);
        var personal = Word("personal", "Personal") with { UsageCount = 5 };
        File.WriteAllText(DictionaryPath, LexiconTransfer.WriteDictionary([personal, Word("pack:example:term", "Packed")]));
        var store = new Lexicon(DictionaryPath, SnippetPath);
        var destination = Path.Combine(_directory, "export.json");
        Assert.Null(store.Export(destination, snippets: false));
        Assert.Equal(personal, Assert.Single(LexiconTransfer.ReadDictionary(File.ReadAllText(destination))));
        Assert.NotNull(store.Export(DictionaryPath, snippets: false));
        Assert.Equal(2, JsonSerializer.Deserialize<DictionaryEntry[]>(File.ReadAllText(DictionaryPath))!.Length);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void FailedAtomicExportCleansTemporaryFile()
    {
        Directory.CreateDirectory(_directory);
        var destination = Path.Combine(_directory, "destination"); Directory.CreateDirectory(destination);
        var error = Record.Exception(() => LexiconTransfer.WriteFile(destination, "[]"));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.True(Directory.Exists(destination));
        Assert.Empty(Directory.GetFileSystemEntries(destination));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
