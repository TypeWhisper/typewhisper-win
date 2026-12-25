using System.ComponentModel;
using System.Runtime.InteropServices;
using TypeWhisper.PluginHost;

// Native plugin files need the Visual C++ runtime, which Windows does not include.
public sealed class MissingVisualCppRuntimeTests : IDisposable
{
    private readonly string _system = Directory.CreateTempSubdirectory("typewhisper-system-").FullName;

    public void Dispose() => Directory.Delete(_system, recursive: true);

    private void Install(params string[] files)
    {
        foreach (var file in files) File.WriteAllText(Path.Join(_system, file), "");
    }

    public static TheoryData<Exception> FailedLoads => new(
        new DllNotFoundException("Unable to load DLL 'transcribe.dll' or one of its dependencies."),
        new Win32Exception(126),
        new COMException("Not found", unchecked((int)0x8007007E)),
        new InvalidOperationException("Could not start: " + new Win32Exception(126).Message),
        new Exception("Failed to load native whisper library. Error: Cannot load the library on this platform using NativeLibrary."));

    [Theory]
    [MemberData(nameof(FailedLoads), DisableDiscoveryEnumeration = true)]
    public void AFailedLoadWithoutTheRuntimeIsRecognizedInsideThePluginsOwnError(Exception failure)
    {
        Assert.Same(failure, MissingVisualCppRuntime.Find(new InvalidOperationException("The model could not be loaded.", failure), _system));

        // An old redistributable has no vcruntime140_1.dll.
        Install("vcruntime140.dll", "msvcp140.dll");
        Assert.Same(failure, MissingVisualCppRuntime.Find(failure, _system));

        Install("vcruntime140_1.dll");
        Assert.Null(MissingVisualCppRuntime.Find(failure, _system));
    }

    [Fact]
    public void OtherErrorsKeepTheirOwnMessage()
    {
        Assert.Null(MissingVisualCppRuntime.Find(new InvalidOperationException("Download this model first."), _system));
        Assert.Null(MissingVisualCppRuntime.Find(new FileNotFoundException("model.gguf"), _system));
        Assert.Null(MissingVisualCppRuntime.Find(new Win32Exception(5), _system));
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
}
