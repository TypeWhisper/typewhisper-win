using TypeWhisper.Core.Services;

namespace TypeWhisper.WinUI.Platform;

/// <summary>
/// Contains stopped dictation samples and their pending recovery recording.
/// </summary>
/// <param name="Samples">The recorded samples, or null when there are none.</param>
/// <param name="RecoveryLease">The pending recovery recording, when one was written.</param>
/// <param name="MicrophoneLost">Whether the microphone went away and the samples are what it recorded until then.</param>
public sealed record AudioRecordingResult(
    float[]? Samples,
    RecoveryRecordingLease? RecoveryLease,
    bool MicrophoneLost = false);
