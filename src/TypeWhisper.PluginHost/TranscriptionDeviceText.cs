using TypeWhisper.Core;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

/// <summary>Names the device a model runs on in the language of the app.</summary>
public static class TranscriptionDeviceText
{
    /// <summary>What the pages say about the device in use, with the reason when it is not the chosen one.</summary>
    public static string InUse(TranscriptionAccelerationStatus status, string? reason) =>
        Loc.T("In use: {0}", Name(status)) + (string.IsNullOrWhiteSpace(reason) ? "" : " · " + reason);

    /// <summary>The device's name. Plugins describe it as "Using GPU" or, once they know it, as the graphics card's own name.</summary>
    public static string Name(TranscriptionAccelerationStatus status) => status.ActiveBackend switch
    {
        TranscriptionAccelerationBackend.Cpu => "CPU",
        TranscriptionAccelerationBackend.NvidiaCuda => "NVIDIA CUDA",
        TranscriptionAccelerationBackend.AmdRocm => "AMD ROCm",
        _ when status.DisplayText is "" or "Using GPU" => Loc.T("Graphics card"),
        _ => status.DisplayText.StartsWith("Using ", StringComparison.Ordinal) ? status.DisplayText["Using ".Length..] : status.DisplayText
    };
}
