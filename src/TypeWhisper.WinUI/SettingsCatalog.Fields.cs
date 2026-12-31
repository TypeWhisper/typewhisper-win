namespace TypeWhisper.WinUI;

// What settings there are and what the search finds. No controls here, so that the tests can read it.
internal static partial class SettingsCatalog
{
    private sealed record Field(string Category, string Key, string Label, string Value, string Hint, string[]? Choices = null);
    private static Field Toggle(string c, string k, string label, bool value = false, string hint = "") => new(c, k, label, value ? "On" : "Off", hint.Length > 0 ? hint : k switch
    {
        "AutostartEnabled" => Loc.T("Open TypeWhisper when you sign in to Windows."),
        "AutoPaste" => Loc.T("Insert the finished transcript into the active text field."),
        "TranscribeShortQuietClipsAggressively" => Loc.T("Try to recognize very brief or quiet speech, even when detection is uncertain."),
        "TranscriptionNumberNormalizationEnabled" => Loc.T("Write spoken numbers as digits where appropriate."),
        "ShortUtterancePunctuationEnabled" => Loc.T("Add punctuation to brief dictations too."),
        "VocabularyBoostingEnabled" => Loc.T("Help the engine recognize words from your selected vocabulary packs."),
        "WhisperModeEnabled" => Loc.T("Boost quiet speech automatically."),
        "AudioDuckingEnabled" => Loc.T("Turn down other apps while you speak."),
        "PauseMediaDuringRecording" => Loc.T("Pause media playback during your recording."),
        "SoundFeedbackEnabled" => Loc.T("Play a short sound when recording starts or stops."),
        "SpokenFeedbackEnabled" => Loc.T("Read recording feedback aloud using the selected voice."),
        "SilenceAutoStopEnabled" => Loc.T("Finish the recording after a period without speech."),
        "RecorderTranscribeAfterStopping" => Loc.T("Turns a recording into text by itself once you stop it."),
        "RecorderMicEnabled" => Loc.T("Start new recorder sessions with your microphone enabled."),
        "RecorderSystemAudioEnabled" => Loc.T("Start new recorder sessions with sound from your computer enabled."),
        "RecorderTranscriptionEnabled" => Loc.T("Create a transcript when you finish a recorder session."),
        "DictationRecoveryAutomaticFallbackEnabled" => Loc.T("Try the recovery engine if the initial transcription fails."),
        "WorkflowRequestRecoveryEnabled" => Loc.T("Keep failed requests available so you can try them again."),
        "SaveToHistoryEnabled" => Loc.T("Keep completed transcripts available in History."),
        "SaveHistoryAudio" => Loc.T("Keep a local audio copy with new dictation entries. Audio follows history deletion and retention."),
        "WatchFolderAutoStart" => Loc.T("Start watching your chosen folder when TypeWhisper opens."),
        "ApiServerRequiresAuthentication" => Loc.T("Require authentication before accepting API requests."),
        _ => ""
    }, ["Off", "On"]);
    private static Field Choice(string c, string k, string label, string value, string[] options, string hint = "") => new(c, k, label, value, hint, options);
    private static Field Text(string c, string k, string label, string value = "", string hint = "") => new(c, k, label, value, hint);
    private static readonly Field[] Fields =
    [
        Choice("General", "UiLanguage", Loc.T("App Language"), "English", ["English"]),
        Choice("General", "InterfaceTheme", Loc.T("Theme"), "System", [Loc.Mark("System"), Loc.Mark("Light"), Loc.Mark("Dark")]),
        Toggle(SettingsPlaces.Start, "AutostartEnabled", Loc.T("Start with Windows")),
        Choice("Account & about", "UpdateChannel", Loc.T("Update channel"), "Stable", [Loc.Mark("Stable"), Loc.Mark("Daily"), Loc.Mark("Release Candidate")]),

        Choice("Shortcuts", "Mode", Loc.T("Recording mode"), "Toggle", [Loc.Mark("Toggle"), Loc.Mark("Push to talk"), Loc.Mark("Hybrid")]),
        Choice("Shortcuts", "CancellationBehavior", Loc.T("Cancellation behavior"), "Double", [Loc.Mark("Double"), Loc.Mark("Single"), Loc.Mark("Instant"), Loc.Mark("Disabled")], Loc.T("Double: press Esc twice to cancel. Single: press Esc once. Both show a cancellation banner for 1.5 seconds. Instant: press Esc once without a banner. Disabled: Esc never cancels and passes through to the app. Applies to recording and processing.")),
        Choice(SettingsPlaces.Start, "Language", Loc.T("Spoken language"), "Automatic", [Loc.Mark("Automatic"), Loc.Mark("English"), Loc.Mark("German"), Loc.Mark("French"), Loc.Mark("Spanish"), Loc.Mark("Italian")]),
        Choice("Dictation", "TranscriptionTask", Loc.T("Task"), "Transcribe", [Loc.Mark("Transcribe"), Loc.Mark("Translate")]),
        Choice("Dictation", "TranslationTargetLanguage", Loc.T("Translate into"), "English", [Loc.Mark("English"), Loc.Mark("German"), Loc.Mark("French"), Loc.Mark("Spanish"), Loc.Mark("Italian")]),
        Toggle("Dictation", "AutoPaste", Loc.T("After recording"), true, Loc.T("Insert the text directly, copy it to the clipboard, or review the result first.")),
        Toggle("Dictation", "LockPasteToFocusedField", Loc.T("Paste only into the original field"), false, Loc.T("Used when automatic paste is enabled. Keep the target fixed when dictation starts.")),
        Toggle("Dictation", "PreserveClipboard", Loc.T("Preserve clipboard content"), true, Loc.T("Restores your clipboard after text insertion. Without this, your clipboard contains the transcribed text after dictation.")),
        Choice(SettingsPlaces.Memory, "ModelAutoUnloadSeconds", Loc.T("Unload idle models"), "After 10 minutes", [Loc.Mark("Never"), Loc.Mark("Immediately"), Loc.Mark("After 2 minutes"), Loc.Mark("After 5 minutes"), Loc.Mark("After 10 minutes"), Loc.Mark("After 30 minutes"), Loc.Mark("After 1 hour")], Loc.T("Release the memory of local models after inactivity. They load again when needed.")),
        Toggle("Audio", "TranscribeShortQuietClipsAggressively", Loc.T("Recognize short, quiet clips")),
        Toggle("Dictation", "TranscriptionNumberNormalizationEnabled", Loc.T("Normalize numbers"), true),
        Choice("Dictation", "TranscriptionNumberNormalizationMinimumValue", Loc.T("Convert numbers to digits"), "10 and above", [Loc.Mark("Always"), Loc.Mark("10 and above"), Loc.Mark("100 and above")], Loc.T("Smaller numbers stay as spoken words. Decimals and digit sequences still convert to digits. Existing digits stay unchanged.")),
        Toggle("Dictation", "ShortUtterancePunctuationEnabled", Loc.T("Punctuate short phrases"), true),
        Choice("Dictation", "EnglishOutputVariant", Loc.T("English spelling"), "As transcribed", [Loc.Mark("As transcribed"), Loc.Mark("American"), Loc.Mark("British")]),
        Choice("Dictation", "GermanOutputVariant", Loc.T("German spelling"), "As transcribed", [Loc.Mark("As transcribed"), Loc.Mark("Germany"), Loc.Mark("Switzerland")]),
        Toggle("Dictation", "VocabularyBoostingEnabled", Loc.T("Vocabulary boosting")),
        Choice("Dictation", "VocabularyBoostingEnabledPackIds", Loc.T("Vocabulary packs"), "None", [Loc.Mark("None"), Loc.Mark("Sample technical vocabulary"), Loc.Mark("Sample medical vocabulary")]),
        Choice("Dictation", "VocabularyBoostingSelectedIndustryPresetId", Loc.T("Industry"), "General", [Loc.Mark("General"), Loc.Mark("Technology"), Loc.Mark("Medicine"), Loc.Mark("Legal")]),
        Choice("Dictation", "SpokenFormattingProfiles", Loc.T("Spoken formatting"), "Engine defaults", [Loc.Mark("Engine defaults"), Loc.Mark("Sample punctuation rules")]),

        Choice(SettingsPlaces.Start, "SelectedMicrophoneDevice", Loc.T("Microphone"), "System default", [Loc.Mark("System default"), Loc.Mark("Sample USB microphone"), Loc.Mark("Sample headset")]),
        Text("Audio", "MicrophonePriorityList", Loc.T("Microphone fallback order")),
        Toggle("Audio", "WhisperModeEnabled", Loc.T("Whisper mode")),
        Toggle("Audio", "MicrophonePrerollEnabled", Loc.T("Microphone pre-roll")),
        Toggle("Audio", "AudioDuckingEnabled", Loc.T("Lower other audio while recording")),
        Choice("Audio", "AudioDuckingLevel", Loc.T("Other audio volume"), "20%", ["0%", "10%", "20%", "30%", "50%", "75%"]),
        Toggle("Audio", "PauseMediaDuringRecording", Loc.T("Pause media during recording")),
        Toggle("Audio", "SoundFeedbackEnabled", Loc.T("Sound feedback"), true),
        Toggle(SettingsPlaces.Memory, "SpokenFeedbackEnabled", Loc.T("Spoken feedback")),
        Choice(SettingsPlaces.Memory, "SpokenFeedbackProviderId", Loc.T("Spoken feedback provider"), "Windows speech", [Loc.Mark("Windows speech"), Loc.Mark("Sample plugin")]),
        Text(SettingsPlaces.Memory, "SpokenFeedbackVoiceId", Loc.T("Voice"), "System default"),
        Toggle("Audio", "SilenceAutoStopEnabled", Loc.T("Stop after silence")),
        Choice("Audio", "SilenceAutoStopSeconds", Loc.T("Silence timeout"), "10 seconds", [Loc.Mark("3 seconds"), Loc.Mark("5 seconds"), Loc.Mark("10 seconds"), Loc.Mark("15 seconds"), Loc.Mark("30 seconds")]),

        Text("Shortcuts", "MainDictationHotkeys", Loc.T("Main dictation")),
        Text("Shortcuts", "CancelProcessingHotkeys", Loc.T("Cancel processing"), "", Loc.T("Cancel final dictation processing or an active selected-text workflow. Does nothing while idle or recording.")),
        Text("Shortcuts", "PushToTalkHotkey", Loc.T("Push to talk")),
        Text("Shortcuts", "ToggleOnlyHotkeys", Loc.T("Toggle recording")),
        Text("Shortcuts", "HoldOnlyHotkeys", Loc.T("Hold to record")),
        Text("Shortcuts", "RecentTranscriptionsHotkeys", Loc.T("Recent transcriptions")),
        Text("Shortcuts", "CopyLastTranscriptionHotkeys", Loc.T("Copy last transcription")),
        Text("Shortcuts", "PasteLastTranscriptionHotkeys", Loc.T("Paste last transcription")),
        Text("Shortcuts", "ReadLastTranscriptionHotkeys", Loc.T("Read last transcription")),
        Text("Shortcuts", "WorkflowPaletteHotkeys", Loc.T("Workflow palette")),
        Text("Shortcuts", "RecorderToggleHotkeys", Loc.T("Recorder")),

        Choice("Live text", "LiveTranscriptionFontSize", Loc.T("Text size"), "12", ["10", "11", "12", "13", "14", "15", "16", "17", "18"], ""),
        Choice("Live text", "PreviewBubbleAutoHideMilliseconds", Loc.T("Result preview duration"), "1.5 seconds", [Loc.Mark("Immediately"), Loc.Mark("0.5 seconds"), Loc.Mark("1 second"), Loc.Mark("1.5 seconds"), Loc.Mark("2 seconds"), Loc.Mark("3 seconds"), Loc.Mark("5 seconds")], Loc.T("After successful paste. Review windows stay open; errors remain visible for five seconds.")),

        Choice("Recorder", "RecorderSystemAudioDeviceId", Loc.T("Computer sound from"), "System default", [Loc.Mark("System default")]),
        Choice("Recorder", "RecorderMicrophoneDevice", Loc.T("Microphone for recordings"), "System default", [Loc.Mark("System default")]),
        Toggle("Recorder", "RecorderMicEnabled", Loc.T("Record the microphone"), true),
        Toggle("Recorder", "RecorderSystemAudioEnabled", Loc.T("Record the computer sound")),
        Toggle("Recorder", "RecorderTranscribeAfterStopping", Loc.T("Transcribe after stopping"), true),
        Toggle("Recorder", "RecorderLiveText", Loc.T("Show text while recording")),
        Choice("Recorder", "RecorderOutputFormat", Loc.T("Audio format"), "WAV", ["WAV"], Loc.T("16 kHz mono WAV recording.")),
        Choice("Recorder", "RecorderTrackMode", Loc.T("Tracks"), "Mixed", [Loc.Mark("Mixed")], Loc.T("Microphone and system audio are mixed into one mono track.")),

        Choice("Files & recovery", "DictationRecoveryRetentionDays", Loc.T("Keep recovery audio"), "30 days", [Loc.Mark("Delete immediately"), Loc.Mark("7 days"), Loc.Mark("30 days"), Loc.Mark("90 days"), Loc.Mark("Forever")]),

        Toggle("Privacy", "SaveToHistoryEnabled", Loc.T("Save to history"), true),
        Toggle("Privacy", "SaveHistoryAudio", Loc.T("Keep dictation audio")),
        Choice("Privacy", "HistoryRetentionMode", Loc.T("History retention"), "For a duration", [Loc.Mark("For a duration"), Loc.Mark("Forever"), Loc.Mark("Until the app closes")]),
        Choice("Privacy", "HistoryRetentionMinutes", Loc.T("Keep history for"), "90 days", [Loc.Mark("1 day"), Loc.Mark("7 days"), Loc.Mark("30 days"), Loc.Mark("90 days"), Loc.Mark("180 days")]),

    ];

