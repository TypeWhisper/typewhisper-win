using System.Text.Json;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>What the next recording is made of, and where it goes.</summary>
public sealed record RecorderPreferences
{
    /// <summary>Whether the microphone is selected for a new recording.</summary>
    public bool MicrophoneEnabled { get; init; }
    /// <summary>Whether system audio is selected for a new recording.</summary>
    public bool SystemAudioEnabled { get; init; } = true;
    /// <summary>The loopback endpoint ID, or null to use the Windows default output.</summary>
    public string? OutputDeviceId { get; init; }
    /// <summary>What the chosen output was called, to name it while it is not connected.</summary>
    public string? OutputDeviceName { get; init; }
    /// <summary>The microphone of recordings, <see cref="WindowsMicrophone"/>, or null to use the one of dictations.</summary>
    public string? MicrophoneId { get; init; }
    /// <summary>What the chosen microphone was called, to find it under another ID and to name it while it is not connected.</summary>
    public string? MicrophoneName { get; init; }
    /// <summary>The <see cref="MicrophoneId"/> that follows the default microphone of Windows.</summary>
    public const string WindowsMicrophone = "default";
    /// <summary>Whether the microphone stays apart from the computer sound: left and right in one file.</summary>
    public bool SeparateTracks { get; init; }
    /// <summary>The folder for new recordings, or null for the one of the app.</summary>
    public string? Folder { get; init; }
    /// <summary>Folders that were chosen before. Their recordings are still listed.</summary>
    public IReadOnlyList<string> EarlierFolders { get; init; } = [];
    /// <summary>Whether a recording is transcribed by itself after it was stopped.</summary>
    public bool TranscribeAfterStopping { get; init; } = true;
    /// <summary>Whether the text is shown while a recording runs, if it is transcribed after stopping.</summary>
    public bool ShowTextWhileRecording { get; init; }
    /// <summary>The service the user was last asked about, or null when never asked.</summary>
    public string? AskedService { get; init; }
    /// <summary>Whether <see cref="AskedService"/> may receive recordings.</summary>
    public bool ServiceAllowed { get; init; }
    /// <summary>The model that writes the finished text of a recording, or null for the one of dictation.</summary>
    public RecordingModel? TextModel { get; init; }
    /// <summary>What <see cref="TextModel"/> was called when it was chosen, to name it once it is gone.</summary>
    public string? TextModelName { get; init; }
    /// <summary>The service of the model for dictation that may receive files and the sound of a running recording, although
    /// the finished text of a recording comes from another model. It may not receive a recording for that text.</summary>
    public string? DictationService { get; init; }
    /// <summary>These preferences with another model for the finished text. A permission stays only for the service it was given for.</summary>
    /// <param name="model">The model, or null for the one of dictation.</param>
    /// <param name="name">What it is called.</param>
    /// <param name="service">The service it sends the sound to, or null when it runs on this PC.</param>
    public RecorderPreferences WithTextModel(RecordingModel? model, string? name, string? service) => this with
    {
        TextModel = model, TextModelName = model is null ? null : name,
        AskedService = service is not null && service == AskedService ? service : null, ServiceAllowed = service is not null && service == AskedService && ServiceAllowed
    };
    /// <summary>These preferences with the user's answer about a service. A no applies to everything of a recording.</summary>
    public RecorderPreferences WithAnswer(string service, bool allowed) => this with
    { AskedService = service, ServiceAllowed = allowed, DictationService = !allowed && DictationService == service ? null : DictationService };
    /// <summary>Whether files and the sound of a running recording may be transcribed with the model for dictation.</summary>
    /// <param name="service">The service of that model, or null when it runs on this PC.</param>
    public bool AllowsDictationService(string? service) => service is null || ServiceAllowed && service == AskedService || service == DictationService;
    /// <summary>Whether the text is shown while a recording runs. It needs the finished text to come afterwards.</summary>
    /// <param name="textService">The service that writes the finished text, or null.</param>
    /// <param name="dictationService">The service of the model for dictation, which writes the text meanwhile, or null.</param>
    public bool ShowsTextWhileRecording(string? textService, string? dictationService) =>
        ShowTextWhileRecording && PlanFor(textService) == RecordingTextPlan.Transcribe && AllowsDictationService(dictationService);
    /// <summary>What happens to a recording after it was stopped.</summary>
    /// <param name="service">The service that writes the finished text, or null when its model runs on this PC.</param>
    /// <param name="startedByApi">Whether another app started the recording through HTTP.</param>
    public RecordingTextPlan PlanFor(string? service, bool startedByApi = false) => startedByApi || !TranscribeAfterStopping ? RecordingTextPlan.Nothing
        : service is null ? RecordingTextPlan.Transcribe
        : service != AskedService ? RecordingTextPlan.Ask
        : ServiceAllowed ? RecordingTextPlan.Transcribe : RecordingTextPlan.Nothing;
    /// <summary>Whether the endpoint ID can be persisted without malformed control characters.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => OutputDeviceId is null || OutputDeviceId.Length <= 2048 && !OutputDeviceId.Any(char.IsControl);
}

