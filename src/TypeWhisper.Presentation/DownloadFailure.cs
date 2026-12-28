using System.Net;
using System.Net.Sockets;

namespace TypeWhisper.Presentation;

/// <summary>Says in the language of the app why something could not be fetched, and what to do next.</summary>
public static class DownloadFailure
{
    private const int DiskFull = unchecked((int)0x80070070), HandleDiskFull = unchecked((int)0x80070027);

    /// <summary>The reason for the user. Windows and .NET word their own reasons in English and for developers.</summary>
    public static string Text(Exception error) => Known(error) ?? error.Message;

    /// <summary>The reason in the language of the app, or null when it is not one of the usual reasons.</summary>
    public static string? Known(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
            switch (current)
            {
                case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }:
                // GitHub answers a rate limit this way. Any other refusal does not pass by waiting.
                case HttpRequestException { StatusCode: HttpStatusCode.Forbidden } when current.Message.Contains("rate limit", StringComparison.OrdinalIgnoreCase):
                    return Loc.T("The server has had too many requests from this connection. Try again in an hour.");
                case HttpRequestException { StatusCode: { } status }:
                    return Loc.T("The server answered with an error (HTTP {0}). Try again later.", (int)status);
                case HttpRequestException or SocketException:
                case IOException when IsLostConnection(current):
                    return Loc.T("The server could not be reached. Check your internet connection and try again.");
                case TimeoutException or OperationCanceledException:
                    return Loc.T("The server did not answer in time. Check your internet connection and try again.");
                case IOException { HResult: DiskFull or HandleDiskFull }:
                    return Loc.T("There is not enough free space on this PC. Make room and try again.");
                case UnauthorizedAccessException:
                case IOException and not FileNotFoundException when IsWindowsError(current.HResult):
                    return Loc.T("A file could not be saved. Another program may be using it. Close that program and try again.");
            }
        return null;
    }

    // An IOException without a Windows error code comes from a check, such as a wrong checksum, and keeps its own words.
    private static bool IsWindowsError(int result) => (result & 0xFFFF0000) == 0x80070000;

    /// <summary>Whether the server closed or lost the connection before everything had arrived.</summary>
    public static bool IsLostConnection(Exception? error) =>
        error is HttpIOException or IOException { InnerException: SocketException }
        // An encrypted connection that ends early is a plain IOException of the .NET network libraries, without a cause.
        || error is IOException { Source: { } source } && source.StartsWith("System.Net.", StringComparison.Ordinal);

    /// <summary>Why a plugin could not be installed. A package that fails its checks is described by the store in
    /// technical terms, and the next step is always the same.</summary>
    public static string PluginText(Exception error) => error is InvalidDataException
        ? Loc.T("The plugin arrived incomplete or damaged. Try again.") : Text(error);
}
