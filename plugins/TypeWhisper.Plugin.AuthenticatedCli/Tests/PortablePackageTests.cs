using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.Plugin.AuthenticatedCli;
using TypeWhisper.PluginSystem.Tests;
namespace PortableMigration.Tests;

public sealed class PortablePackageTests
{
    [LiveClaudeFact]
    public async Task LiveClaudePackage_ReturnsStructuredWorkflowResult()
    {
        using var fixture = new PortableFixture();
        var executable = Environment.GetEnvironmentVariable("TYPEWHISPER_LIVE_CLAUDE_PATH");
        if (!string.IsNullOrWhiteSpace(executable))
            fixture.Host.SetSetting("selectedExecutable.claude", executable);
        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var manifest = PortablePluginPackage.ReadManifest(project);
        var source = Path.Combine(project, "bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name,
            "portable-host", "Plugins", manifest.Id);
        await using var package = await PortablePluginPackage.LoadAsync(source, fixture.Host, new(1, 3, 0));
        Assert.Equal(manifest.Version, package.Plugin.PluginVersion);
        var providers = Assert.IsAssignableFrom<IAdditionalLlmProvidersProvider>(package.Plugin);
        var claude = providers.AdditionalLlmProviders.Single(provider =>
            ((ILlmProviderSelectionIdentity)provider).LlmSelectionId == "authenticated-cli-claude");

        var result = await claude.ProcessAsync(
            "Correct the German spelling, capitalization and punctuation. Return only the corrected text.",
            "das ist ein test ob es funktioniert",
            "opus",
            CancellationToken.None);

        Assert.Equal("Das ist ein Test, ob es funktioniert.", result);
    }

    [Fact]
    public async Task ActualHostServices_CanActivateAndReadAllSettingsWithoutWpf()
    {
        using var fixture = new PortableFixture();
        using ITypeWhisperPlugin plugin = new AuthenticatedCliPlugin();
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
}

internal sealed class PortableFixture : IDisposable
{
    internal string Root { get; } = Path.Combine(Path.GetTempPath(),"portable-AuthenticatedCli-"+Guid.NewGuid().ToString("N"));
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
