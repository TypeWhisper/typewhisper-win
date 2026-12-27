using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

/// <summary>
/// An expander whose header always has a corner radius.
/// WinUI's own template sets the radius through a binding while it unfolds. That binding can be empty for a moment,
/// and WinUI ends the app when it draws the keyboard focus around the header in that moment.
/// </summary>
internal sealed partial class FoldOut : Expander
{
    private ToggleButton? _header;

    public FoldOut()
    {
        Expanding += (_, _) => RoundHeader();
        Collapsed += (_, _) => RoundHeader();
    }

    protected override void OnApplyTemplate()
    {
        _header = GetTemplateChild("ExpanderHeader") as ToggleButton;
        // Before the base class enters its first state, so the bound radius is never applied.
        if (VisualTreeHelper.GetChildrenCount(this) > 0 && VisualTreeHelper.GetChild(this, 0) is FrameworkElement root)
            foreach (var group in VisualStateManager.GetVisualStateGroups(root))
                if (group.Name == "ExpandStates")
                    foreach (var state in group.States) state.Setters.Clear();
        RoundHeader();
        base.OnApplyTemplate();
    }

    private void RoundHeader()
    {
        if (_header is null) return;
        var radius = CornerRadius;
        _header.CornerRadius = IsExpanded ? new CornerRadius(radius.TopLeft, radius.TopRight, 0, 0) : radius;
    }
}
