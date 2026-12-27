using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

/// <summary>
/// A row of a <see cref="LongList"/>: what it shows, to tell whether it changed, and how to build it as the first or
/// the last row.
/// </summary>
internal sealed record LongListRow(object[] Shows, Func<bool, bool, UIElement> Create);

/// <summary>
/// Rows for lists with thousands of entries. A row is only built when it comes near the visible part.
/// </summary>
internal sealed class LongList : UserControl
{
    private const int MostChanges = 200;
    private sealed record Shown(object[] Content, bool First, bool Last)
    {
        internal bool Same(Shown other) => First == other.First && Last == other.Last && Content.SequenceEqual(other.Content);
    }

    private readonly ItemsRepeater _rows = new() { ItemTemplate = new RowFactory(), Layout = new StackLayout() };
    private ObservableCollection<Func<UIElement>> _source = [];
    private Shown[] _shown = [];
    private readonly bool _card;

    /// <param name="card">Whether the rows are one card with lines between them. Other rows draw their lines themselves.</param>
    internal LongList(bool card = true)
    {
        _card = card;
        IsTabStop = false;
        Content = !card ? _rows : new Border
        {
            Child = _rows, CornerRadius = Look.CardRadius, Background = Look.Brush("SurfaceBrush"),
            // As on SettingsCard: a contrast theme has no second background, so the card gets an outline.
            BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0)
        };
    }

    /// <summary>The row at this place, built if it lies outside the visible part.</summary>
    internal FrameworkElement Row(int index) => (FrameworkElement)_rows.GetOrCreateElement(index);

    /// <summary>
    /// Shows these rows. Rows that stay the same are kept, so the page does not lose its place. False when the list
    /// started over: an ItemsRepeater then stays empty until its page scrolls to the top.
    /// </summary>
    internal bool Show(IReadOnlyList<LongListRow> rows)
    {
        var shown = rows.Select((row, index) => new Shown(row.Shows, index == 0, index == rows.Count - 1)).ToArray();
        var before = _shown; _shown = shown;
        var same = 0;
        while (same < shown.Length && same < before.Length && shown[same].Same(before[same])) same++;
        var after = 0;
        while (after < shown.Length - same && after < before.Length - same && shown[^(after + 1)].Same(before[^(after + 1)])) after++;
        var (removed, added) = (before.Length - same - after, shown.Length - same - after);
        if (removed + added <= MostChanges && before.Length > 0)
        {
            for (var index = 0; index < removed; index++) _source.RemoveAt(same);
            for (var index = same; index < same + added; index++) _source.Insert(index, Item(index));
            // An ItemsRepeater loses its rows when a second change comes before it has arranged the first one.
            if (IsLoaded && removed + added > 0) UpdateLayout();
            return true;
        }
        _rows.ItemsSource = _source = new(Enumerable.Range(0, rows.Count).Select(Item));
        return false;

        Func<UIElement> Item(int index) => () => !_card ? rows[index].Create(shown[index].First, shown[index].Last) : new Border
        {
            Child = rows[index].Create(shown[index].First, shown[index].Last),
            BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(0, shown[index].First ? 0 : 1, 0, 0)
        };
    }
}

/// <summary>
/// Lets an ItemsRepeater take functions that create a row as its items. The repeater leaves a row that scrolled away
/// to its factory and never removes it, so the row is dropped here and only its empty frame is used again. A row with
/// the focus or an open menu stays until it is done with it: without its row, the focus would jump out of the list.
/// </summary>
internal sealed class RowFactory : IElementFactory
{
    private readonly Stack<Border> _frames = [];
    private readonly List<Border> _inUse = [];

    public UIElement GetElement(ElementFactoryGetArgs args)
    {
        var frame = _frames.Count > 0 ? _frames.Pop() : new Border();
        frame.Child = ((Func<UIElement>)args.Data)();
        return frame;
    }

    public void RecycleElement(ElementFactoryRecycleArgs args)
    {
        _inUse.Add((Border)args.Element);
        foreach (var frame in _inUse.Where(frame => frame.Child?.ContextFlyout?.IsOpen != true && !Look.HasFocus(frame)).ToArray())
        {
            _inUse.Remove(frame);
            frame.Child = null;
            _frames.Push(frame);
        }
    }
}
