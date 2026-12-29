using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

/// <summary>
/// Rows of different heights, one of which can be open. An ItemsRepeater guesses the heights it has not seen, and when a tall
/// row opens or changes it can guess in circles until nothing is drawn any more. Here every row has a place in a plain
/// panel, and only its content waits until the place comes near the visible part.
/// </summary>
internal sealed partial class RowList : UserControl
{
    private const int MostChanges = 200;
    // How far beyond the visible part rows are ready, so none is missing while the page scrolls.
    private const double Reach = 800;
    private readonly StackPanel _panel = new();
    private readonly List<Place> _places = [];
    private readonly ScrollViewer _scroll;

    private sealed class Place(LongListRow row, bool first, bool last)
    {
        internal Border Frame { get; } = new() { Height = row.Height };
        internal bool Filled { get; private set; }
        internal object? Key => row.Key;
        internal double Tall => Filled && Frame.ActualHeight > 0 ? Frame.ActualHeight : row.Height;
        internal bool Shows(LongListRow other, bool isFirst, bool isLast) => first == isFirst && last == isLast && row.Shows.SequenceEqual(other.Shows);
        internal void Fill()
        {
            if (Filled) return;
            Filled = true;
            Frame.Child = row.Create(first, last);
            Frame.Height = double.NaN;
        }
    }

    /// <param name="scroll">The part of the page that scrolls the rows.</param>
    internal RowList(ScrollViewer scroll)
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = _panel;
        _scroll = scroll;
        scroll.ViewChanged += (_, _) => Fill();
        scroll.SizeChanged += (_, _) => Fill();
        // A row that turns out lower than expected leaves room for further ones.
        _panel.SizeChanged += (_, _) => DispatcherQueue.Enqueue(Fill);
    }

    /// <summary>The row at this place, built if it lies outside the visible part.</summary>
    internal FrameworkElement Row(int index)
    {
        _places[index].Fill();
        return _places[index].Frame;
    }

    /// <summary>Shows these rows. Rows that stay the same are kept, so the page does not lose its place. False when the list started over.</summary>
    internal bool Show(IReadOnlyList<LongListRow> rows)
    {
        var same = 0;
        while (same < rows.Count && same < _places.Count && Stays(same, same)) same++;
        var after = 0;
        while (after < rows.Count - same && after < _places.Count - same && Stays(_places.Count - 1 - after, rows.Count - 1 - after)) after++;
        var (removed, added) = (_places.Count - same - after, rows.Count - same - after);
        var kept = _places.Count > 0 && removed + added <= MostChanges;
        // A row that is drawn again is built at once when the one before it was. While its height is only guessed, the page
        // could be shorter than where the user is reading, and would jump up. Further down, and in a list that starts over, they wait.
        var built = _places.GetRange(same, removed).Where(place => place.Filled).Select(place => place.Key).OfType<object>().ToHashSet();
        foreach (var place in _places.GetRange(same, removed)) Remove(place.Frame);
        _places.RemoveRange(same, removed);
        var at = same < _places.Count ? _panel.Children.IndexOf(_places[same].Frame) : _panel.Children.Count;
        var top = _places.Take(same).Sum(place => place.Tall);
        var needed = _scroll.VerticalOffset + Math.Max(_scroll.ViewportHeight, 600) + Reach;
        for (var index = same; index < same + added; index++, at++)
        {
            var place = new Place(rows[index], index == 0, index == rows.Count - 1);
            _places.Insert(index, place);
            _panel.Children.Insert(at, place.Frame);
            if (kept && top <= needed && place.Key is { } key && built.Contains(key)) place.Fill();
            top += place.Tall;
        }
        Fill();
        return kept;

        bool Stays(int place, int row) => _places[place].Shows(rows[row], row == 0, row == rows.Count - 1);
    }

    // The focus would jump out of the list with its row, so a row that has it stays, unseen, until the focus went on.
    private void Remove(Border frame)
    {
        if (!Look.HasFocus(frame)) { _panel.Children.Remove(frame); return; }
        frame.Height = 0;
        frame.Opacity = 0;
        frame.LostFocus += (_, _) => DispatcherQueue.Enqueue(() => { if (!Look.HasFocus(frame)) _panel.Children.Remove(frame); });
    }

    private void Fill()
    {
        // Before the page was laid out for the first time, a usual height is as good as any.
        var (from, to) = (_scroll.VerticalOffset - Reach, _scroll.VerticalOffset + Math.Max(_scroll.ViewportHeight, 600) + Reach);
        var top = 0d;
        foreach (var place in _places)
        {
            if (top > to) return;
            var bottom = top + place.Tall;
            if (bottom >= from) place.Fill();
            top = bottom;
        }
    }
}
