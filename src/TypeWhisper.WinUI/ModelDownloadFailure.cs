using System.Net;
using System.Net.Http;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What to tell the user when a model download failed, or null when only the general text fits.</summary>
internal static class ModelDownloadFailure
{
    internal static string? Describe(Exception? exception) => ModelStorageSpace.DescribeFailure(exception) ?? DescribeStall(exception)
        // A refused model needs a token or a license, which the general text covers.
        ?? (exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } ? null : DownloadFailure.Known(exception));

    /// <summary>The text for a download that stopped because no more data arrived or the connection was lost, or null for every other failure.</summary>
    internal static string? DescribeStall(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++, exception = exception.InnerException)
            if (exception is TimeoutException || DownloadFailure.IsLostConnection(exception))
                return Loc.T("The download stopped because no more data arrived. Check your internet connection and download the model again.");
        return null;
    }
}
