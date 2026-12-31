using System.Globalization;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>What the sound of an entry came from.</summary>
public enum RecordingKind
{
    /// <summary>The sound of the computer, alone or with the microphone.</summary>
    Computer,
    /// <summary>The microphone alone.</summary>
    Microphone,
    /// <summary>A recording of an earlier version, which does not say what it recorded.</summary>
    Recording,
    /// <summary>An audio file of the user.</summary>
    File,
    /// <summary>A video file of the user.</summary>
    Video
}

/// <summary>What there is to say and to do about the text of an entry.</summary>
public enum RecordingState
{
    /// <summary>Nobody asked for the text yet.</summary>
    NoText,
    /// <summary>It is transcribed as soon as its turn comes.</summary>
    Waiting,
    /// <summary>The user has not said yet whether the sound may be sent to the selected service.</summary>
    Asking,
    /// <summary>It is being transcribed.</summary>
    Transcribing,
    /// <summary>The text is there.</summary>
    Ready,
    /// <summary>There is no text, and the reason is known.</summary>
    Failed,
    /// <summary>The recording itself cannot be read.</summary>
    Damaged
}

/// <summary>A recording of the recorder or a file of the user, with its text.</summary>
public sealed record RecordingItem(string Path, string Title, DateTimeOffset At, RecordingKind Kind, RecordingState State)
{
    /// <summary>The file in the queue, or null for a recording.</summary>
    public FileTranscriptionJob? File { get; init; }
    /// <summary>The file in the watched folder, or null.</summary>
    public WatchedFile? Watched { get; init; }
    /// <summary>Whether it is a recording of the recorder and not a file of the user.</summary>
    public bool IsRecording => File is null && Watched is null;
    /// <summary>Whether the microphone was recorded besides the sound of the computer.</summary>
    public bool Both { get; init; }
    /// <summary>How long it is, when known.</summary>
    public TimeSpan? Length { get; init; }
    /// <summary>The text, when it is ready.</summary>
    public string Text { get; init; } = "";
    /// <summary>The timed segments, if the engine returned any.</summary>
    public IReadOnlyList<TranscriptionSegment> Segments { get; init; } = [];
    /// <summary>The single words with their times, if the engine returned any. They belong to <see cref="Text"/>.</summary>
    public IReadOnlyList<TranscriptionSegment> Words { get; init; } = [];
    /// <summary>The times of its words as they were saved, or empty.</summary>
    public IReadOnlyList<int> Times { get; init; } = [];
    /// <summary>When the words of the text were said, as precisely as anybody knows.</summary>
    public SpokenTimes SpokenTimes => Times.Count > 0 ? SpokenTimes.Read(Times) : SpokenTimes.Of(Text, Words.Count > 0 ? Words : Segments);
    /// <summary>Why there is no text, or what did not work although there is one.</summary>
    public string? Problem { get; init; }
    /// <summary>The model that wrote the text.</summary>
    public string? Model { get; init; }
    /// <summary>The identifier of the History record of the text, or null when there is none.</summary>
    public string? RecordId { get; init; }

    /// <summary>Whether subtitles can be made of it.</summary>
    public bool HasSubtitles => State == RecordingState.Ready && TranscriptFileExport.HasSubtitles(Segments, Length?.TotalSeconds ?? 0);
    /// <summary>What is saved when the text is exported.</summary>
    public TranscriptExport Export => new(File?.Id ?? Watched?.Id ?? Guid.NewGuid(), IsRecording ? Title : System.IO.Path.GetFileNameWithoutExtension(Path), Text, Segments, Length?.TotalSeconds ?? 0);
}

/// <summary>The entries of one day, the newest first.</summary>
public sealed record RecordingDay(DateOnly Day, IReadOnlyList<RecordingItem> Items);

/// <summary>Puts recordings and files into one list.</summary>
public static partial class RecordingList
{
    private static readonly string[] Videos = [".mp4", ".mov", ".webm", ".mkv", ".avi"];

