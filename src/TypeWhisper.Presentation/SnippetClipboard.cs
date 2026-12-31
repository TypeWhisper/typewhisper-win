namespace TypeWhisper.Presentation;

/// <summary>Where the sound of a text comes from that was not dictated.</summary>
public enum SpokenSource
{
    /// <summary>A recording of the recorder.</summary>
    Recording,
    /// <summary>A file the user added.</summary>
    ChosenFile,
    /// <summary>A file that appeared in the watched folder.</summary>
    WatchedFile
}

/// <summary>Decides whether a snippet with {clipboard} may use what is on the clipboard at the moment.</summary>
public static class SnippetClipboard
{
    /// <summary>Returns how such a snippet gets its text. Without somebody who chose this moment the place stays empty.</summary>
    public static Func<CancellationToken, Task<string>> For(SpokenSource source, Func<CancellationToken, Task<string>> read) =>
        source == SpokenSource.ChosenFile ? read : _ => Task.FromResult("");
}
