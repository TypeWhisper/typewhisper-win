using System.ComponentModel;
using System.Runtime.InteropServices;
using TypeWhisper.Core;

namespace TypeWhisper.PluginHost;

/// <summary>
/// Recognizes a native plugin file that Windows could not load on a PC without the Visual C++ runtime. Windows only says
/// that a module was not found, without naming it. Plugin packages bring the runtime since they are checked for it; older
/// ones may not.
/// </summary>
internal static class MissingVisualCppRuntime
{
    private const int ModuleNotFound = 126;
    private static readonly string[] RuntimeFiles = ["vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll"];

    // NativeLibrary.Load reports the error only by Windows' text for it, in the user's language.
    private static readonly Lazy<string> SystemMessage = new(() => new Win32Exception(ModuleNotFound).Message.Trim());

    /// <summary>The explanation shown instead of the plugin's message.</summary>
    internal static string Message => Loc.T("Windows could not load a file this plugin needs, and the Microsoft Visual C++ runtime is missing on this PC. Update the plugin in Integrations, or install the Microsoft Visual C++ Redistributable (x64) and restart TypeWhisper.");

    /// <summary>Returns the exception in <paramref name="error"/>'s chain that reports the failed load.</summary>
    internal static Exception? Find(Exception error) =>
        OperatingSystem.IsWindows() ? Find(error, IsAvailable) : null;

    internal static Exception? Find(Exception error, Func<string, bool> isAvailable) =>
        AppControlBlock.Search(error, IsFailedLoad) is { } failure && !RuntimeFiles.All(isAvailable) ? failure : null;

    // Called in the process that ran the plugin. Windows finds a file by its name when it is installed or when the
    // plugin has loaded its own copy; then another file is missing, such as the Vulkan loader of a graphics driver.
    private static bool IsAvailable(string file) => NativeLibrary.TryLoad(file, out _);

    private static bool IsFailedLoad(Exception error) =>
        error is DllNotFoundException
        || error is Win32Exception { NativeErrorCode: ModuleNotFound }
        || error.HResult == (unchecked((int)0x80070000) | ModuleNotFound)
        || error.Message.Contains(SystemMessage.Value, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A plugin's native file did not load and the PC has no Visual C++ runtime; see <see cref="MissingVisualCppRuntime"/>.</summary>
public sealed class MissingVisualCppRuntimeException(Exception? innerException = null)
    : PluginFileNotLoadedException(MissingVisualCppRuntime.Message, innerException);
