using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using TypeWhisper.Plugin.CohereTranscribe;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Device = TypeWhisper.PluginSDK.Models.TranscriptionAccelerationPreference;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Cohere Transcribe while the organization refuses downloads: nothing is fetched, nothing is deleted.</summary>
public sealed class ModelDownloadRefusalTests : IDisposable
{
    private const string Model = CohereTranscribePlugin.ModelId;
    private readonly string _root = Path.Join(Path.GetTempPath(), $"tw-cohere-refusal-{Guid.NewGuid():N}");
    private readonly Files _files = new();
    private readonly Server _server = new();
    private long? _rule;
    private string? Refusal() => DownloadRule.Refusal(_rule);

    public ModelDownloadRefusalTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Every file with its content, so a test sees anything that was added, changed or removed.
    private string[] Snapshot() => Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(_root, path) + (File.Exists(path) ? "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : ""))
        .Order(StringComparer.Ordinal).ToArray();

    private static RemoteArtifact Artifact(byte[] content) =>
        new("model.bin", "https://fixture.invalid/model", content.Length, Convert.ToHexString(SHA256.HashData(content)));

    private async Task AssertRefusedAsync(Func<Task> use)
    {
        var error = await Assert.ThrowsAsync<ModelDownloadRefusedException>(use);
        Assert.Equal(Refusal(), error.Message);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(DownloadRule.Invalid, false)]
    [InlineData(0L, true)]
    public async Task AModelFileThatIsMissingOrDamagedIsNeitherDownloadedNorTouched(long value, bool damaged)
    {
        _rule = value;
        byte[] content = [1, 2, 3, 4];
        var download = new Download(content);
        using var client = new HttpClient(download);
        using var assets = new CohereLocalAssetManager(_root, client, downloadRefusal: Refusal);
        var path = Path.Join(_root, "Models", "model.bin");
        if (damaged)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, [4, 3, 2, 1]);
            await File.WriteAllTextAsync(path + ".sha256", "earlier marker");
            // Longer than the file it belongs to, which an allowed download discards first.
            await File.WriteAllBytesAsync(path + ".download", new byte[9]);
        }
        var before = Snapshot();
        await AssertRefusedAsync(() => assets.EnsureArtifactAsync(Artifact(content), path, null, default));
        await AssertRefusedAsync(() => assets.DownloadVerifiedAsync(Artifact(content), path + ".download", null, default));
        Assert.Equal(before, Snapshot());
        Assert.Equal(0, download.Requests);

