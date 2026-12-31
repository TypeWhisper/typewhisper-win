using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The devices of the two sources. Their names on the card open the list to choose from, also while a recording runs.
public sealed partial class RecorderView
{
    // Stands for the microphone of dictations, which is saved as no choice at all.
    private const string DictationMicrophone = "dictation";
    // The microphone a recording would open, once Windows said which one that is.
    private (string? Name, string? InsteadOf)? _microphoneFound;
    private int _microphoneSearch;
    private bool _choosingDevice;

    // Which microphone a recording would open. Asking Windows takes a moment; nothing is opened for it.
    private void FindMicrophone()
    {
        if (!_presented || _session is not { } session || _recorderPreferences?.Current.MicrophoneEnabled != true) return;
        var search = ++_microphoneSearch;
        _ = Task.Run(() =>
        {
            try
            {
                var found = ((string?, string?))("CABLE Output (VB-Audio Virtual Cable)", null);
                DispatcherQueue.Enqueue(() => { if (search != _microphoneSearch || _microphoneFound == found) return; _microphoneFound = found; Refresh(); });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.microphone.failed", ex); }
        });
    }

    private async Task ChooseOutputAsync(FrameworkElement place, bool keyboard)
    {
        if (_recorderPreferences is not { } preferences || _session is not { } session) return;
        if (await ListAsync(session.GetRecorderOutputDevices) is not { } outputs) return;
        var found = outputs.Devices.Where(device => !string.IsNullOrWhiteSpace(device.Id)).DistinctBy(device => device.Id).ToArray();
        var id = preferences.Current.OutputDeviceId ?? "";
        List<Choice> choices = [new("", Loc.T("As in Windows"), found.FirstOrDefault(device => device.Id == outputs.Default)?.Name ?? ""),
            .. found.Select(device => new Choice(device.Id!, device.Name, ""))];
        if (choices.All(choice => choice.Id != id)) choices.Add(new(id, preferences.Current.OutputDeviceName ?? Loc.T("Saved device"), Loc.T("Not connected")));
        Offer(place, keyboard, Loc.T("Computer sound from"), "speaker", choices, id, chosen => preferences.Current with
        {
            OutputDeviceId = chosen.Id.Length == 0 ? null : chosen.Id,
            OutputDeviceName = chosen.Id.Length == 0 ? null : chosen.Label
        });
    }

    private async Task ChooseMicrophoneAsync(FrameworkElement place, bool keyboard)
    {
        if (_recorderPreferences is not { } preferences || _session is not { } session) return;
        if (await ListAsync(session.GetMicrophones) is not { } found) return;
        var dictation = session.DictationMicrophones;
        // Dictations that follow Windows make both the same.
        var id = preferences.Current.MicrophoneId ?? (dictation.Count == 0 ? RecorderPreferences.WindowsMicrophone : DictationMicrophone);
        List<Choice> choices = [new(RecorderPreferences.WindowsMicrophone, Loc.T("As in Windows"), found.FirstOrDefault(device => device.IsDefault)?.Name ?? "")];
        if (dictation.Count > 0) choices.Add(new(DictationMicrophone, Loc.T("As for dictation"), session.ActiveMicrophone?.Name ?? dictation[0].Name));
        choices.AddRange(found.DistinctBy(device => device.Id).Select(device => new Choice(device.Id, device.Name, "")));
        if (choices.All(choice => choice.Id != id))
        {
            // The same device can be back under another ID.
            var name = preferences.Current.MicrophoneName ?? id;
            if (Platform.MicrophoneFailure.ResolvePriorityDevice(new(id, name), found) is { } renamed) id = renamed.Id;
            else choices.Add(new(id, name, Loc.T("Not connected")));
        }
        Offer(place, keyboard, Loc.T("Microphone for recordings"), "microphone", choices, id, chosen => preferences.Current with
        {
            MicrophoneId = chosen.Id == DictationMicrophone ? null : chosen.Id,
            MicrophoneName = chosen.Id is DictationMicrophone or RecorderPreferences.WindowsMicrophone ? null : chosen.Label
        });
    }

    // Windows can take a moment to list its devices, and a second click must not open a second list.
    private async Task<T?> ListAsync<T>(Func<T> list) where T : class
    {
        if (_choosingDevice) return null;
        _choosingDevice = true;
        try { return await Task.Run(list); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("recorder.devices.failed", ex);
            Notify(Loc.T("Audio devices could not be listed. Your saved selection is unchanged."));
            return null;
        }
        finally { _choosingDevice = false; }
    }

    private void Offer(FrameworkElement place, bool keyboard, string heading, string icon, IReadOnlyList<Choice> choices, string id, Func<Choice, RecorderPreferences> with)
    {
        if (_libraryClosing || !_presented || !place.IsLoaded || _recorderPreferences is not { } preferences) return;
        var picker = new ChoicePicker { ListWidth = 340 };
        picker.Configure(heading, icon, heading);
        picker.SetOptions(choices, id);
        picker.SelectionChanged += chosen =>
        {
            if (preferences.Save(with(choices.First(choice => choice.Id == chosen))) is { } error) Notify(error);
            _microphoneFound = null;
            FindMicrophone();
            Refresh();
        };
        picker.OpenAt(place, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft }, keyboard);
    }
}
