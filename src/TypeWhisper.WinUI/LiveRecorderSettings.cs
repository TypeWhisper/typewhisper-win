using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal static class LiveRecorderSettings
{
    private static IReadOnlyList<Choice>? _outputs;

    private static Choice DefaultOutput() => new("", Loc.T("System default"), Loc.T("Windows default audio output"));

    internal static void Configure(string category, StackPanel parent, List<ChoicePicker> pickers,
        RecorderPreferencesStore preferences, Func<IReadOnlyList<SystemAudioOutputDevice>> getDevices, LocalDictationSession session)
    {
        if (category != "Recorder") return;
        parent.Children.Clear();
        // The catalog parent is reused between categories; this child owns exactly this binding's events.
        var content = new StackPanel { Spacing = 20 };
        parent.Children.Add(content);
        pickers.Clear();
        var card = new SettingsCard();
        content.Children.Add(card);
        var device = new ChoicePicker();
        device.Configure(Loc.T("System audio device"), "speaker", Loc.T("Recorder system audio device"));
        device.Width = 220; device.UseRowHeight();
        pickers.Add(device);
        var refreshDevices = new HandCursorButton { Content = new FontIcon { Glyph = "\uE72C", FontSize = 16 }, Width = 36, Height = 36,
            Padding = new Thickness(8), Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        AutomationProperties.SetName(refreshDevices, Loc.T("Refresh devices")); ToolTipService.SetToolTip(refreshDevices, Loc.T("Refresh devices"));
        var deviceControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        deviceControls.Children.Add(device); deviceControls.Children.Add(refreshDevices);
        var deviceRow = new SettingsRow("RecorderSystemAudioDeviceId").Set(Loc.T("System audio device"),
            Loc.T("The microphone uses the priority list under Sound and silence. This output selection controls which system audio is recorded, independently of feedback sounds."), deviceControls);
        var transcribe = AppToggleSwitch.Create(false);
        AutomationProperties.SetName(transcribe, Loc.T("Transcribe after stopping"));
        var transcribeRow = new SettingsRow("RecorderTranscribeAfterStopping");
        card.Children.Add(transcribeRow);
        card.Children.Add(deviceRow);
        card.Children.Add(new SettingsRow(SettingsPlaces.RecorderFormat).Set(Loc.T("Audio format: WAV · 16 kHz mono"), Loc.T("Tracks: Mixed · microphone ducking off"),
            Loc.T("Recordings are saved on this PC.")));
        var refreshing = false;
        var subscribed = false;
        // Asking Windows for its outputs holds up the page, so the last answer stands until the new one is there.
        var known = _outputs is not null;
        var choices = _outputs ?? [DefaultOutput()];
        string? deviceError = null;
        var asked = 0;

        void RefreshSelection()
        {
            refreshing = true;
            var current = preferences.Current;
            var id = current.OutputDeviceId ?? "";
            var service = session.TranscriptionService;
            // A service the user said no to gets nothing, so the switch is off for it. Turning it on asks again.
            transcribe.IsOn = current.TranscribeAfterStopping && !(service is { } refused && current.AskedService == refused.Id && !current.ServiceAllowed);
            transcribeRow.Set(Loc.T("Transcribe after stopping"), !transcribe.IsOn ? Loc.T("Recordings stay without text") : service is { } cloud ? Loc.T("The sound is sent to {0}", cloud.Name)
                : session.IsReady ? Loc.T("With {0}, on this PC", session.ActiveModelName) : Loc.T("No model is ready"), transcribe);
            var available = choices.Any(choice => choice.Id == id);
            if (!available && !known) { device.SetOptions(choices, id, "…"); refreshing = false; return; }
            var options = available ? choices : choices.Concat([new Choice(id,
                Loc.T("Saved device · unavailable"), Loc.T("Reconnect it or choose another device. No automatic fallback."))]).ToArray();
            device.SetOptions(options, id);
            deviceRow.Status = preferences.Error ?? deviceError ?? (!available
                ? Loc.T("The saved output is unavailable. Reconnect it or choose another output before recording system audio.")
                : "");
            refreshing = false;
        }
        async void RefreshDevices()
        {
            var turn = ++asked;
            string? error = null;
            var found = await Task.Run(() =>
            {
                var outputs = new List<Choice> { DefaultOutput() };
                try
                {
                    outputs.AddRange(getDevices().Where(item => !string.IsNullOrWhiteSpace(item.Id))
                        .DistinctBy(item => item.Id).Select(item => new Choice(item.Id!, item.Name, Loc.T("System audio capture source"))));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { error = Loc.T("Audio devices could not be listed. Your saved selection is unchanged."); }
                return outputs;
            });
            // Windows can answer an earlier question last.
            if (turn != asked) return;
            deviceError = error;
            // What could be listed before stays, so an output that is still there does not show as unavailable.
            if (error is null) choices = _outputs = found;
            else if (!known) choices = found;
            known = true;
            RefreshSelection();
        }
        void OnPreferencesChanged()
        {
            if (content.DispatcherQueue.HasThreadAccess) RefreshSelection();
            else content.DispatcherQueue.Enqueue(() => { if (content.IsLoaded) RefreshSelection(); });
        }
        device.SelectionChanged += id => { if (!refreshing) { preferences.Save(preferences.Current with { OutputDeviceId = id }); RefreshSelection(); } };
        transcribe.Toggled += (_, _) =>
        {
            if (refreshing) return;
            var current = preferences.Current;
            preferences.Save(current with
            {
                TranscribeAfterStopping = transcribe.IsOn,
                AskedService = transcribe.IsOn && !current.ServiceAllowed ? null : current.AskedService
            });
            RefreshSelection();
        };
        refreshDevices.Click += (_, _) => RefreshDevices();
        void Attach()
        {
            if (!subscribed) { preferences.Changed += OnPreferencesChanged; subscribed = true; }
            RefreshSelection();
            RefreshDevices();
        }
        content.Loaded += (_, _) => Attach();
        content.Unloaded += (_, _) => { preferences.Changed -= OnPreferencesChanged; subscribed = false; };
        if (content.IsLoaded) Attach(); else RefreshSelection();

    }
}