        _rule = null;
        await assets.EnsureArtifactAsync(Artifact(content), path, null, default);
        Assert.Equal(content, await File.ReadAllBytesAsync(path));
        Assert.Equal(1, download.Requests);
    }

    [Fact]
    public async Task AVerifiedModelFileKeepsWorking()
    {
        _rule = 0;
        byte[] content = [1, 2, 3, 4];
        var download = new Download(content);
        using var client = new HttpClient(download);
        using var assets = new CohereLocalAssetManager(_root, client, downloadRefusal: Refusal);
        var path = Path.Join(_root, "model.bin");
        await File.WriteAllBytesAsync(path, content);
        await assets.EnsureArtifactAsync(Artifact(content), path, null, default);
        Assert.True(File.Exists(path + ".sha256"));
        Assert.Equal(0, download.Requests);
    }

    [Fact]
    public async Task AMissingModelNamesTheOrganizationEvenOnAFullDrive()
    {
        _rule = 0;
        var download = new Download([1]);
        using var client = new HttpClient(download);
        using var assets = new CohereLocalAssetManager(_root, client, availableBytes: _ => 0, downloadRefusal: Refusal);
        await AssertRefusedAsync(() => assets.EnsureModelAsync(Model, null, default));
        Assert.Empty(Snapshot());
        Assert.Equal(0, download.Requests);
    }

    // The rule can change while files are on their way: the download stops within its range and goes on later.
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(100_000)]
    public async Task ARunningDownloadStopsAndKeepsWhatHasArrived(int rangeSize)
    {
        var content = RandomNumberGenerator.GetBytes(400_000);
        var download = new Download(content);
        using var client = new HttpClient(download);
        using var assets = new CohereLocalAssetManager(_root, client, rangeSize, downloadRetryDelay: TimeSpan.Zero, downloadRefusal: Refusal);
        var path = Path.Join(_root, "model.bin");
        var stop = new TransferProgress(value => { if (value.BytesTransferred >= 100_000) _rule = 0; });
        await AssertRefusedAsync(() => assets.EnsureArtifactAsync(Artifact(content), path, stop, default));
        Assert.Equal(1, download.Requests);
        Assert.InRange(new FileInfo(path + ".download").Length, 100_000, 200_000);

        _rule = null;
        await assets.EnsureArtifactAsync(Artifact(content), path, null, default);
        Assert.Equal(content, await File.ReadAllBytesAsync(path));
    }

    [WindowsTheory]
    [InlineData(0L, "missing")]
    [InlineData(0L, "damaged")]
    [InlineData(DownloadRule.Invalid, "damaged")]
    [InlineData(0L, "intact")]
    [InlineData(null, "damaged")]
    public async Task ARuntimeIsVerifiedButNeitherRepairedNorReplaced(long? value, string state)
    {
        _rule = value;
        var download = new Download([]) { Status = HttpStatusCode.NotFound };
        using var client = new HttpClient(download);
        using var assets = new CohereLocalAssetManager(_root, client, maxDownloadAttempts: 1, downloadRefusal: Refusal,
            vcRuntimeDirectory: Path.Join(_root, "no-visual-c-files"));
        var package = CohereLocalAssetManager.GetRuntimePackage(CohereModelFamily.Transcribe2, CrispAsrBackend.Vulkan);
        var directory = assets.GetRuntimeDirectory(package);
        var staging = Path.Join(Path.GetDirectoryName(directory), $".{package.Id}.{Guid.NewGuid():N}.staging");
        Directory.CreateDirectory(staging);
        if (state != "missing")
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Join(directory, "crispasr.exe"), "runtime");
            await File.WriteAllTextAsync(Path.Join(directory, "ggml.dll"), "library");
            await CohereLocalAssetManager.WriteRuntimeFilesAsync(directory, default);
            await File.WriteAllTextAsync(Path.Join(directory, ".typewhisper-runtime.sha256"), package.Archive.Sha256);
        }
        if (state == "damaged") await File.WriteAllTextAsync(Path.Join(directory, "ggml.dll"), "damaged");
        var before = Snapshot();
        Task Ensure() => assets.EnsureRuntimeAsync(CohereModelFamily.Transcribe2, CrispAsrBackend.Vulkan, null, default);
        if (value is null)
        {
            // Allowed: the abandoned folder is cleaned up and the runtime requested, as before.
            await Assert.ThrowsAsync<IOException>(Ensure);
            Assert.Equal(1, download.Requests);
            Assert.False(Directory.Exists(staging));
            return;
        }
        if (state == "intact") await Ensure();
        else await AssertRefusedAsync(Ensure);
        Assert.Equal(before, Snapshot());
        Assert.Equal(0, download.Requests);
    }

    private async Task<(CohereTranscribePlugin Plugin, VocabularyHostServices Host)> PluginAsync(Device device, bool hostKnowsTheRule = true)
    {
        var host = new VocabularyHostServices(_root, secrets: new PortableMigration.Tests.FixtureSecrets(),
            modelDownloadRefusal: hostKnowsTheRule ? Refusal : null);
        host.SetSetting("acceleration", device.ToString());
        host.SetSetting("selectedModel", Model);
        var plugin = new CohereTranscribePlugin(_files, _server, resolveBackends: preference =>
            CohereTranscribePlugin.ResolveBackendCandidates(preference, cudaAvailable: true, vulkanAvailable: true));
        _files.Refusal = () => host.GetSetting<string>(PluginHostSettings.ModelDownloadRefusal);
        await plugin.ActivateAsync(host);
        return (plugin, host);
    }

    private static string DeviceText(CohereTranscribePlugin plugin) => plugin.TextSettings.Single(setting => setting.Id == "acceleration").Description!;

    // The chosen graphics card stays chosen. Without the refusal its runtime is downloaded as before.
    [WindowsTheory]
    [InlineData(Device.AmdVulkan, 0L)]
    [InlineData(Device.NvidiaCuda, 0L)]
    [InlineData(Device.AmdVulkan, DownloadRule.Invalid)]
    public async Task WithoutTheFilesForTheChosenGraphicsCardTheCpuIsUsedUntilDownloadsAreAllowed(Device device, long value)
    {
        _rule = value;
        _files.Models.Add(Model);
        _files.Runtimes.Add(CrispAsrBackend.Cpu);
        var (plugin, host) = await PluginAsync(device);
        using var disposePlugin = plugin;
        Assert.True(plugin.IsModelDownloaded(Model));
        Assert.True(plugin.IsConfigured);
        Assert.Equal("lokal", (await plugin.TranscribePcmAsync(new float[10], "de", false, default)).Text);
        Assert.Equal([CrispAsrBackend.Cpu], _server.Started);
        Assert.Equal(TranscriptionAccelerationBackend.Cpu, plugin.AccelerationStatus.ActiveBackend);
        Assert.Equal(device, plugin.AccelerationPreference);
        Assert.Equal(device.ToString(), host.GetSetting<string>("acceleration"));
        Assert.EndsWith("Runs on CPU, because the files for the chosen device are missing and are not downloaded. " + Refusal(), DeviceText(plugin));
        Assert.Empty(_files.Downloads);

        // The sidecar that ended starts again the same way.
        await _server.StopAsync();
        await plugin.TranscribePcmAsync(new float[10], "de", false, default);
        Assert.Equal([CrispAsrBackend.Cpu, CrispAsrBackend.Cpu], _server.Started);

        _rule = null;
        Assert.DoesNotContain("Runs on", DeviceText(plugin));
        await plugin.LoadModelAsync(Model, default);
        var chosen = device == Device.AmdVulkan ? CrispAsrBackend.Vulkan : CrispAsrBackend.Cuda;
        Assert.Equal([chosen], _files.Downloads);
        Assert.Equal(chosen, _server.Started[^1]);
    }

    // The other graphics card runtime comes first, but does not start here.
    [WindowsFact]
    public async Task TheDeviceThatReallyRunsIsNamed()
    {
        _rule = 0;
        _files.Models.Add(Model);
        _files.Runtimes.UnionWith([CrispAsrBackend.Cpu, CrispAsrBackend.Vulkan]);
        _server.Broken.Add(CrispAsrBackend.Vulkan);
        var (plugin, _) = await PluginAsync(Device.NvidiaCuda);
        using var disposePlugin = plugin;
        await plugin.LoadModelAsync(Model, default);
        Assert.Equal(CrispAsrBackend.Cpu, _server.ActiveBackend);
        Assert.Contains("Runs on CPU, because", DeviceText(plugin));
    }

    [WindowsTheory]
    [InlineData(Device.Cpu)]
    [InlineData(Device.AmdVulkan)]
    [InlineData(Device.Auto)]
    public async Task InstalledFilesOfTheChosenDeviceKeepWorking(Device device)
    {
        _rule = 0;
        _files.Models.Add(Model);
        _files.Runtimes.UnionWith([CrispAsrBackend.Cpu, CrispAsrBackend.Vulkan]);
        var (plugin, _) = await PluginAsync(device);
        using var disposePlugin = plugin;
        await plugin.LoadModelAsync(Model, default);
        Assert.Equal([device == Device.Cpu ? CrispAsrBackend.Cpu : CrispAsrBackend.Vulkan], _server.Started);
        Assert.DoesNotContain("Runs on", DeviceText(plugin));
        Assert.Empty(_files.Downloads);
    }

    // Whatever cannot be repaired or replaced without a download ends with the organization's reason.
    [WindowsTheory]
    [InlineData("no model", Device.Auto)]
    [InlineData("damaged model", Device.Auto)]
    [InlineData("no runtime", Device.Auto)]
    [InlineData("no runtime", Device.Cpu)]
    [InlineData("no runtime", Device.NvidiaCuda)]
    [InlineData("only a graphics card runtime", Device.Cpu)]
    [InlineData("damaged runtime", Device.Auto)]
    [InlineData("damaged runtime", Device.AmdVulkan)]
    [InlineData("runtime does not start", Device.Auto)]
    [InlineData("runtime does not start", Device.AmdVulkan)]
    public async Task WhatCannotBeLoadedWithoutADownloadNamesTheOrganization(string state, Device device)
    {
        _rule = 0;
        if (state != "no model") _files.Models.Add(Model);
        if (state == "damaged model") _files.Damaged = true;
        if (state is not ("no runtime" or "no model")) _files.Runtimes.Add(CrispAsrBackend.Vulkan);
        if (state == "damaged runtime") _files.DamagedRuntimes.Add(CrispAsrBackend.Vulkan);
        if (state == "runtime does not start") _server.Broken.Add(CrispAsrBackend.Vulkan);
        var (plugin, _) = await PluginAsync(device);
        using var disposePlugin = plugin;
        foreach (var use in new Func<Task>[] { () => plugin.LoadModelAsync(Model, default), () => plugin.TranscribePcmAsync(new float[10], "de", false, default) })
            await AssertRefusedAsync(use);
        Assert.False(_server.IsRunning);
        Assert.Empty(_files.Downloads);
        if (state is "no model" or "no runtime" or "only a graphics card runtime") Assert.False(plugin.IsModelDownloaded(Model));
        if (state == "no runtime") await AssertRefusedAsync(() => plugin.DownloadModelAsync(Model, null, default));
        if (state != "runtime does not start") return;
        // The real failure stays with the exception, and another runtime on this PC is used.
        var error = await Assert.ThrowsAsync<ModelDownloadRefusedException>(() => plugin.LoadModelAsync(Model, default));
        Assert.Equal("fixture start failure", error.InnerException?.Message);
        _files.Runtimes.Add(CrispAsrBackend.Cpu);
        await plugin.LoadModelAsync(Model, default);
        Assert.Equal(CrispAsrBackend.Cpu, _server.ActiveBackend);
        Assert.Contains("fixture start failure", plugin.AccelerationStatus.Detail);
    }

    // Nothing to download would have helped here, so the failure keeps its own message.
    [WindowsFact]
    public async Task AStartFailureThatNoDownloadCouldSolveIsNotBlamedOnTheOrganization()
    {
        _rule = 0;
        _files.Models.Add(Model);
        _files.Runtimes.Add(CrispAsrBackend.Cpu);
        _server.Broken.Add(CrispAsrBackend.Cpu);
        var (plugin, _) = await PluginAsync(Device.Cpu);
        using var disposePlugin = plugin;
        Assert.Equal("fixture start failure", (await Assert.ThrowsAsync<IOException>(() => plugin.LoadModelAsync(Model, default))).Message);
    }

    // With a host that does not know the rule, the plugin works as before.
    [WindowsFact]
    public async Task AnOlderHostDownloadsAsBefore()
    {
        _rule = 0;
        _files.Models.Add(Model);
        _files.Runtimes.Add(CrispAsrBackend.Cpu);
        var (plugin, _) = await PluginAsync(Device.AmdVulkan, hostKnowsTheRule: false);
        using var disposePlugin = plugin;
        Assert.False(plugin.IsModelDownloaded(Model));
        Assert.DoesNotContain("Runs on", DeviceText(plugin));
        await plugin.LoadModelAsync(Model, default);
        Assert.Equal([CrispAsrBackend.Vulkan], _files.Downloads);
        Assert.Equal([CrispAsrBackend.Vulkan], _server.Started);
        _files.Models.Clear();
        await plugin.UnloadModelAsync();
        Assert.Contains("Download the model first", (await Assert.ThrowsAsync<FileNotFoundException>(() => plugin.LoadModelAsync(Model, default))).Message);
    }

    // The name is compiled into the plugin: an older host has no such type to load.
    [Fact]
    public void ThePluginNeedsNoNewTypeFromTheHost()
    {
        using var file = File.OpenRead(typeof(CohereTranscribePlugin).Assembly.Location);
        using var image = new PEReader(file);
        var metadata = image.GetMetadataReader();
        Assert.DoesNotContain(nameof(PluginHostSettings), metadata.TypeReferences.Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Name)));
    }

    private sealed class TransferProgress(Action<ArtifactTransferProgress> report) : IProgress<ArtifactTransferProgress>
    {
        public void Report(ArtifactTransferProgress value) => report(value);
    }

    private sealed class Download(byte[] content) : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        internal HttpStatusCode? Status { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Status is { } status) return Task.FromResult(new HttpResponseMessage(status));
            if (request.Headers.Range?.Ranges.Single() is not { From: { } from, To: { } to })
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
            var part = new ByteArrayContent(content[(int)from..((int)to + 1)]);
            part.Headers.ContentRange = new ContentRangeHeaderValue(from, to, content.Length);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = part });
        }
    }

    /// <summary>The files on the disk. Like the real manager, it fetches what is missing or damaged unless that is refused.</summary>
    private sealed class Files : ICohereLocalAssetManager
    {
        internal HashSet<string> Models { get; } = [];
        internal HashSet<CrispAsrBackend> Runtimes { get; } = [];
        internal HashSet<CrispAsrBackend> DamagedRuntimes { get; } = [];
        internal List<CrispAsrBackend> Downloads { get; } = [];
        internal bool Damaged;
        internal Func<string?> Refusal = () => null;

        public void SetHuggingFaceToken(string? token) { }
        public long GetModelTransferSize(string modelId) => 100;
        public bool IsModelInstalled(string modelId) => Models.Contains(modelId);
        public bool IsRuntimeInstalled(CohereModelFamily family, CrispAsrBackend backend) => Runtimes.Contains(backend);
        public bool CanVerifyRuntimeCache(CohereModelFamily family, CrispAsrBackend backend) => Runtimes.Contains(backend);
        public long GetRuntimeTransferSize(CohereModelFamily family, CrispAsrBackend backend) => 20;
        public CohereModelPaths GetModelPaths(string modelId) => new("model.gguf", "vad.bin", "lid.gguf", "cache");
        public string GetRuntimeExecutablePath(CohereModelFamily family, CrispAsrBackend backend) => "crispasr.exe";
        public bool HasPartialDownloads => false;
        public Task DiscardPartialDownloadsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RemoveModelAsync(string modelId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task EnsureModelAsync(string modelId, IProgress<ArtifactTransferProgress>? progress, CancellationToken cancellationToken)
        {
            if ((!Models.Contains(modelId) || Damaged) && Refusal() is { } refusal) throw new ModelDownloadRefusedException(refusal);
            Models.Add(modelId);
            return Task.CompletedTask;
        }

        public Task EnsureRuntimeAsync(CohereModelFamily family, CrispAsrBackend backend, IProgress<ArtifactTransferProgress>? progress, CancellationToken cancellationToken)
        {
            if (Runtimes.Contains(backend) && !DamagedRuntimes.Contains(backend)) return Task.CompletedTask;
            if (Refusal() is { } refusal) throw new ModelDownloadRefusedException(refusal);
            Downloads.Add(backend);
            Runtimes.Add(backend);
            return Task.CompletedTask;
        }
    }

    private sealed class Server : ICrispAsrServer
    {
        internal List<CrispAsrBackend> Started { get; } = [];
        internal HashSet<CrispAsrBackend> Broken { get; } = [];
        public bool IsRunning => ActiveBackend is not null;
        public CrispAsrBackend? ActiveBackend { get; private set; }

        public Task StartAsync(CrispAsrServerConfiguration configuration, CancellationToken cancellationToken)
        {
            if (Broken.Contains(configuration.Backend)) throw new IOException("fixture start failure");
            Started.Add(configuration.Backend);
            ActiveBackend = configuration.Backend;
            return Task.CompletedTask;
        }
        public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, CancellationToken cancellationToken) =>
            Task.FromResult(new PluginTranscriptionResult("lokal", language, 1, null));
        public Task StopAsync() { ActiveBackend = null; return Task.CompletedTask; }
        public void Dispose() => ActiveBackend = null;
    }
}
