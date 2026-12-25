using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// The shared colors, sizes and text styles of App.xaml for pages built in code.
internal static class Look
{
    private static readonly global::Windows.UI.ViewManagement.UISettings Settings = new();

    internal static double TitleSize => (double)Resource("TitleSize");
    internal static double HeadingSize => (double)Resource("HeadingSize");
    internal static double BodySize => (double)Resource("BodySize");
    internal static double CaptionSize => (double)Resource("CaptionSize");
    internal static CornerRadius CardRadius => (CornerRadius)Resource("CardRadius");
    internal static CornerRadius ControlRadius => (CornerRadius)Resource("ControlRadius");
    internal static CornerRadius TileRadius => (CornerRadius)Resource("TileRadius");
    internal static CornerRadius SheetRadius => (CornerRadius)Resource("SheetRadius");

    /// <summary>Whether Windows shows animations. Without them everything takes its final place at once.</summary>
    internal static bool Motion => Settings.AnimationsEnabled;

    internal static bool HighContrast => new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;

    internal static Brush Brush(string key) => (Brush)Resource(key);
    internal static global::Windows.UI.Color Color(string key) => ((SolidColorBrush)Resource(key)).Color;
    internal static Style Style(string key) => (Style)Resource(key);

    internal static TextBlock Text(string text, string brush = "TextBrush") => Text(text, BodySize, brush);

    internal static TextBlock Text(string text, double size, string brush = "TextBrush") => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Foreground = Brush(brush)
    };

    internal static TextBlock Caption(string text, string brush = "MutedBrush") => Text(text, CaptionSize, brush);

    internal static TextBlock Title(string text, double? size = null, string brush = "TextBrush")
    {
        var title = Text(text, size ?? TitleSize, brush);
        title.FontFamily = (FontFamily)Resource("DisplayFont");
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
        return title;
    }

    internal static HandCursorButton Button(string text, string style, Action? click = null)
    {
        var button = new HandCursorButton { Content = text, Style = Style(style) };
        if (click is not null) button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Lets Narrator read a text that changed while the user works elsewhere on the page.</summary>
    internal static void Announce(FrameworkElement element) =>
        (FrameworkElementAutomationPeer.FromElement(element) ?? FrameworkElementAutomationPeer.CreatePeerForElement(element))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    private static object Resource(string key) => Application.Current.Resources[key];
}
