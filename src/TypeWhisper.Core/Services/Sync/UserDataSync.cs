using System.Globalization;
using System.Text;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

/// <summary>
/// Represents paid entitlements data.
/// </summary>
/// <param name="CanUseCloudFolderSync">Can use cloud folder sync supplied to the member.</param>
public sealed record PaidEntitlements(bool CanUseCloudFolderSync = false);

/// <summary>
/// Lists the supported user data sync collection values.
/// </summary>
public enum UserDataSyncCollection
{
    /// <summary>
    /// Represents the dictionary option.
    /// </summary>
    Dictionary,
    /// <summary>
    /// Represents the snippets option.
    /// </summary>
    Snippets
}

/// <summary>
/// Lists the supported user data sync dictionary entry type values.
/// </summary>
public enum UserDataSyncDictionaryEntryType
{
    /// <summary>
    /// Represents the term option.
    /// </summary>
    Term,
    /// <summary>
    /// Represents the correction option.
    /// </summary>
    Correction
}

/// <summary>
/// Represents user data sync dictionary entry data.
/// </summary>
/// <param name="EntryType">Entry type supplied to the member.</param>
/// <param name="Original">Original supplied to the member.</param>
/// <param name="Replacement">Replacement supplied to the member.</param>
/// <param name="CaseSensitive">Case sensitive supplied to the member.</param>
/// <param name="IsEnabled">Is enabled supplied to the member.</param>
/// <param name="CreatedAt">Created at supplied to the member.</param>
/// <param name="UpdatedAt">Updated at supplied to the member.</param>
/// <param name="Source">Optional correction provenance supplied to the member.</param>
/// <param name="CtcMinSimilarity">Optional acoustic matching threshold of a term, from 0 to 1.</param>
/// <param name="IsRegex">Whether the original value is a regular expression.</param>
public sealed record UserDataSyncDictionaryEntry(
    UserDataSyncDictionaryEntryType EntryType,
    string Original,
    string? Replacement,
    bool CaseSensitive,
    bool IsEnabled,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DictionaryEntrySource Source = DictionaryEntrySource.Manual,
    bool IsRegex = false,
    float? CtcMinSimilarity = null)
{
    /// <summary>Whether the sender explicitly supplied the regex mode.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRegexFieldPresent { get; init; } = true;

    /// <summary>
    /// The acoustic matching threshold of a term, clamped to 0...1. A number that is not finite counts as none, and
    /// corrections never have one.
    /// </summary>
    public float? CtcMinSimilarity { get; init; } =
        EntryType == UserDataSyncDictionaryEntryType.Term && CtcMinSimilarity is { } value && float.IsFinite(value) ? Math.Clamp(value, 0, 1) : null;

    /// <summary>Whether the sender supplied the threshold of a term, null included.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCtcMinSimilarityFieldPresent { get; init; } = true;

    /// <summary>The threshold to store for this entry: a sender that does not know the field keeps the local one.</summary>
    public float? StoredCtcMinSimilarity(float? existing) =>
        EntryType != UserDataSyncDictionaryEntryType.Term ? null : IsCtcMinSimilarityFieldPresent ? CtcMinSimilarity : existing;
}

/// <summary>
/// Represents user data sync snippet data.
/// </summary>
/// <param name="Trigger">Trigger supplied to the member.</param>
/// <param name="Replacement">Replacement supplied to the member.</param>
/// <param name="CaseSensitive">Case sensitive supplied to the member.</param>
/// <param name="IsEnabled">Is enabled supplied to the member.</param>
/// <param name="Tags">Tags supplied to the member.</param>
/// <param name="CreatedAt">Created at supplied to the member.</param>
/// <param name="UpdatedAt">Updated at supplied to the member.</param>
public sealed record UserDataSyncSnippet(
    string Trigger,
    string Replacement,
    bool CaseSensitive,
    bool IsEnabled,
    IReadOnlyList<string> Tags,
    DateTime CreatedAt,
    DateTime UpdatedAt)
{
    /// <summary>Gets snippet tags, defaulting to empty for older Mac sync packages.</summary>
    public IReadOnlyList<string> Tags { get; init; } = Tags ?? [];
}

/// <summary>
/// Represents user data sync snapshot data.
/// </summary>
/// <param name="DictionaryEntries">Dictionary entries supplied to the member.</param>
/// <param name="Snippets">Snippets supplied to the member.</param>
public sealed record UserDataSyncSnapshot(
    IReadOnlyList<UserDataSyncDictionaryEntry>? DictionaryEntries = null,
    IReadOnlyList<UserDataSyncSnippet>? Snippets = null)
{
    /// <summary>
    /// Gets or sets the dictionary entries value.
    /// </summary>
    public IReadOnlyList<UserDataSyncDictionaryEntry> DictionaryEntries { get; init; } = DictionaryEntries ?? [];
    /// <summary>
    /// Gets or sets the snippets value.
    /// </summary>
    public IReadOnlyList<UserDataSyncSnippet> Snippets { get; init; } = Snippets ?? [];
}

