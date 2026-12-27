using System.Text;
using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Reading History straight from its file gives what reading it as one text gave.</summary>
public sealed class HistoryServiceLoadTests : IDisposable
{
    private const string First = "Grüße aus Köln, 東京 und 🙂";
    private readonly string _directory = Directory.CreateTempSubdirectory("tw_history_load_").FullName;
    private string FilePath => Path.Combine(_directory, "history.json");

    private static readonly string Entries = JsonSerializer.Serialize(new[] { Entry("1", First), Entry("2", "Second entry") },
        new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static TranscriptionRecord Entry(string id, string text) =>
        new() { Id = id, Timestamp = new DateTime(2026, 12, 24, 18, 0, 0, DateTimeKind.Utc), RawText = text, FinalText = text, AppName = "Notepad" };

    // How the file was read before.
    private static List<TranscriptionRecord> ReadAsText(string path, bool throwOnFailure)
    {
        try
        {
            if (!throwOnFailure && !File.Exists(path)) return [];
            return JsonSerializer.Deserialize<List<TranscriptionRecord>>(File.ReadAllText(path)) ?? [];
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch when (!throwOnFailure) { return []; }
    }

    private static string Outcome(Func<IEnumerable<TranscriptionRecord>> read)
    {
        try { return JsonSerializer.Serialize(read()); }
        catch (Exception ex) { return ex.GetType().FullName!; }
    }

    // Both ways of handling a failure give the same as before. Returns what the app gets, which reports failures.
    private static string SameAsBefore(string path)
    {
        Assert.Equal(Outcome(() => ReadAsText(path, throwOnFailure: false)), Outcome(() => new HistoryService(path).Records));
        var expected = Outcome(() => ReadAsText(path, throwOnFailure: true));
        Assert.Equal(expected, Outcome(() => new HistoryService(path) { ThrowOnLoadFailure = true }.Records));
        return expected;
    }

    private static byte[] Damaged(string text, string at)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        // 0xFF never occurs in UTF-8.
        bytes[bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(at))] = 0xFF;
        return bytes;
    }

    public static TheoryData<string, byte[], int> ReadableFiles => new()
    {
        { "UTF-8", Encoding.UTF8.GetBytes(Entries), 2 },
        { "UTF-8 with a byte order mark", [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(Entries)], 2 },
        { "UTF-16 with a byte order mark", [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes(Entries)], 2 },
        { "big-endian UTF-16 with a byte order mark", [.. Encoding.BigEndianUnicode.Preamble, .. Encoding.BigEndianUnicode.GetBytes(Entries)], 2 },
        { "invalid bytes in a text", Damaged(Entries, "Second entry"), 2 },
        { "invalid bytes in an app name", Damaged(Entries, "Notepad"), 2 },
        { "invalid bytes in the name of a field", Damaged(Entries, "AppName"), 2 },
        { "null", Encoding.UTF8.GetBytes("null"), 0 },
        { "no entries", Encoding.UTF8.GetBytes("[]"), 0 }
    };

    [Theory]
    [MemberData(nameof(ReadableFiles))]
    public void ReadableFilesLoadAsBefore(string name, byte[] content, int entries)
    {
        File.WriteAllBytes(FilePath, content);
        var loaded = JsonSerializer.Deserialize<List<TranscriptionRecord>>(SameAsBefore(FilePath))!;
        Assert.True(entries == loaded.Count, name);
        if (entries > 0) Assert.Equal(First, loaded[0].FinalText);
    }

    public static TheoryData<string, byte[]> UnreadableFiles => new()
    {
        { "empty", [] },
        { "only a byte order mark", Encoding.UTF8.GetPreamble() },
        { "cut off inside a text", Encoding.UTF8.GetBytes(Entries)[..^40] },
        { "cut off between two entries", Encoding.UTF8.GetBytes(Entries[..(Entries.IndexOf("},", StringComparison.Ordinal) + 2)]) },
        { "invalid bytes and cut off", Damaged(Entries, "Second entry")[..^40] },
        { "zeros behind the entries", [.. Encoding.UTF8.GetBytes(Entries), 0, 0, 0] },
        { "UTF-16 without a byte order mark", Encoding.Unicode.GetBytes(Entries) }
    };

    [Theory]
    [MemberData(nameof(UnreadableFiles))]
    public void UnreadableFilesFailAsBefore(string name, byte[] content)
    {
        File.WriteAllBytes(FilePath, content);
        Assert.True(typeof(JsonException).FullName == SameAsBefore(FilePath), name);
        Assert.Equal(content, File.ReadAllBytes(FilePath));
    }

    [Fact]
    public void ALockedFileFailsAsBeforeAndLoadsOnceItIsFree()
    {
        File.WriteAllText(FilePath, Entries);
        var history = new HistoryService(FilePath) { ThrowOnLoadFailure = true };
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(typeof(IOException).FullName, SameAsBefore(FilePath));
            Assert.Throws<IOException>(() => history.Records);
        }
        Assert.Equal(2, history.Records.Count);
    }

    [Fact]
    public void AMissingFileOrFolderIsAnEmptyHistoryAsBefore()
    {
        Assert.Equal("[]", SameAsBefore(FilePath));
        Assert.Equal("[]", SameAsBefore(Path.Combine(_directory, "missing", "history.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddingAnEntryKeepsThoseOfAFileWithInvalidBytes(bool throwOnFailure)
    {
        File.WriteAllBytes(FilePath, Damaged(Entries, "Second entry"));
        Assert.True(new HistoryService(FilePath) { ThrowOnLoadFailure = throwOnFailure }.TryAddRecord(Entry("3", "Third entry")));

        var loaded = new HistoryService(FilePath) { ThrowOnLoadFailure = throwOnFailure }.Records;
        Assert.Equal(["3", "1", "2"], loaded.Select(record => record.Id));
        Assert.Equal([First, "\uFFFDecond entry"], loaded.Skip(1).Select(record => record.RawText));
    }

    [Fact]
    public async Task AFileIsReleasedAfterLoading()
    {
        File.WriteAllBytes(FilePath, Damaged(Entries, "Second entry"));
        var history = new HistoryService(FilePath) { ThrowOnLoadFailure = true };
        await history.EnsureLoadedAsync();
        using var exclusive = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(2, history.TotalRecords);
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
