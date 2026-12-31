using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Core.Models;

namespace TypeWhisper.WinUI;

internal sealed class MicrophonePriorityEditor : StackPanel
{
    private readonly LocalDictationSession _session;
    private readonly PriorityList _list;
    private readonly TextBlock _hint = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["MutedBrush"] };
    private readonly ChoicePicker _add = new();
    internal ChoicePicker AddPicker => _add;

    internal MicrophonePriorityEditor(LocalDictationSession session)
    {
        _session = session; Spacing = 8; Padding = new Thickness(0, 12, 0, 12);
        Children.Add(SettingsHelp.Label(Loc.T("Microphones"), Loc.T("Drag to prioritize or use the arrow buttons. The first available microphone wins; Windows default is the fallback.")));
        _list = new PriorityList(Loc.T("Microphone priority, highest priority first"), _ => Loc.T("Move microphone up"),
            _ => Loc.T("Move microphone down"), _ => Loc.T("Remove microphone from priority list"));
        _list.View.DragItemsStarting += (_, e) => { if (session.IsRecording) { e.Cancel = true; _hint.Text = Loc.T("Finish recording before reordering microphones."); } };
        _list.Changed += Save;
        Children.Add(_list.View);
        _add.Configure(Loc.T("Add microphone"), "microphone", Loc.T("Add microphone to priority list"));
        _add.SelectionChanged += id =>
        {
            var devices = session.GetMicrophones();
            var device = devices.FirstOrDefault(item => item.Id == id);
            if (device is not null && !session.MicrophonePriority.Any(item => item.Id == id))
            {
                var priority = session.MicrophonePriority.ToList();
                var added = new MicrophonePriorityItem(device.Id, device.Name);
                // A microphone whose endpoint ID changed takes over its saved entry and priority instead of being listed twice.
                if (Platform.MicrophoneFailure.ReplacedEntryIndex(priority, device, devices) is var replaced and >= 0) priority[replaced] = added;
                else priority.Add(added);
                var error = session.SetMicrophonePriority(priority);
                Refresh(); if (error is not null) _hint.Text = error;
            }
        };
        var addRow = new Grid { ColumnSpacing = 8 };
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _add.UseRowHeight();
        addRow.Children.Add(_add);
        var refresh = new HandCursorButton { Content = new FontIcon { Glyph = "\uE72C", FontSize = 16 }, Width = 36, Height = 36,
            Padding = new Thickness(8), Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        AutomationProperties.SetName(refresh, Loc.T("Refresh microphones")); ToolTipService.SetToolTip(refresh, Loc.T("Refresh microphones"));
        refresh.Click += (_, _) => Refresh(); Grid.SetColumn(refresh, 1); addRow.Children.Add(refresh);
        Children.Add(addRow); Children.Add(_hint);
        // While the app starts, the saved list can be read between building the page and showing it.
        ViewSubscriptions.Attach(this, () => { session.MicrophonesChanged += Refresh; Refresh(); },
            () => session.MicrophonesChanged -= Refresh);
        Refresh();
    }

    private void Save()
    {
        var error = _session.SetMicrophonePriority(_list.Items.Select(item => new MicrophonePriorityItem(item.Id, item.Name)).ToArray());
        Refresh();
        if (error is not null) _hint.Text = error;
    }

    internal void Refresh()
    {
        var priority = _session.MicrophonePriority;
        _list.SetItems(priority.Select(item => new PriorityItem(item.Id, item.Name)).ToArray());
        _list.View.Visibility = priority.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var devices = _session.GetMicrophones();
        _add.SetOptions(devices.Where(device => !priority.Any(item => item.Id == device.Id))
            .Select(device => new Choice(device.Id, device.Name, Platform.MicrophoneFailure.ReplacedEntryIndex(priority, device, devices) >= 0
                ? Loc.T("Update the saved entry for this microphone") : Loc.T("Add to priority list"))).ToArray(), "", priority.Count == 0 ? Loc.T("System default · add microphone…") : Loc.T("Add microphone…"));
        var missing = priority.Where(item => !devices.Any(device => Platform.MicrophoneFailure.IsSameMicrophone(device, item))).Select(item => item.Name).ToArray();
        _hint.Text = _session.MicrophoneNotice() is { } notice ? notice
            : missing.Length > 0 ? Loc.T("Disconnected (kept in priority list): {0}", string.Join(", ", missing))
            : priority.Count == 0 ? Loc.T("Uses Windows default until you add a microphone.") : "";
        _hint.Visibility = _hint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
