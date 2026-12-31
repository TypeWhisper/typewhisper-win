using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.PortableFixture;
using Xunit;

public sealed class PortablePluginStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "plugin-store-" + Guid.NewGuid().ToString("N"));
    private byte[] _download = [];
    private readonly HttpClient _http;
    private const string Id = "com.test.lifecycle";
    public PortablePluginStoreTests() { Directory.CreateDirectory(_root); _http = new(new Handler(() => _download)); }
    public void Dispose()
    {
        _http.Dispose();
        // Collectible load contexts release their mapped test DLLs after collection.
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    private PortablePluginStore Store(bool hooks = false) => new(Path.Combine(_root, "store"), new(1, 1, 0), _http,
        hooks ? _ => Host : null);
    private VocabularyHostServices Host => new(Path.Combine(_root, "data"));

    [Fact]
    public async Task EmptyHostInstallsOnDemandAndPreservesInstallationAcrossRestart()
    {
        var store = Store();
        await store.InitializeAsync();
        Assert.False(store.IsInstalled(Id));
        Assert.False(await store.InstallAsync(Entry()));
        var installed = store.Resolve(Id);
        var restarted = Store();
        await restarted.InitializeAsync();
        Assert.Equal(installed, restarted.Resolve(Id));
        Assert.Equal("1.0.0", restarted.InstalledVersion(Id));
    }

    [Fact]
    public async Task TheListOfInstalledPluginsIsOnTheDiskBeforeItReplacesTheEarlierOne()
    {
        var list = Path.Combine(_root, "store", "installed.json");
        var onDisk = new List<string>();
        FileReplacement.WrittenToDisk = path => { Assert.False(File.Exists(list)); onDisk.Add(path); };
        try { await Store().InitializeAsync(); }
        finally { FileReplacement.WrittenToDisk = null; }

        Assert.Equal([list + ".tmp"], onDisk);
        Assert.True(File.Exists(list));
    }

    [Fact]
    public async Task UpdateAllContinuesWithOtherPackagesAfterOneFailure()
    {
        const string otherId = "com.test.other";
        var store = Store(); await store.InitializeAsync();
        await store.InstallAsync(Entry());
        await store.InstallAsync(Entry(id: otherId));
        var first = Entry("1.1.0") with { Name = "First", Sha256 = new string('a', 64) };
        var second = Entry("1.1.0", id: otherId) with { Name = "Second" };
        var updates = new PortablePluginUpdates(store, new(_http), new(1, 1, 0), PortablePluginCatalog.Architecture);
        Assert.False(updates.Checked);
        // The fixture serves a package, not a catalog: a failed check reports no new catalog.
        Assert.False(await updates.RefreshAsync());
        Assert.True(updates.CheckFailed);
        updates.AcceptCatalog([first, second]);
        Assert.False(updates.CheckFailed);
        Assert.True(updates.Checked);
        Assert.Equal(2, updates.Available.Count);
        await updates.UpdateAsync();
        Assert.Equal(["First"], updates.Failed);
        Assert.False(store.PendingRestart(Id));
        Assert.True(store.PendingRestart(otherId));
        Assert.Equal(Id, Assert.Single(updates.Available).Id);
        Assert.Contains("1 updated", updates.Status);
        Assert.Contains("First", updates.Status);
        await updates.ShutdownAsync();
    }

    [Fact]
    public async Task UpdatePlanOnlyIncludesNewerCompatibleInstalledPackagesAndSkipsPendingUpdates()
    {
        var store = Store(); await store.InitializeAsync();
        await store.InstallAsync(Entry());
        var offered = Entry("1.1.0");
        var updates = new PortablePluginUpdates(store, new(_http), new(1, 1, 0), PortablePluginCatalog.Architecture);
        updates.AcceptCatalog([offered with { SupportedArchitectures = ["unavailable"] },
            offered with { Id = "com.test.not-installed" }]);
        Assert.Empty(updates.Available);
        updates.AcceptCatalog([offered with { Version = "1.0.0" }]);
        Assert.Empty(updates.Available);
        updates.AcceptCatalog([offered]);
        Assert.True(updates.HasUpdate(Id));
        await updates.UpdateAsync();
        Assert.True(updates.RestartRequired);
        Assert.Empty(updates.Available);
        Assert.Equal("1.0.0", store.InstalledVersion(Id));
        await updates.UpdateAsync();
        Assert.Empty(updates.Available);
        await updates.ShutdownAsync();
        var restarted = Store(); await restarted.InitializeAsync();
        Assert.Equal("1.1.0", restarted.InstalledVersion(Id));
    }

    [Fact]
    public async Task WithoutAutomaticChecksOnlyAClickLoadsTheCatalog()
    {
        var store = Store(); await store.InitializeAsync();
        await store.InstallAsync(Entry());
        var catalog = CatalogJson(Entry("1.1.0"));
        var requests = 0;
        using var http = new HttpClient(new Handler(() => { requests++; return catalog; }));
        var allowed = false;
        var updates = new PortablePluginUpdates(store, new(http), new(1, 1, 0), PortablePluginCatalog.Architecture, () => allowed);

        Assert.False(await updates.RefreshAutomaticallyAsync());
        Assert.Equal(0, requests);
        Assert.True(updates.AutomaticChecksOff);
        Assert.False(updates.Checked || updates.CheckFailed);

        // The user can load it, and then nothing installs without another click.
        Assert.True(await updates.RefreshAsync());
        Assert.Equal(1, requests);
        await updates.UpdateAutomaticallyAsync();
        Assert.False(updates.RestartRequired);
        Assert.True(updates.HasUpdate(Id));
        await updates.UpdateAsync();
        Assert.True(updates.RestartRequired);

        // Allowed again, the next scheduled check runs as before.
        allowed = true;
        Assert.True(await updates.RefreshAutomaticallyAsync());
        Assert.Equal(2, requests);
        await updates.ShutdownAsync();
    }

    [Fact]
    public async Task WithoutAutomaticChecksAWaitingUpdateAsksForItsRestartBeforeAnyCatalogIsLoaded()
    {
        var store = Store(); await store.InitializeAsync();
        await store.InstallAsync(Entry());
        await store.InstallAsync(Entry("1.1.0"));
        var updates = new PortablePluginUpdates(store, new(_http), new(1, 1, 0), PortablePluginCatalog.Architecture, () => false);
        Assert.False(await updates.RefreshAutomaticallyAsync());
        Assert.False(updates.Checked);
        Assert.Empty(updates.Entries);
        Assert.True(updates.RestartRequired);
        await updates.ShutdownAsync();
        var restarted = Store(); await restarted.InitializeAsync();
        Assert.Equal("1.1.0", restarted.InstalledVersion(Id));
    }

    [Fact]
    public async Task AutomaticUpdatesStopWhenThePolicyTurnsThemOff()
    {
        var store = Store(); await store.InitializeAsync();
        await store.InstallAsync(Entry());
        var allowed = true;
        var updates = new PortablePluginUpdates(store, new(_http), new(1, 1, 0), PortablePluginCatalog.Architecture, () => allowed);
        updates.AcceptCatalog([Entry("1.1.0")]);
        updates.Changed += () => { if (updates.Busy) allowed = false; };
        await updates.UpdateAutomaticallyAsync();
        Assert.False(updates.RestartRequired);
        Assert.True(updates.HasUpdate(Id));
        Assert.Equal("Automatic updates were turned off.", updates.Status);
        await updates.ShutdownAsync();
    }

    [Fact]
    public async Task WithoutPluginDownloadsTheCatalogIsNeverLoadedAndAWaitingUpdateStaysUnused()
    {
        var refuses = false;
        ManagedProviderPolicy Policy() => new(null, null, null, null, null, refuses ? false : null, null, new HashSet<string>());
        var store = new PortablePluginStore(Path.Combine(_root, "store"), new(1, 1, 0), _http, policy: Policy);
        await store.InitializeAsync();
        await store.InstallAsync(Entry());
        await store.InstallAsync(Entry("1.1.0"));
        var requests = 0;
        using var http = new HttpClient(new Handler(() => { requests++; return []; }));
        var catalog = new PortablePluginCatalog(http, refusal: () => Policy().PluginDownloadRefusal());
        var updates = new PortablePluginUpdates(store, catalog, new(1, 1, 0), PortablePluginCatalog.Architecture);
        Assert.True(updates.RestartRequired);

        refuses = true;
        Assert.False(await updates.RefreshAsync());
        Assert.False(await updates.RefreshAutomaticallyAsync());
        await Assert.ThrowsAsync<ManagedPolicyDeniedException>(() => catalog.FetchAsync());
        Assert.Equal(0, requests);
        Assert.False(updates.CheckFailed);
        Assert.Contains("Plugin downloads are turned off", updates.Refusal);
        // An organization can hold back an update that is downloaded already: no restart is offered, and none applies it.
        Assert.False(updates.RestartRequired);
        await updates.ShutdownAsync();
        async Task<PortablePluginStore> Restart()
        {
            var restarted = new PortablePluginStore(Path.Combine(_root, "store"), new(1, 1, 0), _http, policy: Policy);
            await restarted.InitializeAsync();
            return restarted;
        }
        var held = await Restart();
        Assert.Equal("1.0.0", held.InstalledVersion(Id));
        Assert.False(held.AnyPendingRestart);

        // Allowed again, it is offered at once and applies at the next start.
        refuses = false;
        Assert.True(held.AnyPendingRestart);
        Assert.Equal("1.1.0", (await Restart()).InstalledVersion(Id));
    }

    private static byte[] CatalogJson(params PortableCatalogEntry[] entries) => JsonSerializer.SerializeToUtf8Bytes(new { plugins = entries },
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    [Fact]
    public async Task FailedUpdateRemainsRetryableAndPreservesInstalledVersion()
    {
        var store = Store(); await store.InitializeAsync();
        await store.InstallAsync(Entry());
        var offered = Entry("1.1.0");
        var updates = new PortablePluginUpdates(store, new(_http), new(1, 1, 0), PortablePluginCatalog.Architecture);
        updates.AcceptCatalog([offered with { Sha256 = new string('a', 64) }]);
        await updates.UpdateAsync();
        Assert.Contains("Could not update", updates.Status);
        Assert.True(updates.HasUpdate(Id));
        Assert.False(updates.RestartRequired);
        Assert.Equal("1.0.0", store.InstalledVersion(Id));
        updates.AcceptCatalog([offered]);
        await updates.UpdateAsync(Id);
        Assert.Empty(updates.Failed);
        Assert.True(updates.RestartRequired);
        await updates.ShutdownAsync();
    }
    private string Package(string version = "1.0.0", string id = Id)
    {
        var folder = Path.Combine(_root, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        File.Copy(typeof(LifecycleProbePlugin).Assembly.Location, Path.Combine(folder, "plugin.dll"));
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(new PluginManifest
        { Id = id, Name = "Fixture", Version = version, AssemblyName = "plugin.dll", PluginClass = typeof(LifecycleProbePlugin).FullName! }));
        return folder;
    }
    private PortableCatalogEntry Entry(string version = "1.0.0", string? unsafePath = null, string id = Id)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            foreach (var file in Directory.GetFiles(Package(version, id))) zip.CreateEntryFromFile(file, Path.GetFileName(file));
            if (unsafePath is not null) { using var output = new StreamWriter(zip.CreateEntry(unsafePath).Open()); output.Write("unsafe"); }
        }
        _download = stream.ToArray();
        return new() { Id = id, Name = "Fixture", Version = version, DownloadUrl = "https://github.com/TypeWhisper/typewhisper-win/releases/download/plugin-fixture-v1.0.0/fixture.zip", Sha256 = Convert.ToHexString(SHA256.HashData(_download)), Size = _download.Length, SupportedArchitectures = [PortablePluginCatalog.Architecture] };
    }

    [Fact]
    public async Task InstallRestartUninstallAndReinstallPreserveUserData()
    {
        var store = Store(); await store.InitializeAsync();
        Assert.False(await store.InstallAsync(Entry()));
        Host.SetSetting("preference", "keep me");
        var path = store.Resolve(Id);
        var restarted = Store(); await restarted.InitializeAsync();
        Assert.Equal(path, restarted.Resolve(Id));
        await restarted.UninstallAsync(Id);
        Assert.Empty(restarted.Inventory());
        Assert.Throws<InvalidOperationException>(() => restarted.Resolve(Id));
        var again = Store(); await again.InitializeAsync();
        Assert.False(Directory.Exists(path));
        Assert.Equal("keep me", Host.GetSetting<string>("preference"));
        await again.InstallAsync(Entry()); Assert.True(again.IsInstalled(Id));
    }

    [Fact]
    public async Task RevisionChangesWithTheInstallationIndexOnly()
    {
        var store = Store();
        var empty = store.Revision;
        await store.InitializeAsync();
        var initialized = store.Revision;
        Assert.NotEqual(empty, initialized);
        await store.InstallAsync(Entry());
        var installed = store.Revision;
        Assert.NotEqual(initialized, installed);
        // Reading the inventory or a refused installation leaves the index as it is.
        Assert.Single(store.Inventory());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InstallAsync(Entry()));
        Assert.Equal(installed, store.Revision);
        await store.UninstallAsync(Id);
        Assert.NotEqual(installed, store.Revision);
    }

    [Fact]
    public async Task BootstrapRunsOnceAndDoesNotResurrectRemovedPlugins()
    {
        var bundled = Path.Combine(_root, "bundled"); Directory.CreateDirectory(bundled);
        Directory.Move(Package(), Path.Combine(bundled, Id));
        var store = Store(); await store.InitializeAsync(bundled);
        Assert.True(store.IsInstalled(Id));
        await store.UninstallAsync(Id);
        var restarted = Store(); await restarted.InitializeAsync(bundled);
        Assert.Empty(restarted.Inventory());
    }

    private string BootstrapBundles(bool corruptFuture = false)
    {
        var bundled = Path.Combine(_root, "bundled"); Directory.CreateDirectory(bundled);
        Directory.Move(Package(), Path.Combine(bundled, Id));
        var future = Path.Combine(bundled, "com.test.future"); Directory.CreateDirectory(future);
        if (corruptFuture) File.WriteAllText(Path.Combine(future, "manifest.json"), "broken");
        else
        {
            File.Copy(typeof(LifecycleProbePlugin).Assembly.Location, Path.Combine(future, "plugin.dll"));
            File.WriteAllText(Path.Combine(future, "manifest.json"), JsonSerializer.Serialize(new PluginManifest
                { Id = "com.test.future", Name = "Future", Version = "1.0.0", AssemblyName = "plugin.dll", PluginClass = typeof(LifecycleProbePlugin).FullName! }));
        }
        return bundled;
    }

    [Fact]
    public async Task DefaultBootstrapStillImportsEveryValidBundle()
    {
        var store = Store(); await store.InitializeAsync(BootstrapBundles());
        Assert.Equal(new[] { Id, "com.test.future" }.Order(), store.Inventory().Select(item => item.Manifest!.Id).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedBootstrapIgnoresFutureOrMalformedUnselectedPackages(bool corruptFuture)
    {
        var store = Store();
        await store.InitializeAsync(BootstrapBundles(corruptFuture), bootstrapPluginIds: [Id, "com.test.unknown"]);
        Assert.Equal(Id, Assert.Single(store.Inventory()).Manifest!.Id);
        Assert.Single(Directory.GetDirectories(Path.Combine(store.Root, "packages")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingIndexNeverReceivesNewBootstrapSelections(bool initiallyEmpty)
    {
        var bundles = BootstrapBundles();
        var store = Store(); await store.InitializeAsync(bundles, bootstrapPluginIds: initiallyEmpty ? [] : [Id]);
        var before = File.ReadAllText(Path.Combine(store.Root, "installed.json"));
        var restarted = Store();
        await restarted.InitializeAsync(bundles, bootstrapPluginIds: [Id, "com.test.future"]);
        Assert.Equal(initiallyEmpty ? 0 : 1, restarted.Inventory().Count);
        Assert.Equal(before, File.ReadAllText(Path.Combine(store.Root, "installed.json")));
    }

    [Fact]
    public async Task SelectedMalformedBundleStillFailsWithoutCommittingAnIndex()
    {
        var store = Store();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync(BootstrapBundles(true), bootstrapPluginIds: ["com.test.future"]));
        Assert.False(File.Exists(Path.Combine(store.Root, "installed.json")));
    }

    [Theory, InlineData("{"), InlineData("null")]
    public async Task DamagedIndexNamesWhyNothingCanBeInstalledUntilItLoads(string content)
    {
        var store = Store();
        Directory.CreateDirectory(store.Root);
        var index = Path.Join(store.Root, "installed.json");
        File.WriteAllText(index, content);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync());
        Assert.False(store.Initialized);
        Assert.Equal("The installed plugin index store/installed.json is damaged.", store.InitializationError);
        Assert.Equal(content, File.ReadAllText(index));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InstallAsync(Entry()));

        File.Delete(index);
        await store.InitializeAsync();
        Assert.True(store.Initialized);
        Assert.Null(store.InitializationError);
        Assert.False(await store.InstallAsync(Entry()));
    }

    [Fact]
    public async Task UpdatePreservesRunningVersionUntilRestart()
    {
        var store = Store(); await store.InitializeAsync(); await store.InstallAsync(Entry());
        var previous = store.Resolve(Id);
        Assert.True(await store.InstallAsync(Entry("1.1.0")));
        Assert.Equal(previous, store.Resolve(Id)); Assert.True(store.PendingRestart(Id));
        var restarted = Store(); await restarted.InitializeAsync();
        Assert.Equal("1.1.0", restarted.InstalledVersion(Id));
        Assert.False(restarted.PendingRestart(Id)); Assert.NotEqual(previous, restarted.Resolve(Id));
    }

    [Fact]
    public async Task RemovingPendingUpdateDoesNotBringItBackOnRestart()
    {
        var store = Store(); await store.InitializeAsync(); await store.InstallAsync(Entry());
        await store.InstallAsync(Entry("1.1.0")); await store.UninstallAsync(Id);
        var restarted = Store(); await restarted.InitializeAsync(); Assert.Empty(restarted.Inventory());
    }

    [Fact]
    public async Task BadChecksumLeavesInstalledVersionIntact()
    {
        var store = Store(); await store.InitializeAsync(); await store.InstallAsync(Entry());
        var entry = Entry("1.1.0") with { Sha256 = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(entry));
        Assert.Equal("1.0.0", store.InstalledVersion(Id)); Assert.False(store.PendingRestart(Id));
    }

    [Fact]
    public async Task DamagedPendingUpdateKeepsPreviousVersionAndPersistentFeedback()
    {
        var store = Store(); await store.InitializeAsync(); await store.InstallAsync(Entry());
        var previous = store.Resolve(Id);
        await store.InstallAsync(Entry("1.1.0"));
        var pending = Directory.GetDirectories(Path.Combine(store.Root, "packages")).Single(path => path != previous);
        File.WriteAllText(Path.Combine(pending, "manifest.json"), "broken update");
        var restarted = Store(); await restarted.InitializeAsync();
        Assert.Equal(previous, restarted.Resolve(Id));
        Assert.Equal("1.0.0", restarted.InstalledVersion(Id));
        Assert.False(restarted.PendingRestart(Id));
        Assert.Contains("previous version", restarted.UpdateWarning(Id));
        var again = Store(); await again.InitializeAsync();
        Assert.Equal(restarted.UpdateWarning(Id), again.UpdateWarning(Id));
        await again.InstallAsync(Entry("1.1.0"));
        Assert.Null(again.UpdateWarning(Id));
        var recovered = Store(); await recovered.InitializeAsync();
        Assert.Equal("1.1.0", recovered.InstalledVersion(Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManifestOwnsRequiredBundledDependencies(bool includeDependency)
    {
        var bundled = Path.Combine(_root, "bundled");
        var parent = Path.Combine(bundled, Id);
        Directory.CreateDirectory(bundled);
        Directory.Move(Package(), parent);
        var manifest = PortablePluginPackage.ReadManifest(parent) with { BundledDependencies = ["com.test.dependency"] };
        File.WriteAllText(Path.Combine(parent, "manifest.json"), JsonSerializer.Serialize(manifest));
        if (includeDependency)
        {
            var dependency = Path.Combine(parent, "Dependencies", "com.test.dependency");
            Directory.CreateDirectory(Path.GetDirectoryName(dependency)!);
            Directory.Move(Package(), dependency);
            var dependencyManifest = PortablePluginPackage.ReadManifest(dependency) with { Id = "com.test.dependency", IsInternalDependency = true };
            File.WriteAllText(Path.Combine(dependency, "manifest.json"), JsonSerializer.Serialize(dependencyManifest));
        }
        var store = Store();
        if (!includeDependency)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync(bundled));
            Assert.False(store.Initialized);
            Assert.False(store.IsInstalled(Id));
            return;
        }
        await store.InitializeAsync(bundled);
        Assert.Single(store.Inventory());
        Assert.True(File.Exists(Path.Combine(store.Resolve(Id), "Dependencies", "com.test.dependency", "manifest.json")));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("com.test.lifecycle")]
    public async Task InvalidDependencyDeclarationsNeverCommitAnInstallation(string dependency)
    {
        var bundled = Path.Combine(_root, "bundled"); Directory.CreateDirectory(bundled);
        var parent = Path.Combine(bundled, Id); Directory.Move(Package(), parent);
        var manifest = PortablePluginPackage.ReadManifest(parent) with { BundledDependencies = [dependency] };
        File.WriteAllText(Path.Combine(parent, "manifest.json"), JsonSerializer.Serialize(manifest));
        var store = Store();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync(bundled));
        Assert.False(store.Initialized);
    }

    [Fact]
    public async Task InternalDependenciesAreNotIndependentBootstrapIntegrations()
    {
        var bundled = Path.Combine(_root, "bundled"); Directory.CreateDirectory(bundled);
        var parent = Path.Combine(bundled, Id); Directory.Move(Package(), parent);
        var manifest = PortablePluginPackage.ReadManifest(parent) with { IsInternalDependency = true };
        File.WriteAllText(Path.Combine(parent, "manifest.json"), JsonSerializer.Serialize(manifest));
        var store = Store(); await store.InitializeAsync(bundled);
        Assert.Empty(store.Inventory());
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("C:\\escape.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("file.dll:stream")]
    public async Task ArchiveTraversalNeverRegistersPlugin(string path)
    {
        var store = Store(); await store.InitializeAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(Entry(unsafePath: path)));
        Assert.Empty(store.Inventory()); Assert.False(File.Exists(Path.Combine(_root, "escape.txt")));
    }

    [Fact]
    public async Task WrongIdentityAndArchitectureAreRejected()
    {
        var store = Store(); await store.InitializeAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(Entry() with { Id = "com.test.other" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(Entry() with { SupportedArchitectures = ["unavailable"] }));
        Assert.Empty(store.Inventory());
    }

    [Fact]
    public async Task CancelledInstallDoesNotChangeInventory()
    {
        var store = Store(); await store.InitializeAsync(); using var ct = new CancellationTokenSource(); ct.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.InstallAsync(Entry(), ct: ct.Token));
        Assert.Empty(store.Inventory());
    }

    [Fact]
    public async Task LifecycleHooksDoNotActivateAndUnloadPrecedesUninstall()
    {
        var reports = new List<PluginInstallationProgress>();
        var progress = new ImmediateProgress(reports.Add);
        var store = Store(hooks: true); await store.InitializeAsync(); await store.InstallAsync(Entry(), progress);
        Assert.Equal(["Downloading Fixture…", "Verifying package…", "Extracting package…", "Preparing Fixture…", "Preparing fixture resources"],
            reports.Select(item => item.Message).Distinct());
        Assert.Contains(reports, item => item.Message == "Preparing fixture resources" && item.Fraction == 0.5);
        Assert.True(Host.GetSetting<bool>("installed")); Assert.False(Host.GetSetting<bool>("active"));
        await using (var runtime = await PortablePluginPackage.LoadAsync(store.Resolve(Id), Host, new(1, 1, 0)))
            Assert.True(Host.GetSetting<bool>("active"));
        Assert.True(Host.GetSetting<bool>("unloaded"));
        await store.UninstallAsync(Id, progress); Assert.True(Host.GetSetting<bool>("removed"));
        Assert.Contains(reports, item => item.Message == "Releasing fixture registrations" && item.Fraction is null);
    }

    [Fact]
    public async Task FailedLifecycleHooksKeepInventoryConsistent()
    {
        var store = Store(hooks: true); await store.InitializeAsync(); Host.SetSetting("fail-install", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InstallAsync(Entry())); Assert.Empty(store.Inventory());
        Host.SetSetting("fail-install", false); await store.InstallAsync(Entry()); Host.SetSetting("fail-uninstall", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UninstallAsync(Id)); Assert.True(store.IsInstalled(Id));
    }

    [Fact]
    public async Task CatalogUsesOnlyV3AndRejectsDuplicateIds()
    {
        var entry = Entry(); _download = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { plugins = new[] { entry } }));
        var catalog = new PortablePluginCatalog(_http);
        Assert.Equal("https://typewhisper.github.io/typewhisper-win/plugins-v3.json", catalog.Feed.AbsoluteUri);
        Assert.Single(await catalog.FetchAsync());
        _download = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { entry, entry }));
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.FetchAsync());
    }

    private PortableCatalogEntry PremiumEntry(string version = "1.0.0") => Entry(version) with
    {
        RequiresPremium = true,
        DownloadUrl = $"{PortableCatalogEntry.PremiumDownloadPrefix}{Id}/{version}/{Id}-{version}-win-x64.zip"
    };

    private static HttpRequestMessage LicenseRequest(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("X-TypeWhisper-License-Key", "test-license");
        return request;
    }

    [Fact]
    public async Task APremiumPluginDownloadsOnlyWithAccessAndOnlyThroughThePremiumClient()
    {
        var store = Store(); await store.InitializeAsync();
        var requests = new List<HttpRequestMessage>();
        var access = false;
        using var premiumHttp = new HttpClient(new PremiumHandler(requests, () => _download));
        store.PremiumDownloads = new(() => access, LicenseRequest, premiumHttp);
        var entry = PremiumEntry();

        var refused = await Assert.ThrowsAsync<PremiumPluginDownloadException>(() => store.InstallAsync(entry));
        Assert.Null(refused.StatusCode);
        Assert.Empty(requests);
        Assert.False(store.IsInstalled(Id));

        access = true;
        Assert.False(await store.InstallAsync(entry));
        Assert.True(store.IsInstalled(Id));
        var request = Assert.Single(requests);
        Assert.Equal(entry.DownloadUrl, request.RequestUri!.AbsoluteUri);
        Assert.Equal("test-license", Assert.Single(request.Headers.GetValues("X-TypeWhisper-License-Key")));
    }

    [Fact]
    public async Task APremiumPluginIsNotInstallableWithoutADownloadSetup()
    {
        var store = Store(); await store.InitializeAsync();
        Assert.False(store.CanDownloadPremium);
        await Assert.ThrowsAsync<PremiumPluginDownloadException>(() => store.InstallAsync(PremiumEntry()));
        Assert.False(store.IsInstalled(Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task TheAccountServerRefusingAPremiumDownloadInstallsNothing(HttpStatusCode status, bool sessionEnded)
    {
        var store = Store(); await store.InitializeAsync();
        using var premiumHttp = new HttpClient(new PremiumHandler([], () => _download, status));
        store.PremiumDownloads = new(() => true, LicenseRequest, premiumHttp);
        var refused = await Assert.ThrowsAsync<PremiumPluginDownloadException>(() => store.InstallAsync(PremiumEntry()));
        Assert.Equal((int)status, refused.StatusCode);
        Assert.Equal(sessionEnded, refused.SessionEnded);
        Assert.False(store.IsInstalled(Id));
    }

    [Fact]
    public async Task APremiumDownloadThatRedirectsIsRejected()
    {
        var store = Store(); await store.InitializeAsync();
        using var premiumHttp = new HttpClient(new PremiumHandler([], () => _download, HttpStatusCode.Found));
        store.PremiumDownloads = new(() => true, LicenseRequest, premiumHttp);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(PremiumEntry()));
        Assert.False(store.IsInstalled(Id));
    }

    [Fact]
    public async Task APremiumDownloadIsCheckedAgainstTheCatalogChecksum()
    {
        var store = Store(); await store.InitializeAsync();
        using var premiumHttp = new HttpClient(new PremiumHandler([], () => _download));
        store.PremiumDownloads = new(() => true, LicenseRequest, premiumHttp);
        var entry = PremiumEntry() with { Sha256 = new string('a', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(entry));
        Assert.False(store.IsInstalled(Id));
    }

    [Fact]
    public async Task UpdatesOnlyPremiumCanDownloadWaitForAccess()
    {
        var store = Store(); await store.InitializeAsync();
        var access = true;
        using var premiumHttp = new HttpClient(new PremiumHandler([], () => _download));
        store.PremiumDownloads = new(() => access, LicenseRequest, premiumHttp);
        await store.InstallAsync(PremiumEntry());
        var updates = new PortablePluginUpdates(store, new(_http), new(1, 1, 0), PortablePluginCatalog.Architecture);
        updates.AcceptCatalog([PremiumEntry("1.1.0")]);
        Assert.True(updates.HasUpdate(Id));
        access = false;
        Assert.False(updates.HasUpdate(Id));
        Assert.Empty(updates.Available);
    }

    // A server that goes silent used to end like a cancellation by the user, so the app showed no reason.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AServerThatGoesSilentEndsTheDownloadWithAReason(bool premium, bool answers)
    {
        var entry = premium ? PremiumEntry() : Entry();
        using var http = new HttpClient(new SilentHandler(answers ? _download[..(_download.Length / 2)] : null));
        var store = new PortablePluginStore(Path.Combine(_root, "store"), new(1, 1, 0), http) { SilenceLimit = TimeSpan.FromMilliseconds(200) };
        store.PremiumDownloads = new(() => true, LicenseRequest, http);
        await store.InitializeAsync();
        await Assert.ThrowsAsync<DownloadStalledException>(() => store.InstallAsync(entry));
        Assert.False(store.IsInstalled(Id));
        Assert.Empty(Directory.GetFiles(store.Root, "*.zip"));
        // The next try starts anew.
        var again = Store(); await again.InitializeAsync();
        Assert.False(await again.InstallAsync(Entry()));
    }

    [Fact]
    public async Task ASlowDownloadThatKeepsSendingOutlastsTheLimit()
    {
        var entry = Entry();
        using var http = new HttpClient(new SilentHandler(_download, TimeSpan.FromMilliseconds(300)));
        var limit = TimeSpan.FromSeconds(2);
        var store = new PortablePluginStore(Path.Combine(_root, "store"), new(1, 1, 0), http) { SilenceLimit = limit };
        await store.InitializeAsync();
        var started = System.Diagnostics.Stopwatch.StartNew();
        await store.InstallAsync(entry);
        Assert.True(started.Elapsed > limit);
        Assert.True(store.IsInstalled(Id));
    }

    [Fact]
    public async Task CancelingDuringTheSilenceIsStillACancellation()
    {
        var entry = Entry();
        using var http = new HttpClient(new SilentHandler(_download[..10]));
        var store = new PortablePluginStore(Path.Combine(_root, "store"), new(1, 1, 0), http);
        await store.InitializeAsync();
        using var cancel = new CancellationTokenSource();
        var progress = new ImmediateProgress(value => { if (value.Fraction > 0) cancel.CancelAfter(50); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.InstallAsync(entry, progress, cancel.Token));
        Assert.False(store.IsInstalled(Id));
    }

    // The app can be closed or crash during a download, which then leaves its file behind.
    [Fact]
    public async Task TheStartRemovesOnlyDownloadsThatWereInterrupted()
    {
        var entry = Entry();
        using var http = new HttpClient(new SilentHandler(_download[..10]));
        var closed = new PortablePluginStore(Path.Combine(_root, "closed"), new(1, 1, 0), http);
        await closed.InitializeAsync();
        using var cancel = new CancellationTokenSource();
        string? name = null;
        var progress = new ImmediateProgress(value =>
        {
            if (value.Fraction is not > 0) return;
            name = Path.GetFileName(Assert.Single(Directory.GetFiles(closed.Root, "*.zip")));
            cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => closed.InstallAsync(entry, progress, cancel.Token));

        var store = Store();
        string Put(string file) { var path = Path.Combine(store.Root, file); Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "part"); return path; }
        var hex = Guid.NewGuid().ToString("N");
        string[] interrupted = [Put(name!), Put(hex + ".zip")];
        string[] others = [Put("my-backup.zip"), Put(Guid.NewGuid() + ".zip"), Put(hex + ".zip.bak"), Put(hex + "0.zip"), Put("z" + hex[1..] + ".zip"), Put(Path.Combine("mine", hex + ".zip"))];
        await store.InitializeAsync();
        Assert.All(interrupted, path => Assert.False(File.Exists(path)));
        Assert.All(others, path => Assert.True(File.Exists(path)));
        Assert.False(await store.InstallAsync(Entry()));
        Assert.True(store.IsInstalled(Id));
    }

    [Fact]
    public async Task AnInterruptedDownloadThatIsInUseDoesNotStopTheStart()
    {
        var store = Store(); Directory.CreateDirectory(store.Root);
        var path = Path.Combine(store.Root, Guid.NewGuid().ToString("N") + ".zip");
        using (File.Create(path)) await store.InitializeAsync();
        Assert.True(store.Initialized);
        // Only Windows keeps a file that is in use.
        Assert.Equal(OperatingSystem.IsWindows(), File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACatalogServerThatGoesSilentEndsTheWait(bool answers)
    {
        using var http = new HttpClient(new SilentHandler(answers ? "{"u8.ToArray() : null));
        var catalog = new PortablePluginCatalog(http) { SilenceLimit = TimeSpan.FromMilliseconds(200) };
        await Assert.ThrowsAsync<DownloadStalledException>(() => catalog.FetchAsync());
    }

    /// <summary>Sends the bytes and then nothing more, or never answers. With a pause it sends a tenth at a time and then ends.</summary>
    private sealed class SilentHandler(byte[]? bytes, TimeSpan? pause = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (bytes is null) await Task.Delay(Timeout.Infinite, ct);
            return new(HttpStatusCode.OK) { RequestMessage = request, Content = new StreamContent(new SilentStream(bytes!, pause)) };
        }

        private sealed class SilentStream(byte[] bytes, TimeSpan? pause) : MemoryStream(bytes)
        {
            public override bool CanSeek => false;
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (pause is { } wait)
                {
                    await Task.Delay(wait, ct);
                    return await base.ReadAsync(buffer[..Math.Min(buffer.Length, (int)Length / 10 + 1)], ct);
                }
                if (Position == Length) await Task.Delay(Timeout.Infinite, ct);
                return await base.ReadAsync(buffer, ct);
            }
            public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken ct)
            {
                await destination.WriteAsync(ToArray(), ct);
                await Task.Delay(Timeout.Infinite, ct);
            }
        }
    }

    private sealed class PremiumHandler(List<HttpRequestMessage> requests, Func<byte[]> bytes, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            requests.Add(request);
            var response = new HttpResponseMessage(status) { RequestMessage = request, Content = new ByteArrayContent(bytes()) };
            if (status == HttpStatusCode.Found) response.Headers.Location = new Uri("https://example.com/elsewhere.zip");
            return Task.FromResult(response);
        }
    }

    private sealed class ImmediateProgress(Action<PluginInstallationProgress> report) : IProgress<PluginInstallationProgress>
    {
        public void Report(PluginInstallationProgress value) => report(value);
    }

    private sealed class Handler(Func<byte[]> bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(bytes()) });
    }
}
