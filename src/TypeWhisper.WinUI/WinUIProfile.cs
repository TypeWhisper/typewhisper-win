namespace TypeWhisper.WinUI;

// Debug smoke runs can persist across restarts without touching the normal development profile.
internal static class WinUIProfile
{
#if DEBUG
    internal const bool DevelopmentBuild = true;
#else
    internal const bool DevelopmentBuild = false;
#endif
#if TYPEWHISPER_STORE_BETA
    internal const bool StoreBetaBuild = true;
#else
    internal const bool StoreBetaBuild = false;
#endif
    internal static string DisplayName => StoreBetaBuild ? "TypeWhisper Beta" : "TypeWhisper";
    // #834: a portable copy with its own Data folder keeps everything there, so it neither imports nor deletes the
    // 1.0 folders of the computer it runs on.
    internal static bool UsesLegacyData => !DevelopmentBuild && !StoreBetaBuild && !IsPortableData;
    internal static string InstanceKey => DevelopmentBuild ? "TypeWhisper.WinUI.Dev.Primary"
        : StoreBetaBuild ? "TypeWhisper.WinUI.StoreBeta.Primary" : "TypeWhisper.WinUI.Primary";
    internal static string LegacyErrorLogPath => System.IO.Path.Combine(System.IO.Path.GetTempPath(),
        StoreBetaBuild ? "TypeWhisper-WinUI-StoreBeta-errors.log" : "TypeWhisper-WinUI-errors.log");
    internal static string? CliInstallDirectory => StoreBetaBuild
        ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TypeWhisper-Beta", "1.1", "Cli")
        : null;
    private static readonly string? TestName = GetTestName();
    internal static bool IsTestProfile => TestName is not null;
    private static readonly string? PortableDataRoot = GetPortableDataRoot();
    internal static bool IsPortableData => PortableDataRoot is not null;
    internal static string Root { get; } = PortableDataRoot ?? ResolveRoot(TestName,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), System.IO.Path.GetTempPath(), DevelopmentBuild, StoreBetaBuild);

    internal static string DataPath(params string[] segments) => System.IO.Path.Combine([Root, .. segments]);

    internal static string PluginAssetPath(string pluginId) => IsTestProfile || !DevelopmentBuild
        ? DataPath("PluginData", pluginId)
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TypeWhisper-DevUserData", "PluginData", pluginId);

    internal static string ResolveRoot(string? testName, string localData, string temporary, bool development = true, bool storeBeta = false)
    {
        // Production never honors test-profile overrides or opens development data.
        if (!development) return System.IO.Path.Combine(localData, storeBeta ? "TypeWhisper-WinUI-StoreBeta" : "TypeWhisper-WinUI");
        if (string.IsNullOrEmpty(testName)) return System.IO.Path.Combine(localData, "TypeWhisper-WinUI-DevUserData");
        if (testName.Length > 64 || testName.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Test profile names must contain 1–64 ASCII letters, digits, hyphens or underscores.", nameof(testName));
        return System.IO.Path.Combine(temporary, "TypeWhisper-WinUI-TestProfiles", testName);
    }

    // The portable ZIP runs <folder>\current\TypeWhisper.exe, and Velopack marks <folder> with a .portable file.
    // A Data folder the user creates there, beside the TypeWhisper.exe launcher, becomes the profile. Updates
    // replace only current and packages, so it survives them. Installed copies never have the marker.
    internal static string? ResolvePortableDataRoot(string? processPath)
    {
        if (string.IsNullOrEmpty(processPath)) return null;
        var current = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(processPath));
        if (!string.Equals(System.IO.Path.GetFileName(current), "current", StringComparison.OrdinalIgnoreCase)) return null;
        var folder = System.IO.Path.GetDirectoryName(current);
        if (folder is null || !System.IO.File.Exists(System.IO.Path.Combine(folder, ".portable"))) return null;
        var data = System.IO.Path.Combine(folder, "Data");
        return System.IO.Directory.Exists(data) ? data : null;
    }

    // Development and Store builds always keep their own profile.
    private static string? GetPortableDataRoot()
    {
#if DEBUG || TYPEWHISPER_STORE
        return null;
#else
        return ResolvePortableDataRoot(Environment.ProcessPath);
#endif
    }

    private static string? GetTestName()
    {
#if DEBUG
        return Environment.GetEnvironmentVariable("TYPEWHISPER_WINUI_TEST_PROFILE");
#else
        return null;
#endif
    }
}
