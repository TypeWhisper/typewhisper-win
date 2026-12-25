using TypeWhisper.PluginSDK.Helpers;

namespace TypeWhisper.WinUI;

/// <summary>What to tell the user when a model download failed, or null when only the general text fits.</summary>
internal static class ModelDownloadFailure
{
    internal static string? Describe(Exception? exception) => ModelStorageSpace.DescribeFailure(exception)
        ?? (Stalled(exception) ? Loc.T("The download stopped because no more data arrived. Check your internet connection and download the model again.") : null);

    private static bool Stalled(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++, exception = exception.InnerException)
            if (exception is TimeoutException) return true;
        return false;
    }
}
