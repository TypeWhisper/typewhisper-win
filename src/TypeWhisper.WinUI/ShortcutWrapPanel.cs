using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using global::Windows.Foundation;

namespace TypeWhisper.WinUI;

// Small, dependency-free flow layout for variable-width shortcut chips and notice buttons.
public sealed class ShortcutWrapPanel : Panel
{
    public double Spacing { get; set; } = 8;
    private bool _alignRight;
    /// <summary>Whether each line ends at the right edge instead of starting at the left one.</summary>
    public bool AlignRight
    {
        get => _alignRight;
        set { if (_alignRight == value) return; _alignRight = value; InvalidateArrange(); }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double x = 0, y = 0, lineHeight = 0, width = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
            // A hidden child takes no gap either.
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > availableSize.Width)
            {
                width = Math.Max(width, x - Spacing);
                y += lineHeight + Spacing; x = 0; lineHeight = 0;
            }
            x += size.Width + Spacing;
            lineHeight = Math.Max(lineHeight, size.Height);
        }
        return new Size(Math.Max(width, Math.Max(0, x - Spacing)), y + lineHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0, y = 0, lineHeight = 0;
        var line = new List<UIElement>();
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > finalSize.Width)
            {
                ArrangeLine(); y += lineHeight + Spacing; x = 0; lineHeight = 0; line.Clear();
            }
            line.Add(child);
            x += size.Width + Spacing;
            lineHeight = Math.Max(lineHeight, size.Height);
        }
        ArrangeLine();
        return finalSize;

        void ArrangeLine()
        {
            var left = AlignRight ? Math.Max(0, finalSize.Width - (x - Spacing)) : 0;
            foreach (var child in line)
            {
                child.Arrange(new Rect(left, y, child.DesiredSize.Width, child.DesiredSize.Height));
                left += child.DesiredSize.Width + Spacing;
            }
        }
    }
}
