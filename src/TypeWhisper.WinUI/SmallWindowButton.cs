using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

/// <summary>The button in the title bar of a large window that leads back to the small one.</summary>
internal static class SmallWindowButton
{
    internal static HandCursorButton Create(Action clicked)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(new TypeWhisperGlyph { Kind = "shrink", Width = 13, Height = 13 });
        content.Children.Add(new TextBlock { Text = Loc.T("Small"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var button = new HandCursorButton { Content = content, Style = Look.Style("IconButtonStyle"), MinHeight = 32, Padding = new Thickness(10, 4, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, Loc.T("Switch to the small window"));
        AutomationProperties.SetAutomationId(button, "SmallWindow");
        ToolTipService.SetToolTip(button, Loc.T("Switch to the small window"));
        button.Click += (_, _) => clicked();
        return button;
    }

    /// <summary>The place of an element in window pixels, to let clicks in the title bar through to it.</summary>
    internal static global::Windows.Graphics.RectInt32 Region(FrameworkElement element, double scale)
    {
        var bounds = element.TransformToVisual(null).TransformBounds(new global::Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
        // From the pixel in which it starts to the pixel in which it ends.
        var (left, top) = ((int)Math.Floor(bounds.Left * scale), (int)Math.Floor(bounds.Top * scale));
        return new(left, top, (int)Math.Ceiling(bounds.Right * scale) - left, (int)Math.Ceiling(bounds.Bottom * scale) - top);
    }
}
