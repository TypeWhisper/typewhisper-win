using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal enum LexiconKind { Word, Correction, Snippet }

// Dictionary entries and snippets use isolated development storage.
internal sealed record LexiconEntry(Guid Id, LexiconKind Kind, string Key,
    string Value = "", string Tags = "", bool CaseSensitive = false, bool Enabled = true, bool FromPack = false, float? CtcMinSimilarity = null, int UsageCount = 0, bool IsRegex = false);

internal sealed class Lexicon
{
    private readonly List<LexiconEntry> _entries = [];
    private DictionaryService? _dictionary;
    private SnippetService? _snippets;
    private string? _snippetLoadError;
    private string? _loadError;
    private readonly string? _dictionaryPath;
    private readonly string? _snippetPath;
    internal string? LastError { get; private set; }
    internal Lexicon(string? dictionaryPath = null, string? snippetPath = null)
    {
        _dictionaryPath = dictionaryPath; _snippetPath = snippetPath;
        if (snippetPath is not null)
        {
            try
            {
                if (File.Exists(snippetPath)) _ = LexiconTransfer.ReadSnippets(File.ReadAllText(snippetPath));
                _snippets = OpenSnippets(snippetPath);
                RefreshSnippets();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            { LastError = _snippetLoadError = Loc.T("Snippets could not be loaded: {0}", ex.Message); }
        }
        if (dictionaryPath is null) return;
        try
        {
            // Fail closed: do not overwrite a malformed dictionary with an empty cache.
            if (File.Exists(dictionaryPath))
            {
                _ = LexiconTransfer.ReadDictionary(File.ReadAllText(dictionaryPath), allowPackEntries: true);
            }
            _dictionary = OpenDictionary(dictionaryPath);
            RefreshDictionary();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { LastError = _loadError = Loc.T("Dictionary could not be loaded: {0}", ex.Message); }
    }

    // The services raise their event only after a successful write, so a dictation started after an edit saved
    // here never reuses the recording snapshot built before it.
    private static DictionaryService OpenDictionary(string path)
    {
        var dictionary = new DictionaryService(path);
        dictionary.EntriesChanged += DictationDictionarySnapshot.Invalidate;
        return dictionary;
    }
    private static SnippetService OpenSnippets(string path)
    {
        var snippets = new SnippetService(path);
        snippets.SnippetsChanged += DictationSnippetSnapshot.Invalidate;
        return snippets;
    }

    internal void ReloadDictionary()
    {
        if (_dictionaryPath is null) return;
        try
        {
            if (File.Exists(_dictionaryPath)) _ = LexiconTransfer.ReadDictionary(File.ReadAllText(_dictionaryPath), allowPackEntries: true);
            _dictionary = OpenDictionary(_dictionaryPath); RefreshDictionary(); _loadError = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { LastError = _loadError = Loc.T("Dictionary could not be loaded."); }
    }

    private static Guid UiId(string id) => new(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 16));
    private void RefreshSnippets()
    {
        if (_snippets is null) return;
        _entries.RemoveAll(e => e.Kind == LexiconKind.Snippet);
        _entries.AddRange(_snippets.Snippets.Select(e => new LexiconEntry(UiId(e.Id),
            LexiconKind.Snippet, e.Trigger, e.Replacement, e.Tags, e.CaseSensitive, e.IsEnabled, UsageCount: e.UsageCount)));
    }
    internal void ReloadSnippets()
    {
        if (_snippetPath is null) return;
        try
        {
            if (File.Exists(_snippetPath)) _ = LexiconTransfer.ReadSnippets(File.ReadAllText(_snippetPath));
            _snippets = OpenSnippets(_snippetPath); RefreshSnippets();
            if (LastError == _snippetLoadError) LastError = null;
            _snippetLoadError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { LastError = _snippetLoadError = Loc.T("Snippets could not be loaded: {0}", ex.Message); }
    }
    private void RefreshDictionary()
    {
        if (_dictionary is null) return;
        _entries.RemoveAll(e => e.Kind != LexiconKind.Snippet);
        _entries.AddRange(_dictionary.Entries.Select(e => new LexiconEntry(UiId(e.Id),
            e.EntryType == DictionaryEntryType.Term ? LexiconKind.Word : LexiconKind.Correction,
            e.Original, e.Replacement ?? "", e.Id.StartsWith("pack:", StringComparison.Ordinal) ? Loc.T("Term pack") : "",
            e.CaseSensitive, e.IsEnabled, e.Id.StartsWith("pack:", StringComparison.Ordinal), e.CtcMinSimilarity, e.UsageCount,
            e.EntryType == DictionaryEntryType.Correction && e.IsRegex)));
    }

    internal bool PackEnabled(string id) => _dictionary?.Entries.Any(e => e.Id.StartsWith($"pack:{id}:", StringComparison.Ordinal)) == true;
    private string DictionarySaveError(string fallback)
    {
        if (_dictionary?.LastSaveError is not CatalogChangedException) return fallback;
        ReloadDictionary();
        return _loadError ?? Loc.T("The dictionary changed elsewhere. Your edit was not saved. The list has been reloaded; review it and try again.");
    }

    internal string? SetPackEnabled(TermPack pack, bool enabled)
    {
        if (_loadError is not null) return LastError = _loadError;
        if (_dictionary is null) return LastError = Loc.T("Persistent dictionary is unavailable.");
        if (pack.RequiresCommercialLicense) return LastError = Loc.T("This pack requires commercial license integration.");
        var prefix = $"pack:{pack.Id}:";
        var updated = _dictionary.Entries.Where(e => !e.Id.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        // Keep per-pack ownership even when multiple packs contain the same word.
        // Removing one pack must not remove a personal term or another pack's term.
        if (enabled) updated.AddRange(pack.Terms.Distinct(StringComparer.OrdinalIgnoreCase).Select(term => new DictionaryEntry
        { Id = prefix + term, EntryType = DictionaryEntryType.Term, Original = term }));
        if (!_dictionary.TryReplaceAll(updated)) return LastError = DictionarySaveError(Loc.T("Could not save term pack selection."));
        RefreshDictionary(); LastError = null; return null;
    }
    internal IReadOnlyList<LexiconEntry> Entries => _entries.AsReadOnly();

    internal int PreviewImport(string json, bool snippets) => snippets
        ? LexiconTransfer.ReadSnippets(json).Length : LexiconTransfer.ReadDictionary(json).Length;

    internal AppImportReview ReviewAppImport(AppImportBatch batch, bool snippets, CancellationToken cancellationToken = default)
    {
        var path = (snippets ? _snippetPath : _dictionaryPath) ?? throw new InvalidOperationException(Loc.T("Persistent storage is unavailable."));
        return LexiconAppImport.Review(batch, snippets, ReviewedCatalogTransaction.Read(path), cancellationToken);
    }

    internal string? CommitAppImport(AppImportReview review)
    {
        try
        {
            if (review.Additions == 0) return Loc.T("No new entries to import.");
            var path = (review.IsSnippets ? _snippetPath : _dictionaryPath) ?? throw new InvalidOperationException(Loc.T("Persistent storage is unavailable."));
            ReviewedCatalogTransaction.Commit(path, review.Baseline, review.Json);
            if (review.IsSnippets) ReloadSnippets(); else ReloadDictionary();
            return LastError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return LastError = Loc.T("Import canceled: {0}", ex.Message); }
    }

    /// <summary>What the last successful import did with the entries of its file.</summary>
    internal (int Added, int Skipped) LastImport { get; private set; }

    internal string? Import(string json, bool snippets, bool replace)
    {
        if ((snippets ? _snippetLoadError : _loadError) is { } loadError) return LastError = loadError;
        try
        {
            if (snippets)
            {
                if (_snippets is null) return LastError = Loc.T("Persistent snippets are unavailable.");
                var imported = LexiconTransfer.ReadSnippets(json);
                var counts = (Added: 0, Skipped: 0);
                SnippetCatalogTransaction.Update(_snippetPath!, current =>
                {
                    var result = LexiconTransfer.ImportSnippets(current, imported, replace);
                    counts = (result.Added, result.Skipped);
                    return result.Entries;
                });
                ReloadSnippets(); LastImport = counts;
            }
            else
            {
                if (_dictionary is null) return LastError = Loc.T("Persistent dictionary is unavailable.");
                var result = LexiconTransfer.ImportDictionary(_dictionary.Entries, LexiconTransfer.ReadDictionary(json), replace);
                if (!_dictionary.TryReplaceAll(result.Entries)) return LastError = DictionarySaveError(Loc.T("Could not save imported dictionary. Existing entries are unchanged."));
                RefreshDictionary(); LastImport = (result.Added, result.Skipped);
            }
            return LastError = null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        { return LastError = Loc.T("Import canceled: {0}", ex.Message); }
    }

    internal string? Export(string path, bool snippets)
    {
        if ((snippets ? _snippetLoadError : _loadError) is { } loadError) return LastError = loadError;
        try
        {
            var destination = Path.GetFullPath(path);
            if (new[] { _dictionaryPath, _snippetPath }.Any(source => source is not null &&
                Path.GetFullPath(source).Equals(destination, StringComparison.OrdinalIgnoreCase)))
                return LastError = Loc.T("Choose an export destination outside the active dictionary and snippet files.");
            var json = snippets
                ? _snippets is null ? throw new InvalidOperationException(Loc.T("Persistent snippets are unavailable.")) :
                    LexiconTransfer.WriteSnippets(File.Exists(_snippetPath!) ? LexiconTransfer.ReadSnippets(File.ReadAllText(_snippetPath!)) : [])
                : _dictionary is null ? throw new InvalidOperationException(Loc.T("Persistent dictionary is unavailable.")) :
                    LexiconTransfer.WriteDictionary(_dictionary.Entries.Where(entry => !entry.Id.StartsWith("pack:", StringComparison.Ordinal)).ToArray());
            LexiconTransfer.WriteFile(path, json);
            return LastError = null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        { return LastError = Loc.T("Export failed: {0}", ex.Message); }
    }

    internal IEnumerable<LexiconEntry> Search(LexiconKind kind, string query) =>
        _entries.Where(entry => entry.Kind == kind &&
            string.Join(' ', entry.Key, entry.Value, entry.Tags).Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase);

    internal string? Save(LexiconEntry draft)
    {
        if (_snippetLoadError is not null && draft.Kind == LexiconKind.Snippet) return LastError = _snippetLoadError;
        if (_loadError is not null && draft.Kind != LexiconKind.Snippet) return LastError = _loadError;
        if (draft.FromPack) return Loc.T("Manage this term through its term pack.");
        if (draft.CtcMinSimilarity is not (null or (>= 0 and <= 1)))
            return Loc.T("CTC similarity must be between 0 and 1.");
        draft = draft with { IsRegex = draft.Kind == LexiconKind.Correction && draft.IsRegex };
        var key = draft.IsRegex ? draft.Key : draft.Key.Trim();
        if (key.Length == 0) return draft.Kind == LexiconKind.Snippet ? Loc.T("Enter a trigger phrase.") : Loc.T("Enter a word or phrase.");
        if (key.Length > 160 || key.Contains('\n') || key.Contains('\r')) return Loc.T("Use a single line of up to 160 characters.");
        if (draft.Kind == LexiconKind.Correction && draft.IsRegex)
        {
            try { _ = new Regex(key, RegexOptions.None, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException) { return Loc.T("Invalid dictionary regular expression."); }
        }
        if (draft.Kind == LexiconKind.Snippet && string.IsNullOrWhiteSpace(draft.Value)) return Loc.T("Enter the replacement text.");
        if (draft.Value.Length > 10000) return Loc.T("Keep the replacement below 10,001 characters.");
        if (draft.Tags.Length > 300) return Loc.T("Keep tags below 301 characters.");
        if (draft.Kind == LexiconKind.Correction && !draft.IsRegex && key.Equals(draft.Value.Trim(), StringComparison.Ordinal)) return Loc.T("The correction must differ from the original phrase.");
        if ((draft.Kind != LexiconKind.Snippet || _snippets is null) && _entries.Any(entry => entry.Id != draft.Id && entry.Kind == draft.Kind &&
            (draft.Kind != LexiconKind.Correction || entry.IsRegex == draft.IsRegex) && entry.Key.Equals(key,
                draft.IsRegex || entry.CaseSensitive && draft.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)))
            return Loc.T("This word or trigger already exists in this section.");
        var normalized = draft with { Key = key, Value = draft.Kind == LexiconKind.Word ? "" : draft.Value, Tags = draft.Tags.Trim() };
        if (_snippets is not null && draft.Kind == LexiconKind.Snippet)
        {
            var wasExisting = _entries.Any(entry => entry.Id == draft.Id);
            try
            {
                SnippetCatalogTransaction.Update(_snippetPath!, current =>
                {
                    var existing = current.FirstOrDefault(entry => UiId(entry.Id) == draft.Id);
                    if (existing is null && wasExisting) throw new InvalidOperationException(Loc.T("This snippet was deleted elsewhere. Reopen the list before creating it again."));
                    var entry = (existing ?? new Snippet { Id = draft.Id.ToString(), Trigger = key, Replacement = draft.Value })
                        with { Trigger = key, Replacement = draft.Value, Tags = normalized.Tags, CaseSensitive = draft.CaseSensitive, IsEnabled = draft.Enabled, UpdatedAt = ChangeDate.NextEntry(existing?.UpdatedAt) };
                    return LexiconTransfer.AddSnippet(current.Where(item => item.Id != entry.Id).ToArray(), entry);
                });
                ReloadSnippets(); LastError = null; return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { return LastError = Loc.T("Could not save snippet: {0}", ex.Message); }
        }
        if (_dictionary is not null && draft.Kind != LexiconKind.Snippet)
        {
            var existing = _dictionary.Entries.FirstOrDefault(e => UiId(e.Id) == draft.Id);
            var entry = (existing ?? new DictionaryEntry { Id = draft.Id.ToString(), EntryType = draft.Kind == LexiconKind.Word ? DictionaryEntryType.Term : DictionaryEntryType.Correction, Original = key })
                with { Original = key, Replacement = draft.Kind == LexiconKind.Word ? null : draft.Value, CaseSensitive = draft.CaseSensitive, IsRegex = draft.IsRegex, IsEnabled = draft.Enabled, CtcMinSimilarity = draft.CtcMinSimilarity, UpdatedAt = ChangeDate.NextEntry(existing?.UpdatedAt) };
            if (!_dictionary.TryReplaceAll(_dictionary.Entries.Where(e => e.Id != entry.Id).Append(entry).ToArray())) return LastError = DictionarySaveError(Loc.T("Could not save dictionary entry."));
            RefreshDictionary(); LastError = null; return null;
        }
        var index = _entries.FindIndex(entry => entry.Id == draft.Id);
        if (index < 0) _entries.Add(normalized); else _entries[index] = normalized;
        return null;
    }

    internal string? SaveTraining(string word, IReadOnlyList<string> approved)
        => SaveVariants(word, approved, suggestions: false);

    internal string? SaveSuggestedAliases(string word, IReadOnlyList<string> approved)
        => SaveVariants(word, approved, suggestions: true);

    private string? SaveVariants(string word, IReadOnlyList<string> approved, bool suggestions)
    {
        word = word.Trim();
        if (suggestions ? !DictionaryAliasSuggestions.IsTerm(word) : !DictionaryTrainingPlan.IsWord(word))
            return suggestions ? Loc.T("Enter a word or short phrase on one line, up to 160 characters.")
                : Loc.T("Enter one word, using letters, numbers, apostrophes or hyphens.");
        if (suggestions && approved.Count == 0) return Loc.T("Select at least one alias to save.");
        ReloadDictionary();
        if (_loadError is not null) return _loadError;
        var additions = new List<DictionaryEntry>();
        foreach (var original in approved.Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if ((suggestions ? !DictionaryAliasSuggestions.IsAlias(original) : !DictionaryTrainingPlan.IsWord(original))
                || original.Equals(word, StringComparison.OrdinalIgnoreCase))
                return Loc.T("Review the selected variants before saving.");
            var existing = _entries.Where(entry => entry.Kind == LexiconKind.Correction && !entry.IsRegex &&
                entry.Key.Equals(original, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (existing.Any(entry => !entry.Value.Equals(word, StringComparison.Ordinal)))
                return Loc.T("A correction for {0} already points to another spelling. Keep it or edit it in Corrections.", original);
            if (existing.Length == 0)
                additions.Add(new() { Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Correction,
                    Original = original, Replacement = word, Source = DictionaryEntrySource.Manual });
        }
        if (!_entries.Any(entry => entry.Kind == LexiconKind.Word && entry.Key.Equals(word, StringComparison.OrdinalIgnoreCase)))
            additions.Add(new() { Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Term,
                Original = word, Source = DictionaryEntrySource.Manual });
        if (_dictionary is not null)
        {
            if (additions.Count > 0 && !_dictionary.TryReplaceAll(_dictionary.Entries.Concat(additions).ToArray()))
                return DictionarySaveError(Loc.T("Could not save variants. Your dictionary was kept unchanged."));
            RefreshDictionary();
        }
        else foreach (var entry in additions)
            _entries.Add(new(Guid.Parse(entry.Id), entry.EntryType == DictionaryEntryType.Term ? LexiconKind.Word : LexiconKind.Correction,
                entry.Original, entry.Replacement ?? ""));
        LastError = null;
        return null;
    }

    internal bool RemoveCorrectionGroup(string replacement)
    {
        var ids = _entries.Where(entry => entry.Kind == LexiconKind.Correction && !entry.FromPack &&
            string.Equals(entry.Value, replacement, StringComparison.Ordinal)).Select(entry => entry.Id).ToHashSet();
        if (ids.Count == 0) { LastError = Loc.T("This correction group no longer exists."); return false; }
        if (_dictionary is not null)
        {
            if (!_dictionary.TryReplaceAll(_dictionary.Entries.Where(entry => !ids.Contains(UiId(entry.Id))).ToArray()))
            { LastError = DictionarySaveError(Loc.T("Could not delete correction group.")); return false; }
            RefreshDictionary();
        }
        else _entries.RemoveAll(entry => ids.Contains(entry.Id));
        LastError = null;
        return true;
    }

    internal bool Remove(Guid id)
    {
        var entry = _entries.FirstOrDefault(e => e.Id == id);
        if (entry is null || entry.FromPack) return false;
        if (entry.Kind == LexiconKind.Snippet && _snippets is not null)
        {
            try
            {
                SnippetCatalogTransaction.Update(_snippetPath!, current => current.Where(item => UiId(item.Id) != id).ToArray());
                ReloadSnippets(); LastError = null; return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            { LastError = Loc.T("Could not delete snippet: {0}", ex.Message); return false; }
        }
        if (entry.Kind != LexiconKind.Snippet && _dictionary is not null)
        {
            if (!_dictionary.TryReplaceAll(_dictionary.Entries.Where(e => UiId(e.Id) != id).ToArray())) { LastError = DictionarySaveError(Loc.T("Could not delete entry.")); return false; }
            RefreshDictionary(); LastError = null; return true;
        }
        return _entries.RemoveAll(e => e.Id == id) == 1;
    }
}
