using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;

namespace TypeWhisper.WinUI;

/// <summary>What the dictation view shows about workflows.</summary>
/// <param name="Start">The workflow the dictation started with, or null for none.</param>
/// <param name="Others">The workflows that can take over now.</param>
/// <param name="Chosen">The one the user chose, or null while the rule from the start applies.</param>
internal sealed record StageWorkflowView(string? Start, IReadOnlyList<StageWorkflow> Others, string? Chosen)
{
    public bool Equals(StageWorkflowView? other) => other is not null && Start == other.Start && Chosen == other.Chosen && Others.SequenceEqual(other.Others);
    public override int GetHashCode() => HashCode.Combine(Start, Chosen, Others.Count);
}

internal sealed record StageWorkflow(string Id, string Name);

/// <summary>
/// The workflows of a dictation in one line, the active one filled. What does not fit waits behind "…", which unfolds
/// the lines in place: a menu would take the focus from the app the text goes to.
/// </summary>
internal sealed class StageWorkflowStrip : UserControl
{
    private readonly ChipRows _chips = new();
    private readonly ScrollViewer _scroll;
    private readonly HandCursorButton _more;
    private StageWorkflowView? _shown;
    private bool _choosing;

    /// <summary>Raised with the workflow the user chose, or null for the rule from the start.</summary>
    internal event Action<string?>? Chosen;
    /// <summary>Raised when the strip needs another height.</summary>
    internal event Action? Resized;

    internal StageWorkflowStrip()
    {
        IsTabStop = false; HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _more = Chip("…", active: false);
        _more.Click += (_, _) => Unfold(!_chips.Unfolded);
        Content = _scroll = new ScrollViewer { Content = _chips, MaxHeight = ChipRows.HeightOf(5), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };
        AutomationProperties.SetName(this, Loc.T("Workflow"));
    }

    /// <summary>Shows the workflows.</summary>
    /// <param name="choosing">Whether another one can be chosen now; otherwise only the active one shows.</param>
    internal void Show(StageWorkflowView view, bool choosing)
    {
        if (view.Equals(_shown) && _choosing == choosing) return;
        (_shown, _choosing) = (view, choosing);
        if (!choosing) _chips.Unfolded = false;
        _chips.Children.Clear();
        // The rule stays named, so the user sees what the automatic choice stands for.
        Add(null, view.Start is { Length: > 0 } start ? Loc.T("Automatic") + " · " + start : Loc.T("Automatic"));
        foreach (var workflow in view.Others) Add(workflow.Id, workflow.Name);
        _chips.Children.Add(_more);
        NameMore();

        void Add(string? id, string name)
        {
            var active = id == view.Chosen;
            if (!active && !choosing) return;
            var chip = Chip(name, active);
            AutomationProperties.SetItemStatus(chip, active ? Loc.T("Selected") : "");
            chip.IsHitTestVisible = choosing;
            chip.Click += (_, _) => { Unfold(false); if (!active) Chosen?.Invoke(id); };
            if (active) _chips.Active = _chips.Children.Count;
            _chips.Children.Add(chip);
        }
    }

    internal void Fold() => Unfold(false);

    private void Unfold(bool unfolded)
    {
        if (_chips.Unfolded == unfolded) return;
        _chips.Unfolded = unfolded;
        _scroll.ChangeView(null, 0, null, true);
        NameMore();
        Resized?.Invoke();
    }

    private void NameMore()
    {
        var name = _chips.Unfolded ? Loc.T("Show less") : Loc.T("All workflows");
        AutomationProperties.SetName(_more, name); ToolTipService.SetToolTip(_more, name);
    }

    private static HandCursorButton Chip(string text, bool active)
    {
        var chip = Look.Button("", active ? "StageButtonStyle" : "StageQuietButtonStyle");
        var label = Look.Text(text, 13, active ? "OnStageButtonBrush" : "OnStageBrush");
        label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis;
        label.FontWeight = active ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        chip.Content = label;
        chip.MinHeight = chip.Height = ChipRows.RowHeight; chip.MaxWidth = 210; chip.Padding = new Thickness(12, 0, 12, 1); chip.CornerRadius = new CornerRadius(5);
        chip.BorderThickness = new Thickness(1);
        chip.BorderBrush = active ? null : new SolidColorBrush(Look.Color("OnStageBrush")) { Opacity = Look.HighContrast ? 1 : 0.35 };
        chip.IsTabStop = false;
        AutomationProperties.SetName(chip, text);
        return chip;
    }
}

/// <summary>Buttons in one line, or in as many lines as they need. The last child shows only when some do not fit.</summary>
internal sealed class ChipRows : Panel
{
    internal const double RowHeight = 32, Gap = 7;
    private Rect[] _places = [];

    internal static double HeightOf(int rows) => rows * RowHeight + (rows - 1) * Gap;

    /// <summary>The child that always shows.</summary>
    internal int Active { get; set; }

    internal bool Unfolded
    {
        get;
        set { if (field == value) return; field = value; InvalidateMeasure(); }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;
        var width = availableSize.Width;
        foreach (var child in Children) child.Measure(new(width, RowHeight));
        var widths = Children.Select(child => child.DesiredSize.Width).ToArray();
        _places = Arrange(widths, width, Active, Unfolded);
        return new(Math.Min(width, _places.Max(place => place.Right)), _places.Max(place => place.Bottom));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (var index = 0; index < Children.Count; index++)
        {
            var place = index < _places.Length ? _places[index] : default;
            Children[index].Arrange(place);
            // Zero size alone would leave the text visible.
            Children[index].Opacity = place.Width > 0 ? 1 : 0;
        }
        return finalSize;
    }

    // An empty place for each one that does not show.
    private static Rect[] Arrange(double[] widths, double available, int active, bool unfolded)
    {
        var places = new Rect[widths.Length];
        var (last, x, row) = (widths.Length - 1, 0d, 0);
        var all = widths.Take(last).Sum() + Gap * Math.Max(0, last - 1) <= available;
        if (all || unfolded)
        {
            for (var index = 0; index < (all ? last : widths.Length); index++) Put(index, wrap: true);
            return places;
        }
        // The active one takes its place from the end when it is not among the first.
        var free = available - widths[last] - Gap;
        var first = 0;
        for (var used = 0d; first < last && used + widths[first] <= free; first++) used += widths[first] + Gap;
        if (active >= first)
        {
            free -= widths[active] + Gap;
            first = 0;
            for (var used = 0d; first < last && used + widths[first] <= free; first++) used += widths[first] + Gap;
        }
        for (var index = 0; index < first; index++) Put(index, wrap: false);
        if (active >= first) Put(active, wrap: false);
        Put(last, wrap: false);
        return places;

        void Put(int index, bool wrap)
        {
            if (wrap && x > 0 && x + widths[index] > available) { x = 0; row++; }
            places[index] = new(x, row * (RowHeight + Gap), widths[index], RowHeight);
            x += widths[index] + Gap;
        }
    }
}