/// <summary>
/// Represents user data sync mutation data.
/// </summary>
public abstract record UserDataSyncMutation
{
    /// <summary>
    /// Represents upsert dictionary data.
    /// </summary>
    /// <param name="Entry">Entry supplied to the member.</param>
    public sealed record UpsertDictionary(UserDataSyncDictionaryEntry Entry) : UserDataSyncMutation;
    /// <summary>
    /// Represents delete dictionary data.
    /// </summary>
    /// <param name="ItemId">Item id supplied to the member.</param>
    public sealed record DeleteDictionary(string ItemId) : UserDataSyncMutation;
    /// <summary>
    /// Represents upsert snippet data.
    /// </summary>
    /// <param name="Snippet">Snippet supplied to the member.</param>
    public sealed record UpsertSnippet(UserDataSyncSnippet Snippet) : UserDataSyncMutation;
    /// <summary>
    /// Represents delete snippet data.
    /// </summary>
    /// <param name="ItemId">Item id supplied to the member.</param>
    public sealed record DeleteSnippet(string ItemId) : UserDataSyncMutation;
}

/// <summary>
/// Defines the user data sync store contract.
/// </summary>
public interface IUserDataSyncStore
{
    /// <summary>
    /// Creates a snapshot asynchronously..
    /// </summary>
    UserDataSyncSnapshot Snapshot();
    /// <summary>
    /// Creates an app triggerly asynchronously..
    /// </summary>
    void Apply(IReadOnlyList<UserDataSyncMutation> mutations);
    /// <summary>
    /// Observes local changes.
    /// </summary>
    Guid ObserveLocalChanges(Action handler);
    /// <summary>
    /// Removes local change observer.
    /// </summary>
    void RemoveLocalChangeObserver(Guid id);
}

/// <summary>
/// Provides user data sync identity behavior.
/// </summary>
public static class UserDataSyncIdentity
{
    /// <summary>
    /// Prefix for exact-pattern regex correction identities.
    /// </summary>
    public const string RegexCorrectionPrefix = "dictionary:correction:regex:";

    /// <summary>Returns the sync identity, preserving the exact pattern for regex corrections.</summary>
    public static string DictionaryItemId(UserDataSyncDictionaryEntryType entryType, string original, bool isRegex = false) =>
        entryType == UserDataSyncDictionaryEntryType.Correction && isRegex
            ? RegexCorrectionPrefix + EncodedKey(original)
            : $"dictionary:{JsonName(entryType)}:{EncodedKey(NormalizedKey(original))}";

    /// <summary>
    /// Returns the dictionary item id.
    /// </summary>
    public static string DictionaryItemId(DictionaryEntryType entryType, string original, bool isRegex = false) =>
        DictionaryItemId(entryType == DictionaryEntryType.Term
            ? UserDataSyncDictionaryEntryType.Term
            : UserDataSyncDictionaryEntryType.Correction, original, isRegex);

    /// <summary>
    /// Returns the snippet item id.
    /// </summary>
    public static string SnippetItemId(string trigger) =>
        $"snippet:{EncodedKey(NormalizedKey(trigger))}";

    /// <summary>
    /// Returns the key that identifies a dictionary entry or snippet across devices. It matches the Mac's
    /// <c>UserDataSyncIdentity.normalizedKey</c>: trimmed, case and diacritics folded, then composed (NFC).
    /// </summary>
    public static string NormalizedKey(string value) =>
        AppleStringFolding.Fold(AppleStringFolding.Trim(value)).Normalize(NormalizationForm.FormC);

    /// <summary>The dictionary item ID that Windows used before its keys matched the Mac (1.3 and older).</summary>
    internal static string LegacyDictionaryItemId(UserDataSyncDictionaryEntryType entryType, string original, bool isRegex = false) =>
        entryType == UserDataSyncDictionaryEntryType.Correction && isRegex
            ? RegexCorrectionPrefix + EncodedKey(original)
            : $"dictionary:{JsonName(entryType)}:{EncodedKey(LegacyNormalizedKey(original))}";

    /// <summary>The snippet item ID that Windows used before its keys matched the Mac (1.3 and older).</summary>
    internal static string LegacySnippetItemId(string trigger) =>
        $"snippet:{EncodedKey(LegacyNormalizedKey(trigger))}";

    /// <summary>
    /// Returns the current item ID for an ID of a term, literal correction or snippet that contains an old key, or
    /// null when the ID is current or cannot be read.
    /// </summary>
    internal static string? CurrentItemId(string itemId)
    {
        var prefix = new[] { "dictionary:term:", "dictionary:correction:", "snippet:" }
            .FirstOrDefault(prefix => itemId.StartsWith(prefix, StringComparison.Ordinal));
        if (prefix is null || itemId.StartsWith(RegexCorrectionPrefix, StringComparison.Ordinal)) return null;
        var encoded = itemId[prefix.Length..].Replace('-', '+').Replace('_', '/');
        try
        {
            var key = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
            var current = prefix + EncodedKey(NormalizedKey(key));
            return current == itemId ? null : current;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// The key Windows used before it matched the Mac: lowercased instead of case-folded, so <c>Straße</c> kept its
    /// <c>ß</c>, and every nonspacing mark removed, so <c>が</c> became <c>か</c>.
    /// </summary>
    internal static string LegacyNormalizedKey(string value)
    {
        var trimmed = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(trimmed.Length);

        foreach (var ch in trimmed.Where(ch =>
                     CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark))
            builder.Append(ch);

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    internal static string EncodedKey(string value)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        return encoded
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    internal static string JsonName(UserDataSyncDictionaryEntryType entryType) =>
        entryType == UserDataSyncDictionaryEntryType.Term ? "term" : "correction";
}
