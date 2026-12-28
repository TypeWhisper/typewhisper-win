using System.Text;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>The text of a recording or file that can be saved.</summary>
/// <param name="Id">Tells it from another one with the same name.</param>
/// <param name="Name">What the file is called, without an extension.</param>
/// <param name="Text">The text.</param>
/// <param name="Segments">The timed segments, if the engine returned any.</param>
/// <param name="Duration">The length of the sound in seconds.</param>
public sealed record TranscriptExport(Guid Id, string Name, string Text, IReadOnlyList<TranscriptionSegment> Segments, double Duration);

/// <summary>Collision-safe transcript publication shared by manual and automatic file processing.</summary>
public static class TranscriptFileExport
{
    /// <summary>Chooses a readable destination without replacing an existing file or directory.</summary>
    public static string Destination(string directory, string source, string format, Guid id)
    {
        if (format is not ("txt" or "srt" or "vtt")) throw new ArgumentException("Unsupported export format.", nameof(format));
        var stem = Path.GetFileNameWithoutExtension(source);
        if (stem.Length > 100) stem = stem[..100];
        var plain = Path.Combine(directory, stem + "." + format);
        if (!File.Exists(plain) && !Directory.Exists(plain)) return plain;
        return Path.Combine(directory, stem + "-" + id.ToString("N")[..8] + "." + format);
    }

    /// <summary>A name as Windows accepts it for a file.</summary>
    public static string FileName(string name) => RecorderWavStore.NormalizeTitle(name, 100) is { Length: > 0 } safe ? safe : "recording";

    /// <summary>Whether the engine returned times that are good for subtitles.</summary>
    public static bool HasSubtitles(IReadOnlyList<TranscriptionSegment> segments, double duration) => double.IsFinite(duration) && duration > 0 && segments.Count > 0
        && segments.Zip(segments.Skip(1), (a, b) => b.Start >= a.Start).All(ordered => ordered) && segments.All(s =>
        !string.IsNullOrWhiteSpace(s.Text) && double.IsFinite(s.Start) && double.IsFinite(s.End) && s.Start >= 0 && s.End > s.Start && s.End <= duration + 1);

    /// <summary>What the file holds: the text, or subtitles made of the segments as the engine returned them.</summary>
    public static string Content(string text, IReadOnlyList<TranscriptionSegment> segments, double duration, string format)
    {
        if (format == "txt") return text;
        if (!HasSubtitles(segments, duration)) throw new InvalidOperationException(Loc.T("This provider did not return usable subtitle timing."));
        return format switch { "srt" => SubtitleExporter.ToSrt(segments), "vtt" => SubtitleExporter.ToWebVtt(segments), _ => throw new ArgumentException("Unsupported format.", nameof(format)) };
    }

    /// <summary>Atomically publishes UTF-8. An already checkpointed destination may be verified, never overwritten.</summary>
    public static async Task PublishAsync(string destination, string text, CancellationToken ct, bool verifyExisting = false)
    {
        if (File.Exists(destination))
        {
            if (verifyExisting && new FileInfo(destination).Length <= 16 * 1024 * 1024 && await File.ReadAllTextAsync(destination, ct) == text) return;
            throw new IOException(Loc.T("The export destination already exists. The existing file was preserved."));
        }
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".transcript-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    /// <summary>Saves several texts into a folder. What cannot be saved is named and does not stop the others.</summary>
    public static async Task<IReadOnlyList<string>> ExportBatchAsync(IReadOnlyList<TranscriptExport> texts, string directory, string format, CancellationToken ct = default)
    {
        var failures = new List<string>();
        foreach (var text in texts)
        {
            ct.ThrowIfCancellationRequested();
            try { await PublishAsync(Destination(directory, FileName(text.Name) + "." + format, format, text.Id), Content(text.Text, text.Segments, text.Duration, format), ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { failures.Add(text.Name + ": " + ex.Message); }
        }
        return failures;
    }
}
