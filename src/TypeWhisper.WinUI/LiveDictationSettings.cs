using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

// Runtime binding stays separate from the remaining preview settings catalog.
internal sealed class LiveDictationSettings(LocalDictationSession session, WinUIHttpApi api)
{
    internal void Configure(string category, StackPanel content, List<ChoicePicker> pickers)
    {
        LiveRecorderSettings.Configure(category, content, pickers, session.RecorderPreferences, session.GetRecorderOutputDevices, session);
        LiveOutputSettings.Configure(category, content, pickers, session);
        LiveHistoryRetentionSettings.Configure(category, content, pickers, session.HistoryRetention);
        LiveRecordingModeSettings.Configure(category, content, pickers, session);
        LiveCancellationBehaviorSettings.Configure(category, content, pickers, session);
        LiveTextProcessingSettings.Configure(category, content, pickers, session);
        LiveSpokenFormattingSettings.Configure(category, content, pickers, session);
        LiveTranscriptionTaskSettings.Configure(category, content, pickers, session);
        if (category == "Audio")
        {
            pickers.Clear();
            new LiveAudioSettings(session).Render(content, pickers);
        }
        if (category == "Advanced") AdvancedSettingsPage.Render(content, pickers, session, api);
        if (category == SettingsPlaces.Memory) AdvancedSettingsPage.RenderMemory(content, pickers, session);
    }
}
