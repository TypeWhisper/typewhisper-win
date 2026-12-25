using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

// Runtime binding stays separate from the remaining preview settings catalog.
internal sealed class LiveDictationSettings(LocalDictationSession session, Action<string> openPluginSettings)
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
            var provider = new ChoicePicker();
            provider.Configure(Loc.T("Provider"), "plugin", Loc.T("Dictation provider"));
            pickers.Add(provider);
            var setup = new HandCursorButton { Content = Loc.T("Provider settings"),
                Style = (Microsoft.UI.Xaml.Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryButtonStyle"] };
            provider.Width = 240; provider.UseRowHeight();
            var providerControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            providerControls.Children.Add(setup); providerControls.Children.Add(provider);
            row.Set(Loc.T("Provider"), control: providerControls);
            var model = new ChoicePicker();
            model.Configure(Loc.T("Model"), "chip", Loc.T("Active dictation model"));
            pickers.Add(model);
            var modelSection = new SettingsRow().Set(Loc.T("Model"), control: model);
            row.InsertAfter(content, modelSection);
            var selectedProviderId = session.ActiveProviderId;
            var observedActiveProviderId = session.ActiveProviderId;
            string? selectionError = null;
            bool selecting = false;
            void Refresh() => row.DispatcherQueue.TryEnqueue(() =>
            {
                if (!row.IsLoaded) return;
                if (observedActiveProviderId != session.ActiveProviderId)
                    selectedProviderId = observedActiveProviderId = session.ActiveProviderId;
                var providers = session.DictationProviders;
                var selected = providers.FirstOrDefault(item => item.Id == selectedProviderId);
                // Policy that fixes the pair locks both pickers; the enforced model stays shown even before it is downloaded.
                var locked = LocalDictationSession.TranscriptionSelectionLocked;
                // A refused provider stays listed with the reason; only the current selection remains clickable.
                provider.SetOptions(providers.Select(item => new Choice(item.Id, item.Name,
                    item.Refusal ?? (item.Cloud ? Loc.T("Cloud") : Loc.T("On-device")) + " · " + item.Status,
                    item.Refusal is null || item.Id == selectedProviderId) { PluginId = item.PluginId }).ToArray(), selectedProviderId,
                    locked ? Loc.T("Provider unavailable") : Loc.T("Choose a provider"));
                var canChange = session.CanChangeProvider && !session.Models.Busy && !selecting;
                provider.IsEnabled = canChange && !locked;
                modelSection.Visibility = selected?.Models.Count > 1 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
                model.SetOptions(selected?.Models.Select(item => new Choice(item.Id, item.Name,
                    item.Ready ? Loc.T("Ready") : LocalDictationSession.ModelDownloadRefusal() ?? Loc.T("Download in provider settings"), item.Ready)).ToArray() ?? [],
                    (locked ? session.EnforcedModelId : null) ?? selected?.SelectedModelId ?? "", Loc.T("Choose a model"));
                model.IsEnabled = canChange && !locked && selected?.Enabled == true && selected.Models.Any(item => item.Ready);
                setup.IsEnabled = !selecting && selected is not null;
                setup.Content = selected?.Ready != true ? Loc.T("Set up provider") : selected.Id != session.ActiveProviderId ? Loc.T("Use provider") : Loc.T("Provider settings");
                row.Description = selectionError ?? (locked ? session.SelectionLockReason() ?? Loc.T("Managed by your organization")
                    : selected is null ? Loc.T("Set up a transcription provider in Integrations.")
                    : selected.Refusal is { } refusal ? refusal
                    : !selected.Ready ? Loc.T("{0}. Open provider settings to finish setup. Active: {1}.", selected.Status, session.ActiveModelName)
                    : selected.Id != session.ActiveProviderId ? Loc.T("Ready. Select this provider to use it for dictation.")
                    : selected.Cloud ? session.SupportsLiveTranscription
                        ? Loc.T("With live text enabled, audio is streamed to this provider during recording.")
                        : Loc.T("Recorded audio is sent to this provider after recording. Live preview is unavailable.")
                    : Loc.T("Audio is transcribed on this device."));
            });
            void PolicyChanged(TypeWhisper.Core.Models.ManagedPolicySnapshot _) => Refresh();
            ViewSubscriptions.Attach(row, () => { session.Models.Changed += Refresh; session.Changed += Refresh; WinUIManagedPolicy.Changed += PolicyChanged; Refresh(); },
                () => { session.Models.Changed -= Refresh; session.Changed -= Refresh; WinUIManagedPolicy.Changed -= PolicyChanged; });
            async Task Select(string providerId, string modelId)
            {
                selecting = true; selectionError = null; Refresh();
                try { await SetupInstallation.GiveWayAsync(); selectionError = await session.SelectProviderModelAsync(providerId, modelId); }
                finally { selecting = false; selectedProviderId = session.ActiveProviderId; Refresh(); }
            }
            provider.SelectionChanged += async id =>
            {
                selectedProviderId = id; selectionError = null;
                var selected = session.DictationProviders.FirstOrDefault(item => item.Id == id);
                if (selected?.PreferredModelId is { } modelId) await Select(id, modelId);
                else Refresh();
            };
            model.SelectionChanged += async id => await Select(selectedProviderId, id);
            setup.Click += async (_, _) =>
            {
                var selected = session.DictationProviders.FirstOrDefault(item => item.Id == selectedProviderId);
                if (selected?.Ready == true && selected.Id != session.ActiveProviderId && selected.PreferredModelId is { } modelId)
                    await Select(selected.Id, modelId);
                else if (selected is not null) openPluginSettings(selected.PluginId);
            };
            var languageRow = SettingsRow.Require(content, "Language").Reset(pickers);
            SpokenLanguageEditor languages = null!;
            void ShowLanguage(string? error)
            {
                languageRow.Description = languages.Description;
                languageRow.Status = error ?? languages.Notice;
            }
            languages = new(session, "language", Loc.T("Dictation language"), () => selectedProviderId == session.ActiveProviderId, ShowLanguage);
            void RefreshLanguage() => languageRow.DispatcherQueue.TryEnqueue(() =>
            {
                if (!languageRow.IsLoaded) return;
                languages.Refresh(); ShowLanguage(null);
            });
            ViewSubscriptions.Attach(languageRow, () => { session.Models.Changed += RefreshLanguage; session.Changed += RefreshLanguage; RefreshLanguage(); },
                () => { session.Models.Changed -= RefreshLanguage; session.Changed -= RefreshLanguage; });
            languageRow.Set(Loc.T("Spoken language"), control: languages.Picker).Below(languages.Order); pickers.Add(languages.Picker);
            provider.SelectionChanged += _ => RefreshLanguage();
        }
    }
}
