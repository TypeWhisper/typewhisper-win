using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// Settings page layout, row tags and search index. Generic rows write only to the in-memory values dictionary;
// ConfigureLiveSettings replaces most of them with saved controls, and shortcut rows commit through the delegates passed to Render.
internal static partial class SettingsCatalog
{
    private static TextBlock Label(string text, double size = 13, bool muted = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)Application.Current.Resources[muted ? "MutedBrush" : "TextBrush"]
    };

    internal static IEnumerable<(string Key, string Label, string Value)> ShortcutBindings(Dictionary<string, string> values) =>
        ShortcutFields().Select(field => (field.Key, field.Label, values.GetValueOrDefault(field.Key, field.Value)));

    // The host's shortcut rows and one per module hotkey action, unassigned by default.
    private static IEnumerable<Field> ShortcutFields() => Fields.Where(field => field.Key.Contains("Hotkey", StringComparison.Ordinal))
        .Select(field => field.Key == "MainDictationHotkeys" ? field with { Value = LocalDictationSession.DefaultShortcut } : field).Concat(ModuleShortcutFields());

    private static IEnumerable<Field> ModuleShortcutFields() => HostModules.ActiveCatalog.HotkeyActions
        .Select(action => new Field("Shortcuts", ModuleHotkeys.SettingsKey(action.Id), action.Title, "", action.Subtitle ?? ""));

    /// <summary>Lets the user change the keys of the main shortcut, without its name.</summary>
    internal static ShortcutRecorder MainShortcut(Dictionary<string, string> values, Func<string, string?> commit) => new("MainDictationHotkeys", Loc.T("Main dictation"),
        LocalDictationSession.DefaultShortcut, values, () => ShortcutBindings(values), commit, compact: true);

    internal static void Render(string category, StackPanel target, Dictionary<string, string> values, List<ChoicePicker> pickers, Action? refresh = null, Func<string, string, string?>? commitShortcut = null)
    {
        target.Children.Clear();
        // Filled by their live settings.
        if (category is "Audio" or "Advanced" or "Files & recovery" or SettingsPlaces.Memory) return;
        if (category == "Premium")
        {
            target.Children.Add(new PremiumView(pickers));
            return;
        }
        if (category == "Account & about")
        {
            target.Children.Add(new AccountView(values, pickers));
            return;
        }

        if (category == "Shortcuts")
        {
            var guide = Label(Loc.T("Your actions, your keys. Add alternatives with + or click a key to change it."), 13, true);
            ToolTipService.SetToolTip(guide, Loc.T("Main dictation and cancel processing shortcuts are global and saved automatically. Cancel processing requires a main key and cancels final dictation processing or an active selected-text workflow. Configure selected-text shortcuts in Workflows. Disabled actions here are unavailable."));
            target.Children.Add(guide);
            var list = new StackPanel { Spacing = 24 };
            List<(string Title, string[] Keys)> groups =
            [
                (Loc.T("Dictation"), ["MainDictationHotkeys", "CancelProcessingHotkeys", "PushToTalkHotkey", "ToggleOnlyHotkeys", "HoldOnlyHotkeys"]),
                (Loc.T("Recent transcriptions"), ["RecentTranscriptionsHotkeys", "CopyLastTranscriptionHotkeys", "PasteLastTranscriptionHotkeys", "ReadLastTranscriptionHotkeys"]),
                (Loc.T("Workflow palette"), ["WorkflowPaletteHotkeys"]),
                (Loc.T("Recorder"), ["RecorderToggleHotkeys"])
            ];
            // Module actions follow, grouped by their group in the order they first appear.
            foreach (var group in HostModules.ActiveCatalog.HotkeyActions.GroupBy(action => string.IsNullOrWhiteSpace(action.Group) ? Loc.T("More actions") : action.Group!))
                groups.Add((group.Key, group.Select(action => ModuleHotkeys.SettingsKey(action.Id)).ToArray()));
            var shortcutFields = ShortcutFields().ToArray();
            foreach (var group in groups)
            {
                var section = new StackPanel { Spacing = 10 };
                var heading = Label(group.Title, 14);
                heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                AutomationProperties.SetHeadingLevel(heading, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
                section.Children.Add(heading);
                var rows = new StackPanel();
                foreach (var key in group.Keys)
                {
                    if (rows.Children.Count > 0) rows.Children.Add(new Border
                    {
                        Height = 1, Margin = new Thickness(16, 0, 16, 0),
                        Background = (Brush)Application.Current.Resources["HairlineBrush"]
                    });
                    var field = shortcutFields.Single(f => f.Key == key);
                    // Preserve field tags so search results still scroll to the exact action.
                    var item = new StackPanel { Tag = field.Key };
                    Func<string, string?>? commit = commitShortcut is null ? null : value => commitShortcut(field.Key, value);
                    item.Children.Add(new ShortcutRecorder(field.Key, field.Label, field.Value, values,
                        () => shortcutFields.Select(f => (f.Key, f.Label, values.GetValueOrDefault(f.Key, f.Value))), commit, field.Hint) { IsEnabled = commit is not null });
                    rows.Children.Add(item);
                }
                section.Children.Add(new Border
                {
                    Child = rows, Padding = new Thickness(2), CornerRadius = new CornerRadius(12),
                    Background = (Brush)Application.Current.Resources["SurfaceBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"], BorderThickness = new Thickness(1)
                });
                list.Children.Add(section);
                // How the shortcuts for dictation work comes right after them.
                if (list.Children.Count > 1) continue;
                var behavior = new SettingsCard();
                RenderFields(Fields.Where(field => field.Key is "Mode" or "CancellationBehavior"), behavior, values, pickers, refresh);
                section.Children.Add(behavior);
            }
            target.Children.Add(list);
            return;
        }
        if (category == "Dictation")
        {
            RenderDictation(target, values, pickers);
            return;
        }
        var card = new SettingsCard();
        target.Children.Add(card);
        RenderFields(Fields.Where(f => f.Category == category), card, values, pickers, refresh);
    }

    // These rows continue the card that holds the Appearance page's switches.
    internal static void RenderLiveTextOptions(StackPanel target, Dictionary<string, string> values, List<ChoicePicker> pickers)
    {
        RenderFields(Fields.Where(f => f.Category == "Live text" && f.Key != "OnlineAsrBatchLiveTranscriptionEnabled"), target, values, pickers, null);
        foreach (var row in target.Children.OfType<SettingsRow>()) row.Divider = true;
    }

    private static void RenderFields(IEnumerable<Field> fields, Panel target, Dictionary<string, string> values, List<ChoicePicker> pickers, Action? refresh)
    {
        foreach (var field in fields)
        {
            var value = values.GetValueOrDefault(field.Key, field.Value);
            var row = new SettingsRow(field.Key);
            if (field.Choices is ["Off", "On"])
            {
                var toggle = AppToggleSwitch.Create(value == "On");
                toggle.Toggled += (_, _) =>
                {
                    values[field.Key] = toggle.IsOn ? "On" : "Off";
                    refresh?.Invoke();
                };
                AutomationProperties.SetName(toggle, field.Label);
                AutomationProperties.SetHelpText(toggle, field.Hint);
                AutomationProperties.SetAutomationId(toggle, field.Key);
                row.Set(field.Label, field.Hint, toggle);
            }
            else if (field.Choices is not null)
            {
                var picker = new ChoicePicker { Tag = field.Key };
                picker.Configure(field.Label, ChoiceIcon(field), field.Label);
                AutomationProperties.SetAutomationId(picker, field.Key);
                picker.SetOptions(field.Choices.Select(v => new Choice(v, Loc.T(v), Loc.T("Session-only setting"))).ToArray(), value);
                picker.SelectionChanged += selected =>
                {
                    values[field.Key] = selected;
                    if (field.Category == "Dictation") refresh?.Invoke();
                };
                pickers.Add(picker);
                row.Set(field.Label, field.Hint, picker);
            }
            else
            {
                var input = new TextBox { Text = value, MinHeight = 36, Style = (Style)Application.Current.Resources["SearchTextBoxStyle"] };
                AutomationProperties.SetName(input, field.Label);
                AutomationProperties.SetHelpText(input, field.Hint);
                AutomationProperties.SetAutomationId(input, field.Key);
                input.TextChanged += (_, _) => values[field.Key] = input.Text;
                row.Set(field.Label, field.Hint, (FrameworkElement?)null);
                row.Below(new Border { Background = (Brush)Application.Current.Resources["InkBrush"], BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"], BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Child = input });
            }
            target.Children.Add(row);
        }
    }
}
