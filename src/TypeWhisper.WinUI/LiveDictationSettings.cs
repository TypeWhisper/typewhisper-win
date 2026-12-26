using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

// Runtime binding stays separate from the remaining preview settings catalog.
internal sealed class LiveDictationSettings(LocalDictationSession session, Action showModels)
{
    internal void Configure(string category, StackPanel content, List<ChoicePicker> pickers)
    {
        LiveRecorderSettings.Configure(category, content, pickers, session.RecorderPreferences, session.GetRecorderOutputDevices);
        LiveOutputSettings.Configure(category, content, pickers, session);
        LiveHistoryRetentionSettings.Configure(category, content, pickers, session.HistoryRetention);
        LiveRecordingModeSettings.Configure(category, content, pickers, session);
        LiveTextProcessingSettings.Configure(category, content, pickers, session);
        LiveSpokenFormattingSettings.Configure(category, content, pickers, session);
        LiveTranscriptionTaskSettings.Configure(category, content, pickers, session);
        if (category == "Audio")
        {
            pickers.Clear();
            new LiveAudioSettings(session).Render(content, pickers);
        }
        if (category == "Dictation")
        {
            var row = SettingsRow.Require(content, "DictationModel");
            row.Set(Loc.T("Model"), control: Look.Button(Loc.T("Choose a model"), "SecondaryButtonStyle", showModels));
            void Refresh() => row.DispatcherQueue.TryEnqueue(() =>
            {
                if (!row.IsLoaded) return;
                row.Description = LocalDictationSession.TranscriptionSelectionLocked ? session.SelectionLockReason() ?? Loc.T("Managed by your organization")
                    : session.IsReady ? session.ActiveModelName : Loc.T("No model is ready.");
            });
            void PolicyChanged(TypeWhisper.Core.Models.ManagedPolicySnapshot _) => Refresh();
            ViewSubscriptions.Attach(row, () => { session.Models.Changed += Refresh; session.Changed += Refresh; WinUIManagedPolicy.Changed += PolicyChanged; Refresh(); },
                () => { session.Models.Changed -= Refresh; session.Changed -= Refresh; WinUIManagedPolicy.Changed -= PolicyChanged; });
            var languageRow = SettingsRow.Require(content, "Language").Reset(pickers);
            SpokenLanguageEditor languages = null!;
            void ShowLanguage(string? error)
            {
                languageRow.Description = languages.Description;
                languageRow.Status = error ?? languages.Notice;
            }
            languages = new(session, "language", Loc.T("Dictation language"), () => true, ShowLanguage);
            void RefreshLanguage() => languageRow.DispatcherQueue.TryEnqueue(() =>
            {
                if (!languageRow.IsLoaded) return;
                languages.Refresh(); ShowLanguage(null);
            });
            ViewSubscriptions.Attach(languageRow, () => { session.Models.Changed += RefreshLanguage; session.Changed += RefreshLanguage; RefreshLanguage(); },
                () => { session.Models.Changed -= RefreshLanguage; session.Changed -= RefreshLanguage; });
            languageRow.Set(Loc.T("Spoken language"), control: languages.Picker).Below(languages.Order); pickers.Add(languages.Picker);
        }
    }
}
