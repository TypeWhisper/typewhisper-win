namespace TypeWhisper.Presentation;

/// <summary>Publishes mono 16 kHz recordings atomically into an explicit profile directory.</summary>
public static class RecorderWavStore
{
    /// <summary>Returns a bounded title safe for Windows filenames on every host platform.</summary>
    public static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var safe = new string(title.Select(c => c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        if (safe.Length > 64)
        {
            safe = safe[..64];
            if (char.IsHighSurrogate(safe[^1])) safe = safe[..^1];
        }
        return safe.TrimEnd(' ', '.');
    }

    /// <summary>Mixes a spooled recording into a WAV on a worker thread; unsuccessful publication removes only its own
    /// temporary file and keeps the spool for another attempt.</summary>
    public static Task<string> SaveAsync(string directory, RecorderSpool spool, string? title = null) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(spool);
        Directory.CreateDirectory(directory);
        var safeTitle = NormalizeTitle(title);
        var prefix = safeTitle.Length == 0 ? "recording" : $"recording-{safeTitle}";
        var path = Path.Combine(directory, $"{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
        var temporary = path + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                spool.WriteWave(output);
            File.Move(temporary, path);
            return path;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    });
}
