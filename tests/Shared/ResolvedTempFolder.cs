using System.Runtime.CompilerServices;

namespace TypeWhisper.Tests;

/// <summary>
/// The temporary folder of macOS lies behind the link /var, and TypeWhisper stores no audio behind linked folders. The
/// tests use the real path, so they do the same with and without a TMPDIR of their own.
/// </summary>
internal static class ResolvedTempFolder
{
    [ModuleInitializer]
    internal static void Use()
    {
        if (OperatingSystem.IsMacOS() && Path.GetTempPath() is var path && path.StartsWith("/var/", StringComparison.Ordinal))
            Environment.SetEnvironmentVariable("TMPDIR", "/private" + path);
    }
}