    /// <summary>The rows of the pages for diagnostics and for news.</summary>
    internal const string DiagnosticsKey = "Diagnostics", WhatsNewKey = "WhatsNew";

    /// <summary>Everything the search finds, in the large window and in the small one.</summary>
    internal static IEnumerable<SettingSearchEntry> SearchEntries
    {
        get { var pages = PageEntries(); return FieldEntries.Concat(pages).Concat(PlaceEntries(pages)); }
    }

    private static IEnumerable<SettingSearchEntry> FieldEntries => Fields.Select(setting => new SettingSearchEntry(
        setting.Category == "Live text" ? "Appearance" : setting.Category, setting.Key, setting.Label, setting.Hint,
        ChoiceIcon(setting), string.Join(' ', setting.Choices ?? []) + setting.Key switch
        {
            "LiveTranscriptionFontSize" => " " + Loc.T("font size"),
            // Its page was called "Files & recovery".
            "DictationRecoveryRetentionDays" => $" {Loc.T("Recovery audio retention")} {Loc.T("Files & recovery")}",
            _ => ""
        }));

    // Every row behind "Advanced" by its name, and by the name the page had before.
    private static IEnumerable<SettingSearchEntry> PlaceEntries(SettingSearchEntry[] pages) => SettingsPlaces.Topics.SelectMany(topic => topic.Places)
        .Where(place => !pages.Any(entry => entry.Category == place.Pages[0] && entry.Key.Length == 0))
        .Select(place => new SettingSearchEntry(place.Pages[0], "", Loc.T(place.Name), place.Detail.Length == 0 ? "" : Loc.T(place.Detail), place.Icon,
            Keywords(place.Pages[0]), FormerNames(place.Pages[0])));