/// <summary>What happens to a recording after it was stopped.</summary>
public enum RecordingTextPlan
{
    /// <summary>It stays a recording.</summary>
    Nothing,
    /// <summary>It is transcribed.</summary>
    Transcribe,
    /// <summary>The user is asked first whether its sound may be sent to the service.</summary>
    Ask
}

/// <summary>Atomically stores recorder preferences in an explicit profile. Mutations belong to the UI owner thread.</summary>
public sealed class RecorderPreferencesStore
{
    private readonly string _path;
    /// <summary>The last successfully loaded or saved immutable selection.</summary>
    public RecorderPreferences Current { get; private set; } = new();
    /// <summary>A load or save error, without overwriting the previous file.</summary>
    public string? Error { get; private set; }
    /// <summary>Raised on the owner thread after a save attempt.</summary>
    public event Action? Changed;

    /// <summary>Loads existing preferences; absent settings record the computer sound of the default output, without the microphone.</summary>
    /// <param name="path">The file.</param>
    /// <param name="recordings">The folder of the app for recordings. Versions up to 1.3 recorded the microphone by default and
    /// saved nothing until a source was changed, so with a recording of theirs the microphone stays the source.</param>
    public RecorderPreferencesStore(string path, string? recordings = null)
    {
        _path = Path.GetFullPath(path);
        try
        {
            var value = JsonSerializer.Deserialize<RecorderPreferences>(File.ReadAllText(_path));
            if (value is null || !value.IsValid) throw new JsonException("Invalid recorder preferences.");
            Current = Normalize(value);
        }
        // Saved right away: the recording that tells it can be deleted later.
        catch (FileNotFoundException) when (recordings is not null && HasEarlierRecording(recordings)) { Save(new() { MicrophoneEnabled = true, SystemAudioEnabled = false }); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Error = Loc.T("Recorder preferences could not be loaded. Default sources are selected; the existing file was preserved."); }
    }

    /// <summary>Saves source defaults atomically; a failed save retains the previous selection and file.</summary>
    public string? Save(RecorderPreferences value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!value.IsValid) { Error = Loc.T("Choose a valid system audio device."); NotifyChanged(); return Error; }
        try
        {
            var normalized = Normalize(value);
            AtomicFileWriter.WriteAllText(_path, JsonSerializer.Serialize(normalized));
            Current = normalized;
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Error = Loc.T("Recorder preferences could not be saved. The previous source selection still applies."); }
        NotifyChanged();
        return Error;
    }

    // The first recording decides. Since the computer sound is the default, recordings say what they are made of.
    private static bool HasEarlierRecording(string recordings)
    {
        try
        {
            var store = new RecorderLibraryStore(recordings);
            return Directory.Exists(recordings) && Directory.EnumerateFiles(recordings, "*.wav").Where(RecorderWavStore.IsRecordingName)
                .OrderBy(RecorderWavStore.TimeInName, StringComparer.Ordinal).Select(store.Read).FirstOrDefault(entry => entry.Error is null) is { Info: null };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static RecorderPreferences Normalize(RecorderPreferences value) =>
        value with
        {
            OutputDeviceId = string.IsNullOrWhiteSpace(value.OutputDeviceId) ? null : value.OutputDeviceId,
            OutputDeviceName = Name(value.OutputDeviceName, value.OutputDeviceId),
            MicrophoneId = Name(value.MicrophoneId, value.MicrophoneId),
            MicrophoneName = value.MicrophoneId == RecorderPreferences.WindowsMicrophone ? null : Name(value.MicrophoneName, Name(value.MicrophoneId, value.MicrophoneId)),
            TextModel = IsModel(value.TextModel) ? value.TextModel : null,
            TextModelName = IsModel(value.TextModel) ? Name(value.TextModelName, value.TextModel!.Model) : null,
            Folder = IsFolder(value.Folder) ? value.Folder : null,
            EarlierFolders = [.. (value.EarlierFolders ?? []).Where(IsFolder).Take(RecorderFolders.MaximumEarlierFolders)]
        };

    // A name belongs to a chosen device, and one that cannot be right is as good as none.
    private static string? Name(string? name, string? id) => string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || name.Length > 2048 || name.Any(char.IsControl) ? null : name.Trim();

    private static bool IsModel(RecordingModel? model) => model is not null && Name(model.Provider, model.Provider) is not null && Name(model.Model, model.Model) is not null;

    // A path that cannot be right costs only itself, not the other settings.
    private static bool IsFolder(string? path) => !string.IsNullOrWhiteSpace(path) && path.Length < 32000 && !path.Any(char.IsControl) && Path.IsPathFullyQualified(path);

    private void NotifyChanged()
    {
        if (Changed is not { } changed) return;
        foreach (Action observer in changed.GetInvocationList())
            try { observer(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { System.Diagnostics.Trace.TraceError("Recorder preference observer failed: {0}", ex); }
    }
}
