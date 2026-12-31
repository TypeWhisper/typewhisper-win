namespace TypeWhisper.Presentation;

/// <summary>Publishes 16 kHz recordings atomically into an explicit profile directory.</summary>
public static class RecorderWavStore
{
    /// <summary>Returns a bounded title safe for Windows filenames on every host platform.</summary>
    /// <param name="title">The title.</param>
    /// <param name="maximum">How long it may be.</param>
    public static string NormalizeTitle(string? title, int maximum = 64)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var safe = new string(title.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        if (safe.Length > maximum)
        {
            safe = safe[..maximum];
            if (char.IsHighSurrogate(safe[^1])) safe = safe[..^1];
        }
        return safe.TrimEnd(' ', '.');
    }

    /// <summary>Whether a file has the name of a recording, which ends with its identity.</summary>
    internal static bool IsRecordingName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.StartsWith("recording-", StringComparison.OrdinalIgnoreCase) && name.Length > 43 && name[^33] == '-' && Guid.TryParseExact(name[^32..], "N", out _);
    }

    /// <summary>When a file with the name of a recording was saved, in a form that sorts by time.</summary>
    internal static string TimeInName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        return name.Length < 48 ? "" : name[^48..^33];
    }

    /// <summary>Whether a WAV of <paramref name="spool"/> was already published into <paramref name="directory"/>.</summary>
    public static bool IsPublished(string directory, RecorderSpool spool)
    {
        ArgumentNullException.ThrowIfNull(spool);
        return Directory.Exists(directory) && Directory.EnumerateFiles(directory, $"*-{spool.Id}.wav").Any();
    }

    /// <summary>Mixes a spooled recording into a WAV on a worker thread; unsuccessful publication removes only its own
    /// temporary file and keeps the spool for another attempt. With <paramref name="separate"/> the microphone is on the left
    /// and the computer sound on the right.</summary>
    public static Task<string> SaveAsync(string directory, RecorderSpool spool, string? title = null, bool separate = false) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(spool);
        Directory.CreateDirectory(directory);
        var safeTitle = NormalizeTitle(title);
        var prefix = safeTitle.Length == 0 ? "recording" : $"recording-{safeTitle}";
        // Named after the spool, so recovery can tell that a recording whose track files remain was already published.
        var path = Path.Combine(directory, $"{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{spool.Id}.wav");
        var temporary = path + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                spool.WriteWave(output, title, separate);
            File.Move(temporary, path);
            return path;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    });
}