    private static string FormerNames(string page) => page switch
    {
        "Audio" => Loc.T("Microphone & sound"),
        "General" => Loc.T("General"),
        "Appearance" => Loc.T("Display") + "\n" + Loc.T("Appearance"),
        "Privacy" => Loc.T("History & Sync"),
        _ => ""
    };

    private static string Keywords(string page) => page switch
    {
        // Its name before, too. Who types that looks for the model, which has moved to the start page and comes first.
        "Dictation" => Loc.T("Speech recognition"),
        "General" => Loc.T("appearance look"),
        _ => ""
    };

    private static SettingSearchEntry[] PageEntries() =>
    [
        new(SettingsPlaces.Start, "DictationModel", Loc.T("Dictation model"), Loc.T("Choose the model that understands you."), "packs", "engine default downloaded speech recognition", Loc.T("Speech recognition")),
        // The names of the earlier styles still lead here.
        new("Appearance", SettingsPlaces.DisplayStyle, Loc.T("Style"), Loc.T("Overlay or Minimal"), "desktop",
            "waveform indicator recording overlay " + string.Join(' ', Loc.T("Dictation view"), Loc.T("Standard"), Loc.T("Compact"))),
        new("Appearance", "OverlayDesign", Loc.T("Design"), Loc.T("Classic, Glass or Light"), "desktop", "appearance theme color transparent overlay"),
        new("Appearance", "LiveTextToggle", Loc.T("Live text"), Loc.T("Your words appear while you speak"), "quote", "live transcription streaming"),
        new("Appearance", "DetailsToggle", Loc.T("Technical details"), Loc.T("Show audio level and render frequency."), "signal", "dB FPS"),
        new("Appearance", "OverlayPreview", Loc.T("Preview"), "", "desktop", "try overlay display while dictating"),
        new("Appearance", "OverlayAnchor", Loc.T("Position"), "", "layout", "appearance layout monitor top bottom overlay"),
        new("Appearance", "OverlayScreen", Loc.T("Screen"), "", "desktop", "appearance monitor display overlay"),
        new("Appearance", "OverlayVisibility", Loc.T("Visibility"), Loc.T("When the display shows"), "desktop", "hide always never overlay"),
        new("Appearance", "OverlayLeft", Loc.T("Left side"), "", "layout", "appearance layout widget overlay " + Loc.T("Workflow") + " " + Loc.T("Profile")),
        new("Appearance", "OverlayRight", Loc.T("Right side"), "", "layout", "appearance layout widget overlay " + Loc.T("Workflow") + " " + Loc.T("Profile")),
        new("Appearance", "OverlayCaptures", Loc.T("Show in screen recordings"), "", "desktop", "screenshot screen sharing capture hide overlay"),
        new("Integrations", "", Loc.T("Plugins"), Loc.T("Manage installed plugins, accounts, models and updates."), "plugin", "integrations OpenAI ChatGPT Groq ElevenLabs API key login", Loc.T("Integrations")),
        new(SettingsPlaces.Discover, "", Loc.T("Discover plugins"), Loc.T("More speech recognition, writing services and connections to other apps."), "market", "integrations marketplace install"),
        new("Advanced", "", Loc.T("HTTP API"), Loc.T("Connect local scripts and apps, configure the port, and copy the API token."), "settings", "advanced server localhost auto-discovery automation " + Loc.T("command line console"), Loc.T("Advanced")),
        new("Advanced", DiagnosticsKey, Loc.T("Diagnostics"), Loc.T("Export a support report or manage the local diagnostic log."), "settings", "error log crash troubleshooting support export retention json system microphone plugins"),
        new("Premium", "", Loc.T("Premium"), Loc.T("Premium access, commercial license and development activation."), "diamond", "supporter calendar correction learning cloud sync"),
        new("Account & about", "", Loc.T("Account and updates"), Loc.T("License, Premium, updates and app information."), "info", "", Loc.T("Account & about")),
        new("Account & about", WhatsNewKey, Loc.T("What's new in TypeWhisper"), Loc.T("Review the latest feature highlights."), "info", "news release features updates"),
        new("Home", "", Loc.T("History"), Loc.T("Everything you said, with its text and audio."), "history", "home dashboard overview start inbox transcriptions"),
        new("Models", "", Loc.T("Models"), Loc.T("What understands you and what writes for you."), "packs", "all speech recognition engine download provider LLM " + Loc.T("Speech recognition"), Loc.T("Models")),
        new(SettingsPlaces.TextModels, "DefaultTextModel", Loc.T("Rewrite text"), Loc.T("Choose the model that writes for your workflows."), "text", "default LLM provider language model AI"),
        new("Workflows", "", Loc.T("Workflows"), Loc.T("Create and edit workflows, triggers and their LLM."), "workflow", "prompt template automation selected text"),
        new("Dictionary", "", Loc.T("Dictionary"), Loc.T("Your words, corrections and term packs."), "dictionary", "vocabulary words corrections spelling"),
        new("Snippets", "", Loc.T("Snippets"), Loc.T("Reusable text with spoken triggers."), "text", "text expansion shortcut"),
        new("Recorder", "", Loc.T("Recordings"), Loc.T("Record calls and videos, or add files, and get their text."), "recordings", "meeting session recorder import audio video queue microphone system audio", Loc.T("Recorder") + "\n" + Loc.T("File transcription")),
        new("Recorder", SettingsPlaces.WatchedFolder, Loc.T("Watch folder"), Loc.T("New files in a folder are transcribed by themselves."), "folder", "automatic import audio video export " + Loc.T("File transcription")),
        new("Statistics", "", Loc.T("Statistics"), Loc.T("Words, apps and models over time."), "stats", "activity usage streaks"),
        new("Sync & backup", "", Loc.T("Sync & backup"), Loc.T("Back up, restore, export or delete your data."), "cloud-sync", "backup restore export delete data " + Loc.T("Folder, backup"))
    ];

