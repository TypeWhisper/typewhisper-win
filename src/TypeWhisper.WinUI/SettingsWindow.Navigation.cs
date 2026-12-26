using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

/// <summary>What the sidebar says about the app besides the names of the pages.</summary>
internal sealed record NavigationStatus(ReadinessView Readiness, (string Text, bool Problem) Model, string Shortcut,
    (string Text, bool Problem) Microphone, string Plugins, string Premium, string App);

// The sidebar: the blue card, search and the pages by topic.
public sealed partial class SettingsWindow
{
    private readonly SettingsNavigation _navigation = new();
    private ReadinessCard _readiness = null!;
    private Thickness _workspaceMargin;
    private double _workspaceWidth;

    /// <summary>Raised when the user presses the button on the blue card, with the step that is missing.</summary>
    internal event Action<TypeWhisper.Presentation.DictationReadiness>? ReadinessRequested;

    private void BuildSidebar(Func<float> level)
    {
        _readiness = new ReadinessCard(level);
        _readiness.Requested += state => ReadinessRequested?.Invoke(state);
        ReadinessHost.Child = _readiness;
        _workspaceMargin = WorkspaceHost.Margin; _workspaceWidth = WorkspaceHost.MaxWidth;
        _navigation.Requested += category => ShowCategory(category);
        SidebarScroll.Content = _navigation;
        SidebarScroll.ViewChanged += (_, _) => FadeSidebar();
        SidebarScroll.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (_, _) => FadeSidebar());
        // An entry that gets the focus stops above the faded edge.
        _navigation.BringIntoViewRequested += (_, e) => e.TargetRect = e.TargetRect with { Height = e.TargetRect.Height + SidebarFade.Height };
        // Otherwise Windows starts in the search box, as if the user had chosen it.
        SettingsRoot.Loaded += (_, _) => { if (SetupHost.Child is null) _navigation.FocusPage(NavigationPage(_currentCategory), FocusState.Programmatic); };
        // The sidebar stands out by its color, which a contrast theme does not have.
        SidebarSurface.BorderThickness = new Thickness(0, 0, Look.HighContrast ? 1 : 0, 0);
    }

    private void FadeSidebar() => SidebarFade.Opacity = Math.Clamp((SidebarScroll.ScrollableHeight - SidebarScroll.VerticalOffset) / SidebarFade.Height, 0, 1);

    /// <summary>The page with the plugins that can be installed. It belongs to the plugins in the sidebar.</summary>
    internal const string DiscoverCategory = "Discover";

    /// <summary>The entry of the sidebar that a page belongs to.</summary>
    private static string NavigationPage(string category) => category == "Overlay editor" ? "Appearance"
        : category == DiscoverCategory || category.StartsWith("plugin:", StringComparison.Ordinal) ? "Integrations" : category;

    internal void ShowStatus(NavigationStatus status)
    {
        _readiness.Show(status.Readiness);
        _navigation.Show("Dictation", status.Model.Text, problem: status.Model.Problem);
        _navigation.Show("Shortcuts", status.Shortcut);
        _navigation.Show("Audio", status.Microphone.Text, problem: status.Microphone.Problem);
        _navigation.Show("Integrations", status.Plugins, beside: true);
        _navigation.Show("Premium", status.Premium, beside: true);
        _navigation.Show("Account & about", status.App);
    }

    // Home has the whole room beside the sidebar for its stage and its sheet. Other pages keep a margin.
    private void ShowStage(bool shown)
    {
        if (StageSurface.Visibility == Visibility.Visible == shown) return;
        StageSurface.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceHost.Margin = shown ? new Thickness(0) : _workspaceMargin;
        WorkspaceHost.MaxWidth = shown ? double.PositiveInfinity : _workspaceWidth;
        _readiness.Plain = shown;
        PaintCaption();
    }

    // Setup covers the whole window. What is behind it takes part in neither focus nor search.
    private void ShowFrame(bool settings)
    {
        SettingsBrand.Visibility = Sidebar.Visibility = SettingsBody.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        PaintCaption();
    }
}
