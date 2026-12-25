using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class HistoryDeletionSyncTests : IDisposable
{
    private static readonly string Deleted = "611e9625-773b-450a-a0cf-a4af0175e57b";
    private static readonly string Kept = "73cf1213-1d9f-44ef-9568-87d45017902f";
    private readonly string _directory = Path.Join(Path.GetTempPath(), "typewhisper-history-deletion-" + Guid.NewGuid());
    private readonly HistoryService _history;
    private HistorySyncState _state = new();
    private int _saves;

    public HistoryDeletionSyncTests()
    {
        Directory.CreateDirectory(_directory);
        _history = new HistoryService(Path.Join(_directory, "history.json")) { ThrowOnLoadFailure = true };
        foreach (var id in new[] { Deleted, Kept })
            Assert.True(_history.TryAddRecord(new TranscriptionRecord { Id = id, Timestamp = DateTime.UtcNow.AddMinutes(-5), RawText = "text", FinalText = "text" }));
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private Task<LocalApiResponse> DeleteThroughApiAsync(string id)
    {
        var actions = HistoryDeletionSync.CreateActions(_history, () => _state, next => { _state = next; _saves++; });
        return new LocalApiHistory(new HistoryReader(_history), actions)
            .HandleAsync(new("DELETE", "/v1/history", [], null, new Dictionary<string, string?> { ["id"] = id }));
    }

    private HistorySyncResult Sync() =>
        HistoryFolderSync.Sync(_directory, "this-pc", _state, _history.Records.ToArray(), "PC", "1.0", DateTime.UtcNow);

    private string[] PublishedDeletions() => Directory.EnumerateFiles(_directory, "*.json", SearchOption.AllDirectories)
        .Where(file => Path.GetFileName(Path.GetDirectoryName(file)) == "this-pc" && file.Contains(Path.DirectorySeparatorChar + "ops" + Path.DirectorySeparatorChar))
        .Select(file => JsonDocument.Parse(File.ReadAllText(file)).RootElement)
        .Where(operation => operation.GetProperty("kind").GetString() == "delete")
        .Select(operation => operation.GetProperty("itemId").GetString()!).ToArray();

    [Fact]
    public async Task ApiDeletionPublishesExactlyOneDeletion()
    {
        _state.Enabled = true;
        Sync();
        Assert.Empty(PublishedDeletions());

        var response = await DeleteThroughApiAsync(Deleted);
        Assert.Equal((200, """{"deleted":true}"""), (response.StatusCode, System.Text.Encoding.UTF8.GetString(response.Body)));
        Sync();
        Sync();

        Assert.Equal(HistoryFolderSync.ItemId(Guid.Parse(Deleted)), Assert.Single(PublishedDeletions()));
        Assert.Equal(Kept, Assert.Single(_history.Records).Id);
        Assert.Equal(1, _saves);
        // A second request finds nothing and records nothing.
        Assert.Equal(404, (await DeleteThroughApiAsync(Deleted)).StatusCode);
        Assert.Equal(1, _saves);
    }

    // The entry came back after a deletion that was sent with a date ahead of this clock.
    [Fact]
    public async Task RepeatedDeletionIsNewerThanTheLastOneSent()
    {
        var last = DateTime.UtcNow.Date.AddHours(DateTime.UtcNow.Hour + 2);
        _state.Enabled = true;
        _state.ExportedVersions[HistoryFolderSync.ItemId(Guid.Parse(Deleted)) + "#delete"] = last.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        await DeleteThroughApiAsync(Deleted);
        Assert.Equal(last.AddMilliseconds(1), Assert.Single(_state.ExplicitDeletions).Value);
    }

    [Fact]
    public async Task ApiDeletionWithHistorySyncOffOnlyDeletesLocally()
    {
        var response = await DeleteThroughApiAsync(Deleted);
        Assert.Equal((200, """{"deleted":true}"""), (response.StatusCode, System.Text.Encoding.UTF8.GetString(response.Body)));
        Assert.Equal(Kept, Assert.Single(_history.Records).Id);
        Assert.Empty(_state.ExplicitDeletions);
        Assert.Equal(0, _saves);
    }

    // The local API once created its own HistoryActions without the connection to sync, so its deletions stayed local.
    [Fact]
    public void AppCreatesHistoryActionsOnlyWithTheConnectionToSync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Join(root.FullName, "src", "TypeWhisper.WinUI"))) root = root.Parent;
        Assert.NotNull(root);
        var creation = new Regex(@"new\s+HistoryActions\s*\(|\bHistoryActions\s+\w+\s*(\{[^}]*\}\s*)?=>?\s*new\s*\(");
        var creators = Directory.EnumerateFiles(Path.Join(root.FullName, "src", "TypeWhisper.WinUI"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(root.FullName, file).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(file => creation.IsMatch(File.ReadAllText(file))).Select(Path.GetFileName);
        Assert.Equal(["HistoryDeletionSync.cs"], creators);
    }
}
