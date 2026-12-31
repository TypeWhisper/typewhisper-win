using Velopack.Exceptions;

namespace TypeWhisper.WinUI.Platform;

/// <summary>Downloads an app update and says in the user's words when it arrived damaged.</summary>
internal static class AppUpdateDownload
{
    /// <summary>Runs the download. Velopack names both checksums and the file of a damaged package, in English.</summary>
    internal static async Task RunAsync(Func<Task> download)
    {
        try { await download(); }
        catch (ChecksumFailedException ex)
        { throw new InvalidDataException(Loc.T("The update arrived incomplete or damaged. Try again."), ex); }
    }
}