    /// <summary>A recording with its text.</summary>
    /// <param name="entry">The recording.</param>
    /// <param name="text">Its text, or null when nobody asked for it.</param>
    /// <param name="language">The language of the app, for the date in the name of a recording without one.</param>
    /// <param name="region">How the user writes times.</param>
    /// <param name="zone">Where the user is.</param>
    public static RecordingItem Of(RecorderLibraryEntry entry, RecordingText? text, CultureInfo language, CultureInfo region, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var name = Recorded().Match(System.IO.Path.GetFileNameWithoutExtension(entry.Name));
        var saved = name.Success && DateTime.TryParseExact(name.Groups["saved"].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var stamp) ? new DateTimeOffset(stamp) : entry.CreatedAt;
        // The user remembers when it began, the file knows when it was saved.
        var at = saved > DateTimeOffset.MinValue + (entry.Duration ?? default) ? saved - (entry.Duration ?? default) : saved;
        var title = entry.Info?.Title ?? (name.Success ? name.Groups["title"].Value : System.IO.Path.GetFileNameWithoutExtension(entry.Name));
        var local = TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local);
        title = title switch
        {
            "" => Loc.T("Recording {0}, {1}", local.ToString(language.DateTimeFormat.MonthDayPattern, language), local.ToString("t", region)),
            "recovered" => Loc.T("Recovered recording"),
            _ => title
        };
        var state = entry.Error is not null ? RecordingState.Damaged : text?.Status switch
        {
            RecordingTextStatus.Waiting => RecordingState.Waiting,
            RecordingTextStatus.Asking => RecordingState.Asking,
            RecordingTextStatus.Transcribing => RecordingState.Transcribing,
            RecordingTextStatus.Ready => RecordingState.Ready,
            RecordingTextStatus.Failed => RecordingState.Failed,
            _ => RecordingState.NoText
        };
        return new(entry.FilePath, title, at, entry.Info switch { null => RecordingKind.Recording, { ComputerSound: true } => RecordingKind.Computer, _ => RecordingKind.Microphone }, state)
        {
            Both = entry.Info is { ComputerSound: true, Microphone: true }, Length = entry.Duration, Text = state == RecordingState.Ready ? text!.Text : "",
            Segments = text?.Segments ?? [], Times = text?.Times ?? [], Model = text?.DisplayName, RecordId = state == RecordingState.Ready ? text!.RecordId : null,
            Problem = entry.Error is not null ? Loc.T("Could not read recording: {0}", entry.Error) : state == RecordingState.Ready ? Remark(text!.RepeatError, text.Warning) : text?.Error
        };
    }

    /// <summary>A file of the user with its text.</summary>
    public static RecordingItem Of(FileTranscriptionJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var kind = Videos.Contains(System.IO.Path.GetExtension(job.Path), StringComparer.OrdinalIgnoreCase) ? RecordingKind.Video : RecordingKind.File;
        var state = job.Status switch
        {
            FileTranscriptionStatus.Queued => job.Requested ? RecordingState.Waiting : RecordingState.NoText,
            FileTranscriptionStatus.Processing => RecordingState.Transcribing,
            FileTranscriptionStatus.Ready => RecordingState.Ready,
            FileTranscriptionStatus.Failed => RecordingState.Failed,
            _ => RecordingState.NoText
        };
        return new(job.Path, job.Name, job.AddedAt, kind, state)
        {
            File = job, Length = job.Result is { Duration: > 0 } known && double.IsFinite(known.Duration) ? TimeSpan.FromSeconds(known.Duration) : null, Text = job.Result?.Text ?? "",
            Segments = job.Result?.Segments ?? [], Words = job.Result?.Words ?? [], Model = job.Result?.DisplayName, RecordId = job.Result?.RecordId, Problem = state == RecordingState.Failed ? job.Stage : Remark(job.RepeatError, job.Result?.Warning)
        };
    }

    /// <summary>A file of the watched folder with its text.</summary>
    /// <param name="file">The file.</param>
    /// <param name="wanted">Whether its turn still comes.</param>
    public static RecordingItem Of(WatchedFile file, bool wanted)
    {
        ArgumentNullException.ThrowIfNull(file);
        var result = file.Result;
        // A text that could not be saved in the folder is there all the same.
        var state = result is not null ? RecordingState.Ready : file.Status switch
        {
            "Processing" => RecordingState.Transcribing,
            "Queued" when wanted => RecordingState.Waiting,
            "Failed" => RecordingState.Failed,
            _ => RecordingState.NoText
        };
        return new(file.Path, System.IO.Path.GetFileName(file.Path), file.FoundAt ?? new DateTimeOffset(file.ModifiedTicks, TimeSpan.Zero),
            Videos.Contains(System.IO.Path.GetExtension(file.Path), StringComparer.OrdinalIgnoreCase) ? RecordingKind.Video : RecordingKind.File, state)
        {
            Watched = file, Length = result is { Duration: > 0 } && double.IsFinite(result.Duration) ? TimeSpan.FromSeconds(result.Duration) : null, Text = result?.Text ?? "",
            Segments = result?.Segments ?? [], Model = result?.DisplayName ?? result?.Model, RecordId = result?.RecordId,
            Problem = result is not null && file.Status == "Failed" ? Loc.T("The text is not saved in the folder: {0}", file.Message ?? "") : file.Message
        };
    }

    private static string? Remark(string? repeatError, string? warning) => repeatError is null ? warning
        : Loc.T("Not transcribed again: {0}", repeatError) + (warning is null ? "" : "\n" + warning);

    /// <summary>The entries that match the search, by the day the user knows them from.</summary>
    /// <param name="items">Recordings and files in any order.</param>
    /// <param name="query">What the user searches in names and texts, or nothing.</param>
    /// <param name="zone">Where the user is.</param>
    public static IReadOnlyList<RecordingDay> Days(IEnumerable<RecordingItem> items, string query = "", TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(query);
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // By the rules of a language, a search through many long texts takes half a second for every key.
        return items.Where(item => words.All(word => item.Title.Contains(word, StringComparison.OrdinalIgnoreCase) || item.Text.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(item => item.At).ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(item => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(item.At, zone ?? TimeZoneInfo.Local).DateTime))
            .Select(day => new RecordingDay(day.Key, day.ToArray())).ToArray();
    }

    /// <summary>The beginning of a text in one line.</summary>
    public static string Preview(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Spaces().Replace(text.Length > 300 ? text[..300] : text, " ").Trim();
    }

    /// <summary>
    /// How far the keys move within a sound of this length, as shares of it: an arrow key five seconds, Page Up and Page
    /// Down thirty. The finest step is one second or less.
    /// </summary>
    public static (double Finest, double Small, double Large) KeySteps(TimeSpan length)
    {
        var seconds = Math.Max(1, length.TotalSeconds);
        return (Math.Min(0.001, 1 / seconds), Math.Min(0.1, 5 / seconds), Math.Min(0.25, 30 / seconds));
    }

    /// <summary>A length as a clock shows it.</summary>
    public static string Clock(TimeSpan length)
    {
        var whole = TimeSpan.FromSeconds(Math.Round(length.TotalSeconds));
        return whole.TotalHours >= 1 ? $"{(int)whole.TotalHours}:{whole.Minutes:00}:{whole.Seconds:00}" : $"{whole.Minutes}:{whole.Seconds:00}";
    }

    [GeneratedRegex(@"^recording(-(?<title>.+))?-(?<saved>\d{8}-\d{6})-[0-9a-f]{32}$")]
    private static partial Regex Recorded();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
