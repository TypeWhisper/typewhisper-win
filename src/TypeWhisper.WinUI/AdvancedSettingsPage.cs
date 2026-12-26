using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// The page for developers: titled sections, each in one card. Row tags match the settings search keys so a search result
// scrolls to its row.
internal static class AdvancedSettingsPage
{
    internal static void RenderMemory(StackPanel content, List<ChoicePicker> pickers, LocalDictationSession session)
    {
        content.Children.Clear(); pickers.Clear();
        LiveModelMemorySettings.Configure(Section(content, Loc.T("Memory"), new SettingsRow("ModelAutoUnloadSeconds")), pickers, session);
        Section(content, Loc.T("Reading aloud"), new SystemVoiceSettingsControl(session, pickers));
    }

    internal static void Render(StackPanel content, List<ChoicePicker> pickers, LocalDictationSession session, WinUIHttpApi api)
    {
        content.Children.Clear(); pickers.Clear();
        Section(content, Loc.T("API server"), new HttpApiSettingsView(api));
        Section(content, Loc.T("Command line tool"), new CliSettingsView());
        Section(content, Loc.T("Integrations"), new IntegrationsSettingsView());
        Section(content, Loc.T("Managed settings"), new ManagedPolicyView());
        Section(content, Loc.T("Support diagnostics"), new DiagnosticsSettingsView(session, api));
        foreach (var card in SettingsCard.ModuleSections(TypeWhisper.ModuleKit.ModuleSettingsPage.Advanced)) content.Children.Add(card);
    }

    private static SettingsCard Section(StackPanel page, string heading, params UIElement[] rows)
    {
        var card = new SettingsCard(heading);
        foreach (var row in rows) card.Add(row);
        page.Children.Add(card);
        return card;
    }
}
