using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class LocalApiWorkflowsTests : IAsyncLifetime
{
    private const string Token = "a7d18284e6504fe2a1cc070c62850709";
    private const string FirstId = "0f0a4c5e-6d0c-4a55-9f0e-3c8a1f1f2b7d";
    private const string SecondId = "7b0e3a52-52a6-4f0c-8c53-0f1b7f0d9d11";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "typewhisper-api-workflows-" + Guid.NewGuid().ToString("N"));
    private readonly Backend _backend = new();
    private WorkflowShortcutCatalog? _shortcuts;
    private LocalHttpApi _server = null!;
    private HttpClient _client = null!;
    private string WorkflowPath => Path.Combine(_directory, "workflows.json");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            _server = new(((IPEndPoint)listener.LocalEndpoint).Port, Token, (request, ct) => Task.FromResult(
                new LocalApiDataHandler(Path.Combine(_directory, "dictionary.json"), WorkflowPath, _shortcuts).Handle(request, ct)
                ?? LocalApiResponse.Json(404, new { })));
        }
        await _server.StartAsync();
        _client = new() { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/"), Timeout = TimeSpan.FromSeconds(10) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _server.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public async Task ListReturnsTheMacShapeForEveryWorkflowInOrder()
    {
        Seed(Shortcut(SecondId, "CTRL+K") with { Name = "Second", SortOrder = 2, IsEnabled = false },
            Shortcut(FirstId, "CTRL+J") with { Name = "First", SortOrder = 1, Template = WorkflowTemplate.CleanedText });
        using var response = await _client.GetAsync("v1/workflows");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"workflows\":[{\"id\":\"" + FirstId + "\",\"name\":\"First\",\"template\":\"cleanedText\"},"
            + "{\"id\":\"" + SecondId + "\",\"name\":\"Second\",\"template\":\"custom\"}]}", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ListWithoutStoredWorkflowsIsEmpty() =>
        Assert.Equal("{\"workflows\":[]}", await _client.GetStringAsync("v1/workflows"));

    [Fact]
    public async Task DeleteReleasesOnlyTheShortcutsOfTheDeletedWorkflow()
    {
        Seed(Shortcut(FirstId, "CTRL+J", "CTRL+L"), Shortcut(SecondId, "CTRL+K"));
        Assert.Equal("CTRL+J,CTRL+L,CTRL+K", _backend.Value);

        using var response = await _client.DeleteAsync("v1/workflows/" + FirstId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"id\":\"" + FirstId + "\"}", await response.Content.ReadAsStringAsync());
        Assert.Equal("CTRL+K", _backend.Value);
        Assert.Null(_shortcuts!.Resolve("CTRL+J"));
        Assert.Null(_shortcuts.Resolve("CTRL+L"));
        Assert.Equal(SecondId, _shortcuts.Resolve("CTRL+K")?.Id);
        Assert.Equal(SecondId, Assert.Single(Stored()).Id);
        Assert.DoesNotContain(FirstId, await _client.GetStringAsync("v1/workflows"));
        // The released shortcut can be assigned again, and the ID is unknown from now on.
        Assert.Null(_shortcuts.ValidateDraft("new", "CTRL+J", true));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync("v1/workflows/" + FirstId)).StatusCode);
    }

    [Fact]
    public async Task DeleteBeforeShortcutsAreRegisteredRemovesTheStoredWorkflow()
    {
        Seed(Shortcut(FirstId, "CTRL+J"), Shortcut(SecondId, "CTRL+K"));
        _shortcuts = null;
        Assert.Equal(HttpStatusCode.OK, (await _client.DeleteAsync("v1/workflows/" + FirstId)).StatusCode);
        Assert.Equal(SecondId, Assert.Single(Stored()).Id);
    }

    [Theory]
    [InlineData("not-a-uuid", HttpStatusCode.BadRequest, "bad_request")]
    [InlineData("%20", HttpStatusCode.BadRequest, "bad_request")]
    [InlineData("run", HttpStatusCode.BadRequest, "bad_request")]
    [InlineData("3a5f3f0e-0000-4000-8000-000000000000", HttpStatusCode.NotFound, "not_found")]
    [InlineData("0F0A4C5E-6D0C-4A55-9F0E-3C8A1F1F2B7D", HttpStatusCode.NotFound, "not_found")]
    [InlineData("0f0a4c5e6d0c4a559f0e3c8a1f1f2b7d", HttpStatusCode.NotFound, "not_found")]
    public async Task MalformedAndUnknownIdsChangeNothing(string id, HttpStatusCode status, string code)
    {
        Seed(Shortcut(FirstId, "CTRL+J"));
        var before = File.ReadAllBytes(WorkflowPath);
        using var response = await _client.DeleteAsync("v1/workflows/" + id);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await ErrorCode(response));
        Assert.Equal(before, File.ReadAllBytes(WorkflowPath));
        Assert.Equal("CTRL+J", _backend.Value);
    }

    [Theory]
    [InlineData("0f0a4c5e6d0c4a559f0e3c8a1f1f2b7d", "0f0a4c5e6d0c4a559f0e3c8a1f1f2b7d")]
    [InlineData("dev-workflow-cleanup", "dev-workflow-cleanup")]
    [InlineData("team/übersetzen", "team%2F%C3%BCbersetzen")]
    public async Task DeleteAcceptsEveryStoredIdAsListed(string stored, string requested)
    {
        Seed(Shortcut(stored, "CTRL+J"));
        using var response = await _client.DeleteAsync("v1/workflows/" + requested);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(stored, body.RootElement.GetProperty("id").GetString());
        Assert.Empty(Stored());
    }

    [Fact]
    public async Task RepeatedDeleteKeepsAWorkflowWithAnotherSpellingOfTheSameUuid()
    {
        var other = FirstId.ToUpperInvariant();
        Seed(Shortcut(FirstId, "CTRL+J"), Shortcut(other, "CTRL+K"));
        Assert.Equal(HttpStatusCode.OK, (await _client.DeleteAsync("v1/workflows/" + FirstId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync("v1/workflows/" + FirstId)).StatusCode);
        Assert.Equal(other, Assert.Single(Stored()).Id);
        Assert.Equal("CTRL+K", _backend.Value);
    }

    [Fact]
    public async Task UnsupportedWorkflowIsListedButNotDeleted()
    {
        Seed(new Workflow { Id = FirstId, Name = "Unsupported", Template = WorkflowTemplate.Custom, Trigger = WorkflowTrigger.Manual(),
            Behavior = new() { FineTuning = "Keep", Settings = new Dictionary<string, string> { ["future"] = "value" } } });
        Assert.Contains(FirstId, await _client.GetStringAsync("v1/workflows"));
        using var response = await _client.DeleteAsync("v1/workflows/" + FirstId);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("conflict", await ErrorCode(response));
        Assert.Single(Stored());
    }

    [Fact]
    public async Task FailedSaveKeepsTheWorkflowAndItsShortcut()
    {
        Seed(Shortcut(FirstId, "CTRL+J"));
        _shortcuts = new(new ManualWorkflowStore(WorkflowPath, _ => false), _backend, _ => null);
        Assert.Null(_shortcuts.Initialize());
        using var response = await _client.DeleteAsync("v1/workflows/" + FirstId);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("Previous shortcuts still apply", await response.Content.ReadAsStringAsync());
        Assert.Single(Stored());
        Assert.Equal(FirstId, _shortcuts.Resolve("CTRL+J")?.Id);
    }

    [Fact]
    public async Task BothRoutesRequireTheTokenAndRejectArguments()
    {
        Seed(Shortcut(FirstId, "CTRL+J"));
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("v1/workflows?limit=1")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.DeleteAsync("v1/workflows/" + FirstId + "?force=1")).StatusCode);
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync("v1/workflows")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.DeleteAsync("v1/workflows/" + FirstId)).StatusCode);
        Assert.Single(Stored());
    }

    [Fact]
    public async Task UnreadableCatalogIsReportedAndKept()
    {
        File.WriteAllText(WorkflowPath, "invalid");
        Assert.Equal(HttpStatusCode.InternalServerError, (await _client.GetAsync("v1/workflows")).StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, (await _client.DeleteAsync("v1/workflows/" + FirstId)).StatusCode);
        Assert.Equal("invalid", File.ReadAllText(WorkflowPath));
    }

    private static Workflow Shortcut(string id, params string[] chords) => new()
    {
        Id = id, Name = id, Template = WorkflowTemplate.Custom,
        Trigger = WorkflowTrigger.Hotkey(chords, WorkflowHotkeyBehavior.ProcessSelectedText),
        Behavior = new() { FineTuning = "Summarize accurately.", ProviderOverride = "provider", ModelOverride = "model" }
    };

    private void Seed(params Workflow[] workflows)
    {
        Assert.True(new WorkflowService(WorkflowPath).TryReplaceAll(workflows));
        _shortcuts = new(new ManualWorkflowStore(WorkflowPath), _backend, _ => null);
        Assert.Null(_shortcuts.Initialize());
    }

    private IReadOnlyList<Workflow> Stored() => new ManualWorkflowStore(WorkflowPath).Read();

    private static async Task<string?> ErrorCode(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private sealed class Backend : IShortcutRegistrationBackend
    {
        public string Value { get; private set; } = "";
        public string? TryChange(string value) { Value = value; return null; }
    }
}
