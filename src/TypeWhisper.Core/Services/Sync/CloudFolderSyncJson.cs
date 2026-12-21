using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

/// <summary>
/// Provides cloud folder sync json behavior.
/// </summary>
public static class CloudFolderSyncJson
{
    /// <summary>
    /// Creates options.
    /// </summary>
    public static readonly JsonSerializerOptions Options = CreateOptions(writeIndented: true);

    /// <summary>
    /// Serializes&lt;t&gt;.
    /// </summary>
    public static string Serialize<T>(T value) =>
        JsonSerializer.Serialize(value, Options);

    /// <summary>
    /// Deserializes&lt;t&gt;.
    /// </summary>
    public static T? Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Options);

    internal static JsonSerializerOptions CreateOptions(bool writeIndented)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = writeIndented
        };
        options.Converters.Add(new SyncDictionaryEntryJsonConverter());
        options.Converters.Add(new DictionaryEntrySourceJsonConverter());
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.Converters.Add(new CloudFolderSyncDateTimeConverter());
        return options;
    }
}

/// <summary>The time format of the sync folder. Both platforms compare times by whole milliseconds.</summary>
internal static partial class CloudFolderSyncTime
{
    /// <summary>Rounds to the nearest millisecond, halves up, as the Mac writes its times.</summary>
    public static DateTime Round(DateTime value)
    {
        var remainder = value.Ticks % TimeSpan.TicksPerMillisecond;
        var add = remainder * 2 >= TimeSpan.TicksPerMillisecond && value.Ticks <= DateTime.MaxValue.Ticks - TimeSpan.TicksPerMillisecond
            ? TimeSpan.TicksPerMillisecond : 0;
        return value.AddTicks(add - remainder);
    }

    /// <summary>Reads an RFC 3339 time with any number of fraction digits and drops those after the third.</summary>
    public static bool TryParse(string value, out DateTime utc)
    {
        utc = default;
        if (Rfc3339().Match(value) is not { Success: true } match) return false;
        var milliseconds = match.Groups["fraction"].Value.PadRight(3, '0')[..3];
        var offset = match.Groups["offset"].Value is "Z" or "z" ? "+00:00" : match.Groups["offset"].Value;
        if (!DateTimeOffset.TryParseExact($"{match.Groups["date"].Value} {match.Groups["time"].Value}.{milliseconds}{offset}",
                "yyyy-MM-dd HH:mm:ss.fffzzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return false;
        utc = parsed.UtcDateTime;
        return true;
    }

    [GeneratedRegex(@"\A(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2})[Tt](?<time>[0-9]{2}:[0-9]{2}:[0-9]{2})(\.(?<fraction>[0-9]+))?(?<offset>[Zz]|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc3339();
}

internal sealed class CloudFolderSyncDateTimeConverter : JsonConverter<DateTime>
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>
    /// Reads.
    /// </summary>
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
            throw new JsonException("Expected an ISO-8601 date string.");

        if (CloudFolderSyncTime.TryParse(value, out var parsed))
            return parsed;

        throw new JsonException($"Invalid ISO-8601 date: {value}");
    }

    /// <summary>
    /// Writes.
    /// </summary>
    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
    {
        var utc = value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();
        writer.WriteStringValue(CloudFolderSyncTime.Round(utc).ToString(Format, CultureInfo.InvariantCulture));
    }
}

internal sealed class SyncDictionaryEntryJsonConverter : JsonConverter<UserDataSyncDictionaryEntry>
{
    private JsonSerializerOptions WithoutThisConverter(JsonSerializerOptions options)
    {
        var copy = new JsonSerializerOptions(options);
        copy.Converters.Remove(this);
        return copy;
    }

    public override UserDataSyncDictionaryEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        // Corrections ignore the similarity whatever it contains.
        var entry = (IsCorrectionWithSimilarity(root) ? Without(root, "ctcMinSimilarity") : root).Deserialize<UserDataSyncDictionaryEntry>(WithoutThisConverter(options))
            ?? throw new JsonException("Missing dictionary entry.");
        // A field counts as missing only on the entry type that has it.
        var isTerm = entry.EntryType == UserDataSyncDictionaryEntryType.Term;
        return entry with
        {
            IsRegexFieldPresent = isTerm || root.TryGetProperty("isRegex", out _),
            IsCtcMinSimilarityFieldPresent = !isTerm || root.TryGetProperty("ctcMinSimilarity", out _)
        };
    }

    private static bool IsCorrectionWithSimilarity(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("ctcMinSimilarity", out _) &&
        entry.TryGetProperty("entryType", out var type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("correction");

    private static JsonElement Without(JsonElement entry, string name)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in entry.EnumerateObject())
                if (!property.NameEquals(name)) property.WriteTo(writer);
            writer.WriteEndObject();
        }
        return JsonElement.Parse(buffer.WrittenSpan);
    }

    public override void Write(Utf8JsonWriter writer, UserDataSyncDictionaryEntry value, JsonSerializerOptions options)
    {
        var element = JsonSerializer.SerializeToElement(value, WithoutThisConverter(options));
        writer.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            // As on the Mac, only corrections carry a mode and only terms a similarity.
            var isTerm = value.EntryType == UserDataSyncDictionaryEntryType.Term;
            if (property.NameEquals("isRegex") && (isTerm || !value.IsRegexFieldPresent)) continue;
            if (property.NameEquals("ctcMinSimilarity") && (!isTerm || !value.IsCtcMinSimilarityFieldPresent)) continue;
            property.WriteTo(writer);
        }
        writer.WriteEndObject();
    }
}
