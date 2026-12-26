using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.WinUI;

/// <summary>What to tell the user when a model download failed, or null when only the general text fits.</summary>
internal static class ModelDownloadFailure
{
    internal static string? Describe(Exception? exception) => ModelStorageSpace.DescribeFailure(exception) ?? DescribeStall(exception);

    /// <summary>The text for a download that stopped because no more data arrived, or null for every other failure.</summary>
    internal static string? DescribeStall(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++, exception = exception.InnerException)
            if (exception is TimeoutException)
                return Loc.T("The download stopped because no more data arrived. Check your internet connection and download the model again.");
        return null;
    }
}
