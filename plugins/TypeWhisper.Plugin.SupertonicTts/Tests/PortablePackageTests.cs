using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.Plugin.SupertonicTts;
namespace PortableMigration.Tests;

public sealed class PortablePackageTests
{
    [Fact]
    public async Task ActualHostServices_CanActivateAndReadAllSettingsWithoutWpf()
    {
        using var fixture = new PortableFixture();
        using ITypeWhisperPlugin plugin = new SupertonicTtsPlugin();
        await plugin.ActivateAsync(fixture.Host);
        try
        {
            Assert.DoesNotContain(plugin.GetType().Assembly.GetReferencedAssemblies(), a => a.Name is "PresentationFramework" or "PresentationCore" or "WindowsBase");
            if (plugin is IPluginTextSettings settings) Assert.All(settings.TextSettings, field => Assert.False(string.IsNullOrWhiteSpace(field.Id)));
            if (plugin is IPluginSettingsActions actions) Assert.All(actions.SettingsActions, action => Assert.False(string.IsNullOrWhiteSpace(action.Id)));
            Assert.False(fixture.Host.AllowLegacyDataMigration);
        }
        finally { await plugin.DeactivateAsync(); }
    }
    // Install, restart and uninstall through the host are covered by PluginSDK.Portable.Tests and the Webhook package test.
    [Fact]
    public async Task Package_LoadsInIsolationWithItsPackagedFiles()
    {
        using var fixture = new PortableFixture();
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var manifest = PortablePluginPackage.ReadManifest(project);
        var source = Path.Combine(project, "bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "portable-host", "Plugins", manifest.Id);
        Assert.True(File.Exists(Path.Combine(source, "THIRD-PARTY-NOTICES.md")));
        foreach (var license in new[] { "Supertonic-LICENSE.txt", "NAudio-LICENSE.txt", "ONNXRuntime-LICENSE.txt", "DotNet-LICENSE.txt" })
            Assert.Contains("Permission is hereby granted", File.ReadAllText(Path.Combine(source, "Licenses", license)));
        Assert.True(File.Exists(Path.Combine(source, "Licenses", "ONNXRuntime-ThirdPartyNotices.txt")));
        await Assert.ThrowsAsync<InvalidDataException>(() => PortablePluginPackage.LoadAsync(source, fixture.Host, new(1, 1, 3)));
        await using var package = await PortablePluginPackage.LoadAsync(source, fixture.Host, new(1, 3, 0));
        Assert.Equal(manifest.Id, package.Plugin.PluginId);
        Assert.Equal(manifest.Version, package.Plugin.PluginVersion);
        Assert.IsAssignableFrom<ILocalTtsModelManagement>(package.Plugin);
    }
}

internal sealed class PortableFixture : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(),"portable-SupertonicTts-"+Guid.NewGuid().ToString("N"));
    internal VocabularyHostServices Host { get; }
    internal FixtureSecrets Secrets { get; } = new();
    internal PortableFixture() { Directory.CreateDirectory(Root);Host=new(Path.Combine(Root,"data"),secrets:Secrets); }
    public void Dispose()
    {
        GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        try { Directory.Delete(Root,true); } catch(IOException) { } catch(UnauthorizedAccessException) { }
    }
}
internal sealed class FixtureSecrets : IPluginSecretStore
{
    internal Dictionary<string,string> Values { get; } = [];
    internal bool FailWrites { get; set; }
    public Task StoreAsync(string key,string value) { if(FailWrites)throw new IOException("Fixture storage failure.");Values[key]=value;return Task.CompletedTask; }
    public Task DeleteAsync(string key) { if(FailWrites)throw new IOException("Fixture storage failure.");Values.Remove(key);return Task.CompletedTask; }
    public Task<string?> LoadAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
}