    // Variant 1 is the selected shared pattern; icons identify the setting, not its current value.
    private static string ChoiceIcon(Field field) => field.Key switch
    {
        _ when field.Category == "Shortcuts" => "keyboard",
        "SelectedMicrophoneDevice" or "RecorderMicrophoneDevice" => "microphone",
        "RecorderSystemAudioDeviceId" or "AudioDuckingLevel" or "SpokenFeedbackProviderId" => "speaker",
        "UiLanguage" or "Language" or "TranslationTargetLanguage"
            or "EnglishOutputVariant" or "GermanOutputVariant"
            or "WatchFolderLanguage" or "VocabularyBoostingEnabledPackIds"
            or "VocabularyBoostingSelectedIndustryPresetId" => "dictionary",
        "SelectedModelId" or "LocalModelAcceleration" => "chip",
        "DefaultLlmProvider" => "plugin",
        "SilenceAutoStopSeconds" or "ModelAutoUnloadSeconds" or "PreviewBubbleAutoHideMilliseconds"
            or "DictationRecoveryRetentionDays" or "HistoryRetentionMode" or "HistoryRetentionMinutes" => "history",
        "LiveTranscriptionFontSize" or "SpokenFormattingProfiles" => "text",
        "RecorderOutputFormat" or "WatchFolderOutputFormat" => "file",
        "TranscriptionTask" or "RecorderTranscriptionTask" => "workflow",
        "RecorderTrackMode" => "layout",
        "InterfaceTheme" => "desktop",
        "Mode" or "CancellationBehavior" => "microphone",
        "RecorderMicDuckingMode" => "speaker",
        _ => "settings"
    };
}
