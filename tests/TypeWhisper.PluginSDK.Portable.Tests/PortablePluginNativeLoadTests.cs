using System.Runtime.InteropServices;
using System.Text.Json;
using Moq;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginSDK.PortableFixture;

public sealed class PortablePluginNativeLoadTests
{
    // Whisper.net tries its CUDA, Vulkan and CPU files in turn with NativeLibrary.TryLoad.
    [Fact]
    public async Task ANativeFileThatDoesNotLoadIsReportedByTryLoadInsteadOfThrowing()
    {
        var root = Directory.CreateTempSubdirectory("typewhisper-native-").FullName;
        try
        {
            File.Copy(typeof(TtsProbePlugin).Assembly.Location, Path.Combine(root, "fixture.dll"));
            File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new PluginManifest
            {
                Id = "test.typewhisper.runtime", Name = "Native fixture", Version = "1.0.0",
                AssemblyName = "fixture.dll", PluginClass = typeof(TtsProbePlugin).FullName!
            }));
            var broken = Path.Combine(root, "broken.dll");
            File.WriteAllText(broken, "not a library");
            await using var package = await PortablePluginPackage.LoadAsync(root, Mock.Of<IPluginHostServices>(), new(1, 1, 4));
            var plugin = package.Plugin.GetType().Assembly;

            Assert.False(NativeLibrary.TryLoad(broken, plugin, null, out var handle));
            Assert.Equal(IntPtr.Zero, handle);
            // A caller that needs the file still learns why it did not load.
            var error = Assert.ThrowsAny<Exception>(() => NativeLibrary.Load(broken, plugin, null));
            Assert.Contains("broken.dll", error.Message);
        }
        finally
        {
            // Collectible assemblies can remain mapped until a later GC.
            try { Directory.Delete(root, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
