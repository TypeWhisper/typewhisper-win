using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.CohereTranscribe;

/// <summary>
/// One Vulkan device from the "registered devices" list of <c>crispasr --diagnostics</c>. The index is ggml's, the N
/// of <c>VulkanN</c>; the type is <c>gpu</c> for a discrete GPU and <c>igpu</c> for an integrated one.
/// </summary>
internal sealed record CrispAsrVulkanDevice(int Index, string Type, string Description, string? PciId)
{
    internal bool IsDiscrete => Type.Equals("gpu", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Picks the Vulkan device for CrispASR. Without a device argument ggml uses its Vulkan0, which on many PCs is the
/// integrated GPU, for example when the iGPU drives the display. When Vulkan0 is integrated and a discrete GPU is
/// present, this finds the <c>--device</c> value that selects the discrete GPU.
/// </summary>
/// <remarks>
/// CrispASR 0.8.24 and 0.8.57 both turn <c>--device N</c> into <c>GGML_VK_VISIBLE_DEVICES=N</c>. That N indexes the
/// Vulkan loader's physical device list, while <c>VulkanN</c> indexes ggml's filtered list, which leaves out CPU
/// devices and duplicate drivers. Both lists usually agree, so the discrete GPU's ggml index is tried first, and every
/// candidate is confirmed by asking the runtime which single device that index exposes. The device order also depends
/// on the Windows session and the per-app GPU preference, so the runtime itself is asked, launched the same way as the
/// server. Results are cached per runtime executable for the life of the plugin.
/// </remarks>
internal sealed class VulkanDeviceSelector
{
    /// <summary>Upper bound for physical device indices searched when the ggml index does not match.</summary>
    internal const int MaxPhysicalDevices = 8;

    internal const string VisibleDevicesVariable = "GGML_VK_VISIBLE_DEVICES";

    private static readonly Regex RegisteredVulkanDevice = new(
        @"^\s*\[\d+\]\s+(?<type>\S+)\s+name=Vulkan(?<index>\d+)\s+desc=(?<desc>.*?)(?:\s+mem=.*?)?(?:\s+id=(?<id>\S*))?\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private readonly Func<string, int?, CancellationToken, Task<string>> _runDiagnostics;
    private readonly Action<PluginLogLevel, string> _log;
    private readonly Func<string?> _visibleDevicesOverride;
    private readonly Dictionary<string, int?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// <paramref name="runDiagnostics"/> runs <c>crispasr --diagnostics</c> for an executable, with <c>--device N</c>
    /// when N is given, and returns its combined output.
    /// </summary>
    internal VulkanDeviceSelector(
        Func<string, int?, CancellationToken, Task<string>> runDiagnostics,
        Action<PluginLogLevel, string> log,
        Func<string?>? visibleDevicesOverride = null)
    {
        _runDiagnostics = runDiagnostics;
        _log = log;
        _visibleDevicesOverride = visibleDevicesOverride
            ?? (() => Environment.GetEnvironmentVariable(VisibleDevicesVariable));
    }

    /// <summary>
    /// Returns the <c>--device</c> value for the runtime, or <see langword="null"/> to keep CrispASR's default device.
    /// </summary>
    internal async Task<int?> SelectAsync(string executablePath, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_visibleDevicesOverride()))
        {
            // The runtime honors the variable and ignores --device then; keep the user's choice.
            return null;
        }

        var key = CacheKey(executablePath);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(key, out var cached))
                return cached;

            int? device;
            try
            {
                device = await ResolveAsync(executablePath, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException
                || !cancellationToken.IsCancellationRequested)
            {
                _log(PluginLogLevel.Warning, $"Could not read the Vulkan devices; CrispASR keeps its default device. {exception.Message}");
                device = null;
            }

            _cache[key] = device;
            return device;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int?> ResolveAsync(string executablePath, CancellationToken cancellationToken)
    {
        var devices = ParseVulkanDevices(await _runDiagnostics(executablePath, null, cancellationToken));
        if (ChooseDiscreteDevice(devices) is not { } target)
            return null;

        var first = devices.MinBy(device => device.Index)!;
        foreach (var candidate in PhysicalIndexCandidates(target.Index))
        {
            var output = await _runDiagnostics(executablePath, candidate, cancellationToken);
            var exposed = ParseVulkanDevices(output);
            if (exposed.Count == 0 && output.Contains("Invalid device index", StringComparison.OrdinalIgnoreCase))
                break; // Past the last physical device; higher indices are invalid too.
            if (exposed.Count > 1)
                break; // The runtime ignored --device, so no index can select the GPU.

            if (IsSameDevice(exposed, target))
            {
                _log(
                    PluginLogLevel.Info,
                    $"Vulkan0 is the integrated {first.Description}; CrispASR uses the discrete {target.Description} (--device {candidate.ToString(CultureInfo.InvariantCulture)}).");
                return candidate;
            }
        }

        _log(
            PluginLogLevel.Warning,
            $"Could not find the Vulkan device index of {target.Description}; CrispASR keeps {first.Description}.");
        return null;
    }

    /// <summary>Reads the Vulkan devices from the "registered devices" list of <c>crispasr --diagnostics</c>.</summary>
    internal static IReadOnlyList<CrispAsrVulkanDevice> ParseVulkanDevices(string diagnostics)
    {
        var devices = new List<CrispAsrVulkanDevice>();
        foreach (Match match in RegisteredVulkanDevice.Matches(diagnostics ?? string.Empty))
        {
            if (!int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || devices.Any(device => device.Index == index))
            {
                continue;
            }

            var id = match.Groups["id"].Success ? match.Groups["id"].Value : null;
            devices.Add(new CrispAsrVulkanDevice(
                index,
                match.Groups["type"].Value,
                match.Groups["desc"].Value.Trim(),
                string.IsNullOrEmpty(id) || id == "?" ? null : id));
        }

        return devices;
    }

    /// <summary>
    /// Returns the discrete GPU to use instead of ggml's Vulkan0, or <see langword="null"/> when Vulkan0 is already
    /// discrete or there is no discrete GPU.
    /// </summary>
    internal static CrispAsrVulkanDevice? ChooseDiscreteDevice(IReadOnlyList<CrispAsrVulkanDevice> devices)
    {
        if (devices.Count == 0)
            return null;

        var ordered = devices.OrderBy(device => device.Index).ToList();
        return ordered[0].IsDiscrete ? null : ordered.FirstOrDefault(device => device.IsDiscrete);
    }

    /// <summary>The physical indices to try: the ggml index first, then the others in order.</summary>
    internal static IEnumerable<int> PhysicalIndexCandidates(int ggmlIndex) =>
        new[] { ggmlIndex }.Concat(Enumerable.Range(0, MaxPhysicalDevices).Where(index => index != ggmlIndex));

    /// <summary>True when a probe with one physical index exposes exactly the target GPU.</summary>
    internal static bool IsSameDevice(IReadOnlyList<CrispAsrVulkanDevice> exposed, CrispAsrVulkanDevice target) =>
        exposed.Count == 1
        && exposed[0].IsDiscrete
        && exposed[0].Description.Equals(target.Description, StringComparison.Ordinal)
        && string.Equals(exposed[0].PciId, target.PciId, StringComparison.OrdinalIgnoreCase);

    private static string CacheKey(string executablePath)
    {
        var fullPath = Path.GetFullPath(executablePath);
        var file = new FileInfo(fullPath);
        return file.Exists
            ? $"{fullPath}|{file.Length.ToString(CultureInfo.InvariantCulture)}|{file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)}"
            : fullPath;
    }
}
