using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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

    /// <summary>The user switched the animations of Windows on or off. Raised on any thread.</summary>
    internal static event Action? MotionChanged;

    static Look() => Settings.AnimationsEnabledChanged += (_, _) => MotionChanged?.Invoke();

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

    /// <summary>What a control stands at, such as the microphone in use. Narrator reads the help text, but never the item status.</summary>
    internal static void SetStatus(FrameworkElement control, string text)
    {
        AutomationProperties.SetItemStatus(control, text); AutomationProperties.SetHelpText(control, text);
    }

    /// <summary>One of several choices that stand side by side. The name says which one is chosen, because Narrator does not read the item status.</summary>
    internal static void SetChosen(FrameworkElement control, string name, bool chosen)
    {
        AutomationProperties.SetName(control, chosen ? Loc.T("{0}, selected", name) : name);
        AutomationProperties.SetItemStatus(control, chosen ? Loc.T("Selected") : Loc.T("Not selected"));
    }

    /// <summary>Lets Narrator read a text that changed while the user works elsewhere on the page.</summary>
    internal static void Announce(FrameworkElement element) =>
        (FrameworkElementAutomationPeer.FromElement(element) ?? FrameworkElementAutomationPeer.CreatePeerForElement(element))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);

    /// <summary>Lets Narrator read this text whenever it changes and is shown.</summary>
    /// <param name="opensWindow">Whether its window can open to say this. Screen readers hear nothing from a window that
    /// was only just made, so what it says then is read a moment later.</param>
    internal static void AnnounceChanges(TextBlock text, bool opensWindow = false)
    {
        var waiting = false;
        void Read() { if (text.IsLoaded && text.Text.Length > 0 && text.Visibility == Visibility.Visible) Announce(text); }
        if (opensWindow) text.Loaded += async (_, _) => { await Task.Delay(500); opensWindow = false; Read(); };
        text.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
        {
            if (waiting || text.Text.Length == 0) return;
            // Some are shown only after they got their text.
            waiting = true;
            text.DispatcherQueue.Enqueue(() =>
            {
                waiting = false;
                if (!opensWindow) Read();
            });
        });
    }

    private static object Resource(string key) => Application.Current.Resources[key];

    /// <summary>Whether the element with the keyboard focus is in this part of the window.</summary>
    internal static bool HasFocus(UIElement part)
    {
        if (part.XamlRoot is not { } root) return false;
        for (var focused = FocusManager.GetFocusedElement(root) as DependencyObject; focused is not null; focused = VisualTreeHelper.GetParent(focused))
            if (ReferenceEquals(focused, part)) return true;
        return false;
    }

    /// <summary>Shows a bar only while one of its parts is visible.</summary>
    internal static void CollapseWhenEmpty(FrameworkElement bar, params UIElement[] parts)
    {
        foreach (var part in parts) part.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Update());
        Update();

        void Update() => bar.Visibility = parts.Any(part => part.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
    }
}
