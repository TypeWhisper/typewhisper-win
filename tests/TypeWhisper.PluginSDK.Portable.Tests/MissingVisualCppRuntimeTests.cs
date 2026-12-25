using System.ComponentModel;
using System.Runtime.InteropServices;
using TypeWhisper.PluginHost;

// Native plugin files need the Visual C++ runtime, which Windows does not include.
public sealed class MissingVisualCppRuntimeTests
{
    private readonly HashSet<string> _available = [];

    public static TheoryData<Exception> FailedLoads => new(
        new DllNotFoundException("Unable to load DLL 'transcribe.dll' or one of its dependencies."),
        new Win32Exception(126),
        new COMException("Not found", unchecked((int)0x8007007E)),
        // Whisper.net passes on only Windows' text for the error.
        new InvalidOperationException("Failed to load native whisper library. Error: " + new Win32Exception(126).Message));

    [Theory]
    [MemberData(nameof(FailedLoads), DisableDiscoveryEnumeration = true)]
    public void AFailedLoadWithoutTheRuntimeIsRecognizedInsideThePluginsOwnError(Exception failure)
    {
        Assert.Same(failure, MissingVisualCppRuntime.Find(new InvalidOperationException("The model could not be loaded.", failure), _available.Contains));

        // An old redistributable has no vcruntime140_1.dll.
        _available.UnionWith(["vcruntime140.dll", "msvcp140.dll"]);
        Assert.Same(failure, MissingVisualCppRuntime.Find(failure, _available.Contains));

        // Installed or brought by the plugin: then something else is missing.
        _available.Add("vcruntime140_1.dll");
        Assert.Null(MissingVisualCppRuntime.Find(failure, _available.Contains));
    }

    // Whisper.net unloads the plugin's files, and the runtime with them, when the Vulkan loader of the graphics driver is
    // missing. The runtime is then not the cause, although nothing in the process has it any more.
    [Fact]
    public void ARuntimeBesideEveryNativeFileOfThePackageIsThere()
    {
        using var package = new Package();
        Assert.False(MissingVisualCppRuntime.IsBroughtBy(package.Directory));
        Assert.False(MissingVisualCppRuntime.IsBroughtBy(Path.Join(package.Directory, "missing")));

        package.Add("Whisper.net.dll", managed: true);
        package.Add("notes.dll", content: [1, 2, 3]);
        package.Add("runtimes/win-arm64/whisper.dll", machine: 0xAA64);
        Assert.False(MissingVisualCppRuntime.IsBroughtBy(package.Directory));

        foreach (var file in new[] { "whisper.dll", "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll" }) package.Add("runtimes/win-x64/" + file);
        Assert.True(MissingVisualCppRuntime.IsBroughtBy(package.Directory));

        // The published Whisper 1.2.25: the runtime is in the CPU folder only, and the Vulkan files do not find it there.
        package.Add("runtimes/vulkan/win-x64/whisper.dll");
        Assert.False(MissingVisualCppRuntime.IsBroughtBy(package.Directory));
    }

    [Fact]
    public void OtherErrorsKeepTheirOwnMessage()
    {
        Assert.Null(MissingVisualCppRuntime.Find(new InvalidOperationException("Download this model first."), _available.Contains));
        Assert.Null(MissingVisualCppRuntime.Find(new FileNotFoundException("model.gguf"), _available.Contains));
        Assert.Null(MissingVisualCppRuntime.Find(new Win32Exception(5), _available.Contains));
    }

    [Fact]
    public void TheUserReadsWhatIsMissingAndTheLogKeepsTheFile()
    {
        var error = new TranscriptionWorkerError("missing-vc-runtime", "Unable to load 'C:\\p\\transcribe.dll'.");

        var shown = Assert.IsType<MissingVisualCppRuntimeException>(TranscriptionWorkerProtocol.ToException(error));
        Assert.Equal(MissingVisualCppRuntime.Message, shown.Message);
        // Pages that hide a plugin's error text show this one.
        Assert.IsAssignableFrom<PluginFileNotLoadedException>(shown);
        Assert.IsAssignableFrom<PluginFileNotLoadedException>(new AppControlBlockedException(AppControlBlock.Message));
        Assert.Contains("transcribe.dll", TranscriptionWorkerProtocol.LogText(error));
        Assert.Null(TranscriptionWorkerProtocol.LogText(new("invalid-operation", "Download this model first.")));
    }

    private sealed class Package : IDisposable
    {
        internal string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("package-").FullName;
        public void Dispose() => System.IO.Directory.Delete(Directory, true);

        // The headers of a 64-bit library without sections, or the given content.
        internal void Add(string file, ushort machine = 0x8664, bool managed = false, byte[]? content = null)
        {
            var path = Path.Join(Directory, file);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (content is null)
            {
                content = new byte[0x200];
                using var header = new BinaryWriter(new MemoryStream(content));
                header.Write("MZ"u8); header.Seek(0x3C, SeekOrigin.Begin); header.Write(0x40);
                header.Seek(0x40, SeekOrigin.Begin); header.Write("PE\0\0"u8);
                header.Write(machine); header.Seek(0x54, SeekOrigin.Begin); header.Write((ushort)240); header.Write((ushort)0x2022);
                header.Write((ushort)0x20B);
                header.Seek(0x58 + 32, SeekOrigin.Begin); header.Write(0x1000); header.Write(0x200);
                header.Seek(0x58 + 108, SeekOrigin.Begin); header.Write(16);
                // Data directory 14 is the header of managed code.
                if (managed) { header.Seek(0x58 + 112 + 8 * 14, SeekOrigin.Begin); header.Write(0x40); header.Write(72); }
            }
            File.WriteAllBytes(path, content);
        }
    }
}
