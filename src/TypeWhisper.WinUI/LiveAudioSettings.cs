using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NAudio.CoreAudioApi;

namespace TypeWhisper.WinUI;

internal sealed class LiveAudioSettings(LocalDictationSession session)
{
    // Asking Windows for its outputs holds up the page, so it shows the last answer and looks again in the background.
    private static IReadOnlyList<Choice>? _outputs;

    internal void Render(StackPanel content, List<ChoicePicker> pickers)
    {
        content.Children.Clear();
        var input = new SettingsCard();
        // The HTTP API can change these settings while the page is open; show the saved values again.
        void Rerender() => input.DispatcherQueue.TryEnqueue(() =>
        {
            if (!input.IsLoaded) return;
            pickers.Clear();
            Render(content, pickers);
        });
        input.Loaded += (_, _) => session.AudioSettingsChanged += Rerender;
        input.Unloaded += (_, _) => session.AudioSettingsChanged -= Rerender;
        var microphones = new MicrophonePriorityEditor(session) { Tag = "MicrophonePriorityList" };
        input.Add(microphones);
        input.Add(new MicrophoneTestControl(session));
        content.Children.Add(input);
        pickers.Add(microphones.AddPicker);
        var output = new SettingsCard();
        content.Children.Add(output);
        var preferences = session.AudioPreferences;
        AddToggle("WhisperModeEnabled", Loc.T("Whisper mode"), Loc.T("Boost quiet speech automatically."), preferences.WhisperModeEnabled,
            value => session.AudioPreferences with { WhisperModeEnabled = value }, input,
            Loc.T("Automatically raises quiet microphone input before transcription. Helps with low-gain microphones, but very noisy rooms may sound louder too."));
        AddToggle("MicrophonePrerollEnabled", Loc.T("Microphone pre-roll"), Loc.T("Keeps the microphone on between dictations and holds the last half-second in memory to preserve the first word. Off while locked, asleep, or using Remote Desktop."), preferences.MicrophonePrerollEnabled,
            value => session.AudioPreferences with { MicrophonePrerollEnabled = value }, input);
        input.Add(new SettingsRow("TranscribeShortQuietClipsAggressively"));
        LiveShortClipSettings.Configure(input, session);
        // A saved device needs its name right away; the default output does not.
        var devices = _outputs ??= string.IsNullOrEmpty(preferences.OutputDeviceId) ? [DefaultOutput()] : OutputDevices();

        var showOutputs = AddPicker(null, Loc.T("Audio output"), Loc.T("One output for feedback sounds, spoken feedback and volume reduction."), devices,
            preferences.OutputDeviceId ?? "", id => session.AudioPreferences with { OutputDeviceId = id });
        _ = LookForOutputsAsync();
        AddToggle("SoundFeedbackEnabled", Loc.T("Sound feedback"), Loc.T("Play a short sound when recording starts or stops."), preferences.SoundFeedbackEnabled,
            value => session.AudioPreferences with { SoundFeedbackEnabled = value });
        AddToggle("AudioDuckingEnabled", Loc.T("Lower audio while recording"), Loc.T("Lower other apps on the selected output, then restore them after recording. TypeWhisper sounds keep their volume."), preferences.AudioDuckingEnabled,
            value => session.AudioPreferences with { AudioDuckingEnabled = value });
        var level = (int)Math.Round(preferences.AudioDuckingLevel * 100);
        // An API-set level outside the presets is listed instead of being shown as unavailable.
        var levels = new[] { 0, 10, 20, 30, 50, 75, 100 }.Append(level).Distinct().Order().Select(percent => new Choice(percent.ToString(), percent == 0 ? Loc.T("Muted") : $"{percent}%", Loc.T("Of each app's current volume"))).ToArray();
        AddPicker("AudioDuckingLevel", Loc.T("Recording volume"), Loc.T("0% silences other apps. Your own volume changes during recording are preserved."), levels,
            level.ToString(), id => session.AudioPreferences with { AudioDuckingLevel = int.Parse(id) / 100f });
        AddToggle("PauseMediaDuringRecording", Loc.T("Pause media during recording"), Loc.T("Send the media Play/Pause key at start and stop, as in the previous app. Use while media is playing; paused media may start."), preferences.PauseMediaDuringRecording,
            value => session.AudioPreferences with { PauseMediaDuringRecording = value });
        AddToggle("SilenceAutoStopEnabled", Loc.T("Stop after silence"), Loc.T("Finish and transcribe after a quiet pause, including silence at the start. Waits while shortcut modifiers are held. Background noise may delay stopping."), preferences.SilenceAutoStopEnabled,
            value => session.AudioPreferences with { SilenceAutoStopEnabled = value });
        var timeouts = new[] { 3, 5, 10, 15, 30 }.Append(preferences.SilenceAutoStopSeconds).Distinct().Order()
            .Select(seconds => new Choice(seconds.ToString(), Loc.T("{0} seconds", seconds), Loc.T("Continuous silence before finishing"))).ToArray();
        AddPicker("SilenceAutoStopSeconds", Loc.T("Silence timeout"), Loc.T("Used when Stop after silence is enabled. Changes apply to the next recording."), timeouts,
            preferences.SilenceAutoStopSeconds.ToString(), id => session.AudioPreferences with { SilenceAutoStopSeconds = int.Parse(id) });

        async Task LookForOutputsAsync()
        {
            var found = await Task.Run(OutputDevices);
            if (found.SequenceEqual(devices)) return;
            _outputs = found;
            showOutputs(found);
        }

        // Keys are the settings search keys, so search results and --page deep links find the rows.
        void AddToggle(string? key, string title, string hint, bool value, Func<bool, DictationAudioPreferences> next, SettingsCard? card = null, string help = "")
        {
            var toggle = AppToggleSwitch.Create(value);
            AutomationProperties.SetName(toggle, title); AutomationProperties.SetHelpText(toggle, hint);
            var row = help.Length > 0 ? new SettingsRow(key).Set(title, hint, help, toggle) : new SettingsRow(key).Set(title, hint, toggle);
            row.Status = session.AudioPreferencesError ?? "";
            var restoring = false;
            toggle.Toggled += (_, _) =>
            {
                if (restoring) return;
                var error = session.SaveAudioPreferences(next(toggle.IsOn));
                row.Status = error ?? "";
                if (error is not null) { restoring = true; toggle.IsOn = !toggle.IsOn; restoring = false; }
            };
            (card ?? output).Children.Add(row);
        }
        Action<IReadOnlyList<Choice>> AddPicker(string? key, string title, string hint, IReadOnlyList<Choice> options, string selected, Func<string, DictationAudioPreferences> next)
        {
            var picker = new ChoicePicker();
            picker.Configure(title, "speaker", title);
            var saved = selected;
            var choices = options;
            Show(options);
            var row = new SettingsRow(key).Set(title, hint, picker);
            picker.SelectionChanged += id =>
            {
                var error = session.SaveAudioPreferences(next(id));
                row.Status = error ?? "";
                if (error is not null) picker.SetOptions(choices, saved);
                else saved = id;
            };
            output.Children.Add(row); pickers.Add(picker);
            return Show;

            void Show(IReadOnlyList<Choice> all)
            {
                choices = all.Any(option => option.Id == saved) ? all : all.Concat([new Choice(saved, Loc.T("Saved device · unavailable"), Loc.T("Reconnect the device or select another output"))]).ToArray();
                picker.SetOptions(choices, saved);
            }
        }
    }

    private static Choice DefaultOutput() => new("", Loc.T("System default"), Loc.T("Windows default output"));

    private static IReadOnlyList<Choice> OutputDevices()
    {
        var choices = new List<Choice> { DefaultOutput() };
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var outputs = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var device in outputs)
                using (device) choices.Add(new(device.ID, device.FriendlyName, Loc.T("Audio output")));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppDiagnostics.Write("audio.outputs.failed", ex); }
        return choices;
    }
}
