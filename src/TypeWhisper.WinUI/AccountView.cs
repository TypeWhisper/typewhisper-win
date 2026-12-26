using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// About information reflects this build; Premium owns access state.
internal sealed class AccountView : UserControl
{
    internal const string WhatsNewSettingKey = SettingsCatalog.WhatsNewKey;
    internal Func<string?>? OpenWhatsNew { get; set; }
    internal Action? OpenPremium { get; set; }
    // LiveApplicationUpdateSettings fills this with the update cards.
    internal StackPanel UpdatePanel { get; } = new() { Spacing = 20 };
    internal AccountView(Dictionary<string, string> values, List<ChoicePicker> pickers)
    {
        var body = new StackPanel { Spacing = 20 };
        Content = body;
        var identity = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        identity.Children.Add(new LogoBars(56, Look.Color("AccentBrush")) { HorizontalAlignment = HorizontalAlignment.Center });
        identity.Children.Add(Copy("TypeWhisper", 26, center: true));
        identity.Children.Add(Copy("Windows", 13, true, true));
        identity.Children.Add(Copy(Loc.T("Speak naturally. Keep your flow."), 14, true, true));
        var news = new HandCursorButton
        {
            Tag = WhatsNewSettingKey, Content = Loc.T("What's new in TypeWhisper"),
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0)
        };
        var newsStatus = Copy("", 12, true, true);
        newsStatus.Visibility = Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(newsStatus,
            Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        news.Click += (_, _) =>
        {
            newsStatus.Text = OpenWhatsNew?.Invoke() ?? "";
            newsStatus.Visibility = newsStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        };
        identity.Children.Add(news); identity.Children.Add(newsStatus);
        body.Children.Add(identity);

        var licenses = new SettingsCard();
        var premium = new LinkRow(new IconTile("diamond"), Loc.T("Premium and licenses"));
        premium.State(Loc.T("Activate and manage your license"));
        premium.Click += (_, _) => OpenPremium?.Invoke();
        licenses.Add(premium);
        body.Children.Add(licenses);
        body.Children.Add(UpdatePanel);
    }

    private static Brush Brush(string name) => (Brush)Application.Current.Resources[name];
    private static TextBlock Copy(string text, double size, bool muted = false, bool center = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        TextAlignment = center ? TextAlignment.Center : TextAlignment.Left,
        Foreground = Brush(muted ? "MutedBrush" : "TextBrush"),
        FontWeight = size >= 16 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
    };
}
