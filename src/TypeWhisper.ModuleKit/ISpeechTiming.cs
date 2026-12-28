namespace TypeWhisper.ModuleKit;

/// <summary>
/// Finds out when each word of a recording was said, for a text that was made without keeping its times. The sound stays
/// on this PC. Since ModuleKit 1.4.
/// </summary>
/// <remarks>
/// It recognizes the speech once more with the model the user chose, so the words can differ from the saved text. Dictations
/// and recordings go first. Members can be used from any thread.
/// </remarks>
public interface ISpeechTiming
{
    /// <summary>Whether the chosen model runs on this PC and is ready.</summary>
    bool IsAvailable { get; }

    /// <summary>Returns the timed words of a file in order, or none when the model gives no times.</summary>
    /// <param name="audioFilePath">The recording or media file.</param>
    /// <param name="progress">The completed part from 0 to 1.</param>
    /// <param name="cancellationToken">Stops it.</param>
    /// <exception cref="InvalidOperationException">It is not available or did not work, in words for the user.</exception>
    /// <exception cref="ModulePolicyRefusedException">The organization does not allow the model.</exception>
    /// <exception cref="FileNotFoundException">The file is gone.</exception>
    Task<IReadOnlyList<ModuleTimedText>> TimeAsync(string audioFilePath, IProgress<double>? progress = null, CancellationToken cancellationToken = default);
}
