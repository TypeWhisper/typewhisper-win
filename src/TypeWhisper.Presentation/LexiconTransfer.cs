using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Presentation;

/// <summary>The catalog after an import, with how many entries of the file were taken over and how many exist already.</summary>
public sealed record LexiconImport<T>(T[] Entries, int Added, int Skipped);

/// <summary>Strict, loss-aware JSON transfer for personal dictionary entries and snippets.</summary>
public static class LexiconTransfer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Reads Windows dictionary arrays or the verified macOS DictionaryExporter array format. Pack entries are allowed only when validating existing local storage.</summary>
    public static DictionaryEntry[] ReadDictionary(string json, bool allowPackEntries = false)
    {
        var entries = ReadArray(json).Select(element =>
        {
            var node = JsonNode.Parse(element.GetRawText())!.AsObject();
            if (node.ContainsKey("type"))
            {
                // macOS DictionaryExporter exports fields, not SwiftData IDs or timestamps.
                var allowed = new HashSet<string> { "type", "original", "replacement", "caseSensitive", "isEnabled", "isRegex", "ctcMinSimilarity", "source" };
                if (node.Any(p => !allowed.Contains(p.Key))) throw new JsonException(Loc.T("Unknown macOS dictionary field. Import canceled to avoid data loss."));
                if (node["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type))
                    throw new JsonException(Loc.T("Dictionary type must be a string."));
                if (type is not ("term" or "correction")) throw new JsonException(Loc.T("Unknown dictionary entry type."));
                node.Remove("type"); node["EntryType"] = type; node["Id"] = Guid.NewGuid().ToString();
            }
            ValidateSource(node);
            var entry = node.Deserialize<DictionaryEntry>(Options) ?? throw new JsonException(Loc.T("Invalid dictionary entry."));
            return entry with { IsRegex = entry.EntryType == DictionaryEntryType.Correction && entry.IsRegex };
        }).ToArray();
        ValidateDictionary(entries, allowPackEntries);
        return entries;
    }

    /// <summary>Reads the existing Windows snippet JSON array without ignoring unknown fields.</summary>
    public static Snippet[] ReadSnippets(string json)
    {
        var entries = ReadArray(json).Select(element => element.Deserialize<Snippet>(Options)
            ?? throw new JsonException(Loc.T("Invalid snippet."))).ToArray();
        ValidateSnippets(entries);
        return entries;
    }

    /// <summary>Serializes complete Windows dictionary records, retaining IDs, flags, provenance and counters.</summary>
    public static string WriteDictionary(IReadOnlyList<DictionaryEntry> entries) => JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
    /// <summary>Serializes complete Windows snippets, retaining IDs, tags, timestamps and counters.</summary>
    public static string WriteSnippets(IReadOnlyList<Snippet> entries) => JsonSerializer.Serialize(entries, Options);

    /// <summary>
    /// Adds the entries that are missing from the personal dictionary, or replaces it. Installed pack entries remain
    /// unchanged. New and changed entries get the current date, because one from the file could be older than a
    /// deletion in the sync folder, which would remove the entry again.
    /// </summary>
    public static LexiconImport<DictionaryEntry> ImportDictionary(IReadOnlyList<DictionaryEntry> current, IReadOnlyList<DictionaryEntry> imported, bool replace)
    {
        ValidateDictionary(imported);
        var packs = current.Where(entry => entry.Id.StartsWith("pack:", StringComparison.Ordinal)).ToArray();
        var personal = current.Except(packs).ToArray();
        var result = Import(personal, imported, replace,
            // As on the Mac: the same type and phrase, whatever its case. Regular expressions must match exactly.
            entry => entry.EntryType == DictionaryEntryType.Correction && entry.IsRegex ? "regex:" + entry.Original : null,
            entry => $"{(int)entry.EntryType}:{entry.Original}",
            entry => UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex),
            entry => entry.Id, entry => entry.UpdatedAt,
            (entry, id, updatedAt) => entry with { Id = id, UpdatedAt = updatedAt },
            (local, entry) => local with { Id = entry.Id, UsageCount = entry.UsageCount, CreatedAt = entry.CreatedAt, UpdatedAt = entry.UpdatedAt } == entry);
        ValidateDictionary(result.Entries);
        return result with { Entries = [.. packs, .. result.Entries] };
    }

    /// <summary>Adds the snippets that are missing, or replaces the list, with the dates <see cref="ImportDictionary"/> describes.</summary>
    public static LexiconImport<Snippet> ImportSnippets(IReadOnlyList<Snippet> current, IReadOnlyList<Snippet> imported, bool replace)
    {
        ValidateSnippets(imported);
        var result = Import(current, imported, replace, _ => null, entry => entry.Trigger, entry => UserDataSyncIdentity.SnippetItemId(entry.Trigger),
            entry => entry.Id, entry => entry.UpdatedAt,
            (entry, id, updatedAt) => entry with { Id = id, UpdatedAt = updatedAt },
            (local, entry) => local with { Id = entry.Id, UsageCount = entry.UsageCount, CreatedAt = entry.CreatedAt, UpdatedAt = entry.UpdatedAt } == entry);
        ValidateSnippets(result.Entries);
        return result;
    }

    private static LexiconImport<T> Import<T>(IReadOnlyList<T> current, IReadOnlyList<T> imported, bool replace,
        Func<T, string?> exactKey, Func<T, string> key, Func<T, string> syncId, Func<T, string> id, Func<T, DateTime> updatedAt,
        Func<T, string, DateTime, T> with, Func<T, T, bool> sameContent)
    {
        var now = DateTime.UtcNow;
        if (replace)
        {
            var local = current.ToLookup(syncId, StringComparer.Ordinal);
            return new(imported.Select(entry =>
            {
                var existing = local[syncId(entry)].ToArray();
                var unchanged = Array.Find(existing, item => sameContent(item, entry));
                // The folder keeps milliseconds, so a change needs at least one more than the entry it replaces.
                var next = existing.Select(item => updatedAt(item).ToUniversalTime().AddMilliseconds(1)).Append(now).Max();
                return with(entry, id(entry), unchanged is null ? next : updatedAt(unchanged));
            }).ToArray(), imported.Count, 0);
        }

        var exactKeys = current.Select(exactKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var keys = current.Where(entry => exactKey(entry) is null).Select(key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = current.Select(id).ToHashSet(StringComparer.Ordinal);
        var added = imported.Where(entry => exactKey(entry) is { } exact ? !exactKeys.Contains(exact) : !keys.Contains(key(entry)))
            // Another entry can have the ID, for example after the phrase was changed here.
            .Select(entry => with(entry, ids.Add(id(entry)) ? id(entry) : Guid.NewGuid().ToString(), now)).ToArray();
        return new([.. current, .. added], added.Length, imported.Count - added.Length);
    }

    /// <summary>Appends a snippet that is edited here; a duplicate ID or conflicting trigger aborts.</summary>
    public static Snippet[] AddSnippet(IReadOnlyList<Snippet> current, Snippet entry)
    {
        Snippet[] next = [.. current, entry];
        ValidateSnippets(next);
        return next;
    }

    /// <summary>Atomically exports JSON; a failed write preserves an existing destination.</summary>
    public static void WriteFile(string path, string json) => AtomicFileWriter.WriteAllText(path, json);

    private static JsonElement[] ReadArray(string json)
    {
        if (json.Length > 5_000_000) throw new JsonException(Loc.T("Import is limited to 5 million characters."));
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() > 10000)
            throw new JsonException(Loc.T("Choose a JSON array containing at most 10,000 entries."));
        var entries = document.RootElement.EnumerateArray().Select(element => element.Clone()).ToArray();
        foreach (var entry in entries)
        {
            if (entry.ValueKind != JsonValueKind.Object) throw new JsonException(Loc.T("Every imported entry must be an object."));
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (entry.EnumerateObject().Any(property => !names.Add(property.Name))) throw new JsonException(Loc.T("Duplicate JSON field. Import canceled."));
        }
        return entries;
    }

    private static void ValidateSource(JsonObject entry)
    {
        foreach (var property in entry.Where(p => p.Key.Equals("Source", StringComparison.OrdinalIgnoreCase)))
        {
            var value = property.Value?.ToJsonString();
            if (value is not ("\"manual\"" or "\"autoLearned\"" or "0" or "1"))
                throw new JsonException(Loc.T("Unknown dictionary provenance. Import canceled to avoid data loss."));
        }
    }

    private static void ValidateDictionary(IReadOnlyList<DictionaryEntry> entries, bool allowPackEntries = false)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            ValidateKey(entry.Id, entry.Original, entry.UsageCount, ids, entry.EntryType == DictionaryEntryType.Correction && entry.IsRegex);
            if (!allowPackEntries && entry.Id.StartsWith("pack:", StringComparison.Ordinal)) throw new JsonException(Loc.T("Import personal entries only. Manage installed terms through Term packs."));
            if (!Enum.IsDefined(entry.EntryType)) throw new JsonException(Loc.T("Unknown dictionary entry type."));
            if (entry.Replacement?.Length > 10000 || entry.EntryType == DictionaryEntryType.Correction && entry.Replacement is null)
                throw new JsonException(Loc.T("Corrections need replacement text of at most 10,000 characters."));
            if (entry.EntryType == DictionaryEntryType.Term && entry.Replacement is not null)
                throw new JsonException(Loc.T("Term entries cannot contain replacement text."));
            // The editor offers 0.4 to 0.95, but the Mac and synced entries use the full range.
            if (entry.CtcMinSimilarity is not (null or (>= 0 and <= 1)))
                throw new JsonException(Loc.T("CTC similarity must be between 0 and 1."));
            if (entry.EntryType == DictionaryEntryType.Correction && entry.IsRegex)
                try { _ = new Regex(entry.Original, RegexOptions.None, TimeSpan.FromSeconds(1)); }
                catch (ArgumentException) { throw new JsonException(Loc.T("Invalid dictionary regular expression.")); }
        }
        foreach (var group in entries.Where(entry => !entry.Id.StartsWith("pack:", StringComparison.Ordinal) &&
                !(entry.EntryType == DictionaryEntryType.Correction && entry.IsRegex))
            .GroupBy(entry => $"{(int)entry.EntryType}:{entry.Original}", StringComparer.OrdinalIgnoreCase))
            if (group.Count() > 1 && (group.Any(entry => !entry.CaseSensitive) || group.Select(entry => entry.Original).Distinct(StringComparer.Ordinal).Count() != group.Count()))
                throw new JsonException(Loc.T("Conflicting dictionary phrases. No entries were imported; review duplicates or choose Replace."));
        if (entries.Where(entry => entry.EntryType == DictionaryEntryType.Correction && entry.IsRegex)
            .GroupBy(entry => entry.Original, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new JsonException(Loc.T("Conflicting dictionary phrases. No entries were imported; review duplicates or choose Replace."));
    }

    private static void ValidateSnippets(IReadOnlyList<Snippet> entries)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            ValidateKey(entry.Id, entry.Trigger, entry.UsageCount, ids);
            if (entry.Replacement is null || entry.Replacement.Length > 10000 || entry.Tags is null || entry.Tags.Length > 300)
                throw new JsonException(Loc.T("Invalid snippet replacement or tags."));
            try { _ = SnippetService.ApplySnippetsSnapshot(entry.Trigger, [entry with { IsEnabled = true }], () => ""); }
            catch (FormatException) { throw new JsonException(Loc.T("Invalid snippet date or time format.")); }
        }
        foreach (var group in entries.GroupBy(entry => entry.Trigger, StringComparer.OrdinalIgnoreCase))
            if (group.Count() > 1 && (group.Any(entry => !entry.CaseSensitive) || group.Select(entry => entry.Trigger).Distinct(StringComparer.Ordinal).Count() != group.Count()))
                throw new JsonException(Loc.T("Conflicting snippet triggers. No entries were imported; review duplicates or choose Replace."));
    }

    private static void ValidateKey(string id, string key, int usage, HashSet<string> ids, bool isRegex = false)
    {
        if (string.IsNullOrWhiteSpace(id) || !ids.Add(id)) throw new JsonException(Loc.T("Missing or duplicate entry ID. No entries were imported."));
        if (string.IsNullOrEmpty(key) || key.Length > 160 || key.Contains('\r') || key.Contains('\n') || !isRegex && key != key.Trim())
            throw new JsonException(Loc.T("Entry phrases must be single lines of 1–160 characters without surrounding whitespace."));
        if (usage < 0) throw new JsonException(Loc.T("Usage counts cannot be negative."));
    }
}
