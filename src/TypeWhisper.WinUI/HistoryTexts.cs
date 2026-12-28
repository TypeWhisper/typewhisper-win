using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>A line of the history: the heading of a day, or one entry.</summary>
internal sealed record HistoryLine(DateOnly Day, TranscriptionRecord? Record, int Entries = 0, int Words = 0, bool Collapsed = false);

/// <summary>A part of a text, in characters.</summary>
internal readonly record struct TextPart(int Start, int Length);

/// <summary>What changed between the spoken words and the final text.</summary>
/// <param name="Before">The parts of the spoken words that are gone.</param>
/// <param name="After">The parts of the final text that are new.</param>
/// <param name="Rewritten">Whether so much changed that marks would say nothing.</param>
internal sealed record TextChanges(IReadOnlyList<TextPart> Before, IReadOnlyList<TextPart> After, bool Rewritten);

/// <summary>How the history arranges and describes its entries.</summary>
internal static partial class HistoryTexts
{
    // A comparison takes time and memory for the words of one text times those of the other.
    private const int MostComparedWords = 1500;

    internal static DateOnly Day(DateTime timestampUtc, TimeZoneInfo? zone = null) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(timestampUtc, DateTimeKind.Utc), zone ?? TimeZoneInfo.Local));

    /// <summary>
    /// Whether the open entry stays when the list changes. One the user chose stays while it is listed, and so does one
    /// that plays. One that only opened by itself makes room for a newer one. An entry that is not listed never stays.
    /// </summary>
    internal static bool StaysOpen(string? open, string? unsaved, IReadOnlyList<TranscriptionRecord> visible, bool follow, bool playing) =>
        open is not null && (open == unsaved || visible.Any(record => record.Id == open)) && (!follow || playing || open == visible.FirstOrDefault()?.Id);

    /// <summary>The entries in their order, each day under its heading. Entries sorted by anything else have none.</summary>
    internal static IReadOnlyList<HistoryLine> Lines(IReadOnlyList<TranscriptionRecord> records, bool byDay, IReadOnlySet<DateOnly> collapsed, TimeZoneInfo? zone = null)
    {
        if (!byDay) return [.. records.Select(record => new HistoryLine(Day(record.Timestamp, zone), record))];
        var lines = new List<HistoryLine>(records.Count + 16);
        foreach (var day in records.GroupBy(record => Day(record.Timestamp, zone)))
        {
            var closed = collapsed.Contains(day.Key);
            lines.Add(new(day.Key, null, day.Count(), day.Sum(record => WordCount(record.DisplayText)), closed));
            if (!closed) lines.AddRange(day.Select(record => new HistoryLine(day.Key, record)));
        }
        return lines;
    }

    /// <summary>The same number as the record's own, without a copy of every word: thousands of texts are counted at once.</summary>
    internal static int WordCount(ReadOnlySpan<char> text)
    {
        var count = 0;
        for (var index = 0; index < text.Length; index++)
            if (text[index] != ' ' && (index == 0 || text[index - 1] == ' ')) count++;
        return count;
    }

    /// <summary>Today, yesterday, the weekday within a week, and the date before that.</summary>
    /// <param name="language">The language of the app, not of Windows.</param>
    internal static string DayName(DateOnly day, DateOnly today, CultureInfo language)
    {
        if (day >= today) return Loc.T("Today");
        if (day == today.AddDays(-1)) return Loc.T("Yesterday");
        var name = day > today.AddDays(-7) ? day.ToString("dddd", language)
            : day.Year == today.Year ? day.ToString(language.DateTimeFormat.MonthDayPattern, language)
            : day.ToString(language.DateTimeFormat.LongDatePattern.Replace("dddd", "").Trim(' ', ','), language);
        return name.Length == 0 ? name : language.TextInfo.ToUpper(name[0]) + name[1..];
    }

    /// <summary>When and where an entry was spoken, as the title above its text.</summary>
    internal static string Title(TranscriptionRecord record, DateTimeOffset now, CultureInfo region, CultureInfo language, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(record.Timestamp, DateTimeKind.Utc), zone);
        var day = DayName(DateOnly.FromDateTime(local), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime), language);
        var time = local.ToString("t", region);
        return HistoryWorkspace.AppOf(record) is { } app ? Loc.T("{0}, {1} in {2}", day, time, app) : Loc.T("{0}, {1}", day, time);
    }

    /// <summary>How long the user spoke, and how long the text took after that when it is known.</summary>
    internal static string Spoken(TranscriptionRecord record)
    {
        var spoken = Seconds(record.DurationSeconds);
        return HistoryWorkspace.ProcessingTime(record.TranscriptionSeconds is { } transcription ? transcription + (record.LlmSeconds ?? 0) : null) is { } wait
            ? Loc.T("Spoken for {0}, ready after {1}", spoken, wait) : Loc.T("Spoken for {0}", spoken);
    }

    private static string Seconds(double seconds)
    {
        var whole = double.IsFinite(seconds) ? (long)Math.Round(Math.Clamp(seconds, 0, 1e9)) : 0;
        return whole < 60 ? Loc.T("{0} s", whole) : whole < 3600 ? Loc.T("{0} min {1} s", whole / 60, whole % 60) : Loc.T("{0} h {1} min", whole / 3600, whole % 3600 / 60);
    }

    /// <summary>
    /// Which words differ between two texts, or null when they are too long to compare. Capitals and the punctuation
    /// around a word do not count: speech has neither, so nearly every word of a tidied text would be marked.
    /// </summary>
    internal static TextChanges? Changes(string before, string after)
    {
        var (a, b) = (Words(before), Words(after));
        // Long texts mostly change in a few places, so only what lies between the equal ends is compared.
        var start = 0;
        while (start < a.Length && start < b.Length && Same(a[start], b[start])) start++;
        var end = 0;
        while (end < a.Length - start && end < b.Length - start && Same(a[^(end + 1)], b[^(end + 1)])) end++;
        var (x, y) = (a[start..^end], b[start..^end]);
        if (Math.Max(x.Length, y.Length) > MostComparedWords) return null;
        var (gone, added) = (new bool[x.Length], new bool[y.Length]);
        int i = 0, j = 0;
        foreach (var token in HistoryWorkspace.WordDiff(string.Join(' ', x.Select(Sound)), string.Join(' ', y.Select(Sound))) ?? [])
        {
            if (token.Kind == HistoryDiffKind.Removed) gone[i++] = true;
            else if (token.Kind == HistoryDiffKind.Added) added[j++] = true;
            else { i++; j++; }
        }
        var kept = b.Length - added.Count(word => word);
        return new(Parts(x, gone), Parts(y, added), b.Length > 0 && kept < b.Length * 0.3);
    }

    // Changed words next to each other are one part, with the spaces between them.
    private static List<TextPart> Parts(Match[] words, bool[] changed)
    {
        var parts = new List<TextPart>();
        for (var index = 0; index < words.Length; index++)
        {
            if (!changed[index]) continue;
            var first = words[index].Index;
            while (index + 1 < words.Length && changed[index + 1]) index++;
            parts.Add(new(first, words[index].Index + words[index].Length - first));
        }
        return parts;
    }

    // A sign between Japanese words is punctuation too, although it is written among their characters.
    private static Match[] Words(string text) => [.. Word().Matches(text).Where(word => Sound(word).Length > 0)];

    private static bool Same(Match a, Match b) => Sound(a) == Sound(b);

    // What is heard of a word: its letters and digits, with what stands between them.
    private static string Sound(Match word) => Edges().Replace(word.Value, "").ToLowerInvariant();

    // Chinese and Japanese are written without spaces, so there every character counts as a word.
    private const string Unspaced = @"\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}";

    [GeneratedRegex($@"[{Unspaced}]|[^\s{Unspaced}]*[\p{{L}}\p{{N}}-[{Unspaced}]][^\s{Unspaced}]*")]
    private static partial Regex Word();

    [GeneratedRegex(@"^[^\p{L}\p{N}]+|[^\p{L}\p{N}]+$")]
    private static partial Regex Edges();

    /// <summary>How loud a WAV file with 16-bit samples is over its length, from 0 to 1, or null for any other file.</summary>
    internal static float[]? Loudness(Stream wave, int count)
    {
        Span<byte> head = stackalloc byte[12], format = stackalloc byte[16];
        if (wave.ReadAtLeast(head, 12, false) < 12 || !head[..4].SequenceEqual("RIFF"u8) || !head[8..].SequenceEqual("WAVE"u8)) return null;
        var usable = false;
        while (true)
        {
            var chunk = head[..8];
            if (wave.ReadAtLeast(chunk, 8, false) < 8) return null;
            long length = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (chunk[..4].SequenceEqual("data"u8)) return usable ? Read(Math.Min(length, wave.Length - wave.Position) / 2) : null;
            var next = wave.Position + length + length % 2;
            if (chunk[..4].SequenceEqual("fmt "u8) && length >= 16)
            {
                if (wave.ReadAtLeast(format, 16, false) < 16) return null;
                usable = BinaryPrimitives.ReadUInt16LittleEndian(format) is 1 or 0xFFFE && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
            }
            if (next > wave.Length) return null;
            wave.Position = next;
        }

        float[] Read(long samples)
        {
            var peaks = new float[count];
            if (samples == 0) return peaks;
            var buffer = new byte[1 << 16];
            for (long at = 0; at < samples;)
            {
                var read = wave.ReadAtLeast(buffer.AsSpan(0, (int)Math.Min(buffer.Length, (samples - at) * 2)), 2, false) & ~1;
                if (read == 0) break;
                for (var offset = 0; offset < read; offset += 2, at++)
                {
                    ref var peak = ref peaks[(int)(at * count / samples)];
                    peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(offset))) / 32768f);
                }
            }
            // A quiet recording shows its shape as well as a loud one.
            var most = peaks.Max();
            if (most > 0) for (var index = 0; index < count; index++) peaks[index] /= most;
            return peaks;
        }
    }

    /// <summary>The same shape with another number of bars.</summary>
    internal static float[] Bars(float[] peaks, int count)
    {
        var bars = new float[count];
        for (var index = 0; index < count; index++)
        {
            var from = index * peaks.Length / count;
            bars[index] = peaks[from..Math.Max(from + 1, (index + 1) * peaks.Length / count)].Max();
        }
        return bars;
    }
}
