using GitHub.Copilot;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.GitHubCopilot.Tests;

public sealed class CopilotPackageTests
{
    private const string Id = "com.typewhisper.github-copilot";
    private static string PackageSource => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "bin",
        new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "portable-host", "Plugins", Id));

    [Fact]
    public void PackageShipsOnlyTheStdioRuntime()
    {
        var native = Path.Join(PackageSource, "runtimes", System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, "native");
        Assert.True(File.Exists(Path.Join(native, OperatingSystem.IsWindows() ? "copilot-runtime.exe" : "copilot-runtime")));
        Assert.True(File.Exists(Path.Join(native, "runtime.node")));
        // In-process copy of runtime.node and the CLI alias: unused over stdio, 83 MB on Windows.
        foreach (var unused in new[] { "copilot_runtime.dll", "libcopilot_runtime.dylib", "libcopilot_runtime.so", "copilot.exe", "copilot" })
            Assert.False(File.Exists(Path.Join(native, unused)), unused);
    }

    [Fact]
    public async Task CompletePackageLoadsInIsolationWithoutCredentials()
    {
        var root = Path.Combine(Path.GetTempPath(), "copilot-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // .NET 11 provides the logging and dependency injection abstractions in the shared framework.
            foreach (var file in new[] { "GitHub.Copilot.SDK.dll", "Microsoft.Extensions.AI.Abstractions.dll",
                "TypeWhisper.Plugin.GitHubCopilot.deps.json", "Localization/en.json", "Localization/de.json",
                "Licenses/GitHub.Copilot.CLI.txt", "Licenses/GitHub.Copilot.SDK.txt" })
                Assert.True(File.Exists(Path.Combine(PackageSource, file)), file);
            Assert.False(File.Exists(Path.Combine(PackageSource, "TypeWhisper.PluginSDK.dll")));
            var host = new VocabularyHostServices(Path.Combine(root, "data"));
            host.SetSetting("selectedModel", "saved-model");
            await Assert.ThrowsAsync<InvalidDataException>(() => PortablePluginPackage.LoadAsync(PackageSource, host, new(1, 1, 1)));
            await using (var package = await PortablePluginPackage.LoadAsync(PackageSource, host, new(1, 3, 0)))
            {
                var plugin = package.Plugin;
                Assert.Equal("1.1.7", plugin.PluginVersion);
                Assert.Equal(new Version(1, 1, 7, 0), plugin.GetType().Assembly.GetName().Version);
                var llm = Assert.IsAssignableFrom<ILlmProviderPlugin>(plugin);
                Assert.Equal("GitHub Copilot", llm.ProviderName);
                Assert.False(llm.IsAvailable);
                Assert.IsAssignableFrom<IPluginSettingsActions>(plugin);
                Assert.False(plugin is IApiKeyPlugin);
                Assert.IsAssignableFrom<IPluginProfileSettings>(plugin);
                Assert.Equal("saved-model", ((IPluginTextSettings)plugin).TextSettings.Single(f => f.Id.EndsWith("/model", StringComparison.Ordinal)).Value);
                Assert.DoesNotContain(plugin.GetType().Assembly.GetReferencedAssemblies(), a => a.Name is "PresentationFramework" or "WindowsBase");
            }
        }
        finally { await DeleteRootAsync(root); }
    }

    [Fact]
    public async Task BundledRuntimeStartsWithAnIsolatedSignedOutProfile()
    {
        var root = Path.Combine(Path.GetTempPath(), "copilot-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var options = CopilotTransport.CreateClientOptions(root);
            var runtime = Path.Combine(PackageSource, "runtimes", System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, "native");
            options.Connection = RuntimeConnection.ForStdio(Path.Combine(runtime, OperatingSystem.IsWindows() ? "copilot-runtime.exe" : "copilot-runtime"));
            options.UseLoggedInUser = false;
            options.BaseDirectory = root;
            options.WorkingDirectory = root;
            options.Environment = new Dictionary<string, string>
            {
                ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot") ?? "",
                ["PATH"] = Environment.GetEnvironmentVariable("SystemRoot") is { } system ? Path.Combine(system, "System32") : "/usr/bin:/bin",
                ["HOME"] = root, ["USERPROFILE"] = root, ["APPDATA"] = root, ["LOCALAPPDATA"] = root,
                ["TEMP"] = root, ["TMP"] = root, ["COPILOT_DISABLE_KEYTAR"] = "1"
            };
            await using var client = new CopilotClient(options);
            try
            {
                await client.StartAsync(timeout.Token);
                Assert.False((await client.GetAuthStatusAsync(timeout.Token)).IsAuthenticated);
            }
            finally { await client.ForceStopAsync(); }
        }
        finally { await DeleteRootAsync(root); }
    }

    private static async Task DeleteRootAsync(string root)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Collectible load contexts release native file handles after finalization.
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            try { Directory.Delete(root, true); return; }
            catch (Exception ex) when (attempt < 10 && ex is IOException or UnauthorizedAccessException)
            { await Task.Delay(100); }
        }
    }
}
