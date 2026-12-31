using System.Net;
using System.Net.Http;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What to tell the user when a model download failed, or null when only the general text fits.</summary>
internal static class ModelDownloadFailure
{
    internal static string? Describe(Exception? exception) => ModelStorageSpace.DescribeFailure(exception)
        ?? DescribeUnsupportedPc(exception) ?? DescribeStall(exception)
        // A refused model needs a token or a license, which the general text covers.
        ?? (exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } ? null : DownloadFailure.Known(exception));

    // A plugin says in its own words what this PC lacks, for example a processor feature. The words of .NET help nobody.
    private static string? DescribeUnsupportedPc(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++, exception = exception.InnerException)
            if (exception is PlatformNotSupportedException { Message: var reason } && !string.IsNullOrWhiteSpace(reason)
                && exception.Source?.StartsWith("System.", StringComparison.Ordinal) != true && reason != new PlatformNotSupportedException().Message)
                return reason;
        return null;
    }

    private static string? DescribeStall(Exception? exception)
    {
        for (var depth = 0; exception is not null && depth < 16; depth++, exception = exception.InnerException)
            if (exception is TimeoutException || DownloadFailure.IsLostConnection(exception))
                return Loc.T("The download stopped because no more data arrived. Check your internet connection and download the model again.");
        return null;
    }
}
