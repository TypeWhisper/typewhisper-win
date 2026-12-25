using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.Plugin.GraniteSpeech;
namespace PortableMigration.Tests;

public sealed class PortablePackageTests
{
    [Fact]
    public async Task ActualHostServices_CanActivateAndReadAllSettingsWithoutWpf()
    {
        using var fixture = new PortableFixture();
        using ITypeWhisperPlugin plugin = new GraniteSpeechPlugin();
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

    // PyTorch fails to import on a PC without the Visual C++ runtime. Release builds on Windows ship it.
    [Fact]
    public void ReleasePackageBringsTheVisualCppRuntimeForPyTorch()
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var runtimes = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..", "bin", configuration, "portable-host", "Plugins",
            "com.typewhisper.granite-speech", "runtimes", "win-x64"));
        string[] expected = configuration == "Release" && OperatingSystem.IsWindows()
            ? ["msvcp140.dll", "msvcp140_atomic_wait.dll", "vcruntime140.dll", "vcruntime140_1.dll"] : [];
        string[] shipped = Directory.Exists(runtimes)
            ? Directory.GetFiles(runtimes).Select(file => Path.GetFileName(file).ToLowerInvariant()).ToArray() : [];
        Assert.Equal(expected, shipped.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SetupPutsTheRuntimeBesidePython()
    {
        using var fixture = new PortableFixture();
        var runtime = Directory.CreateDirectory(Path.Join(fixture.Root, "runtime")).FullName;
        var python = Directory.CreateDirectory(Path.Join(fixture.Root, "python")).FullName;
        File.WriteAllText(Path.Join(runtime, "msvcp140.dll"), "new");
        File.WriteAllText(Path.Join(runtime, "vcruntime140.dll"), "new");
        File.WriteAllText(Path.Join(python, "vcruntime140.dll"), "from Python");
        File.WriteAllText(Path.Join(python, "python.exe"), "python");

        GraniteSpeechPlugin.AddVisualCppRuntime(runtime, python);

        Assert.Equal("new", File.ReadAllText(Path.Join(python, "msvcp140.dll")));
        // Both parts come from the same runtime.
        Assert.Equal("new", File.ReadAllText(Path.Join(python, "vcruntime140.dll")));
        Assert.Equal("python", File.ReadAllText(Path.Join(python, "python.exe")));
        // A build without the files, for example on macOS, leaves Python as it is.
        GraniteSpeechPlugin.AddVisualCppRuntime(Path.Join(fixture.Root, "missing"), python);
    }
}

internal sealed class PortableFixture : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(),"portable-GraniteSpeech-"+Guid.NewGuid().ToString("N"));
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
