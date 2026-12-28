namespace TypeWhisper.Core.Tests;

/// <summary>Prepares folders for tests whose files were written a moment ago.</summary>
internal static class FreshFolder
{
    /// <summary>
    /// Moves the folder. Windows refuses that while another program, such as a virus scanner, still has one of the
    /// new files open, so the move is repeated for up to two seconds.
    /// </summary>
    internal static void Move(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { Directory.Move(source, destination); return; }
            catch (IOException) when (OperatingSystem.IsWindows() && attempt < 20) { Thread.Sleep(100); }
        }
    }
}
