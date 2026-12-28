using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;
using global::Windows.Foundation;

namespace TypeWhisper.WinUI;

// A click into the text of the open entry plays it from there, and what is heard is marked.
public sealed partial class RecorderView
{
    // Marks what is said at a time of the sound, or nothing. It belongs to the text that is shown.
    private Action<TimeSpan?>? _showSpoken;
    // A later click, or the second one of a double click, takes the place of the one before it.
    private int _jumpAsked;

    private static Brush SpokenBrush() => Look.Brush("SelectionFillBrush") is SolidColorBrush { Color: var color } && !Look.HighContrast ? new SolidColorBrush(global::Windows.UI.Color.FromArgb(46, color.R, color.G, color.B)) : Look.Brush("SelectionFillBrush");

    private void ShowSpoken(TimeSpan? time) => _showSpoken?.Invoke(time);

    // The text without speakers.
    private TextBlock SpokenWords(RecordingItem item, string shown)
    {
        var text = Look.Text(shown, 15); text.IsTextSelectionEnabled = true; text.LineHeight = 24;
        text.ContextFlyout = null;
        var times = new Lazy<SpokenTimes>(() => item.SpokenTimes);
        JumpOnClick(text, item.Path, offset => times.Value.At(offset));
        (int Start, int Length) marked = default;
        _showSpoken = time =>
        {
            var place = time is { } now ? times.Value.PlaceAt(now) : null;
            var sentence = place is { } at && at < shown.Length ? SpokenTimes.Sentence(shown, at) : default;
            if (sentence == marked) return;
            marked = sentence;
            text.TextHighlighters.Clear();
            if (sentence.Length == 0) return;
            var mark = new TextHighlighter { Background = SpokenBrush(), Foreground = Look.Brush(Look.HighContrast ? "OnSelectionBrush" : "TextBrush") };
            mark.Ranges.Add(new TextRange(sentence.Start, sentence.Length));
            text.TextHighlighters.Add(mark);
        };
        return text;
    }

    // Selecting stays as it is: only a click that selects nothing, and takes back no selection either, goes to the sound.
    private void JumpOnClick(TextBlock text, string path, Func<int, TimeSpan?> timeAt)
    {
        var (selected, cleared) = (false, 0L);
        text.SelectionChanged += (_, _) =>
        {
            var now = text.SelectedText.Length > 0;
            if (selected && !now) cleared = Environment.TickCount64;
            selected = now;
        };
        text.AddHandler(TappedEvent, new TappedEventHandler((_, e) =>
        {
            if (selected || Environment.TickCount64 - cleared < 400 || LetterAt(text, e.GetPosition(text)) is not { } letter) return;
            _ = JumpAsync(++_jumpAsked, letter);
        }), true);
        text.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler((_, _) => _jumpAsked++), true);

        async Task JumpAsync(int asked, int letter)
        {
            // Two clicks select a word.
            await Task.Delay(250);
            if (asked == _jumpAsked && !selected && text.IsLoaded && timeAt(letter) is { } time) JumpTo(path, time);
        }
    }

    // The letter under a point of a text, or the last one of its line.
    private static int? LetterAt(TextBlock text, Point point)
    {
        if (text.Inlines.Count != 1 || text.Inlines[0] is not Run run || run.Text.Length == 0) return null;
        int low = 0, high = run.Text.Length;
        while (low + 1 < high)
        {
            var middle = (low + high) / 2;
            if (run.ContentStart.GetPositionAtOffset(middle, LogicalDirection.Forward) is not { } position) return null;
            var place = position.GetCharacterRect(LogicalDirection.Forward);
            if (place.Top <= point.Y && (place.Bottom <= point.Y || place.Left <= point.X)) low = middle; else high = middle;
        }
        return low;
    }
}
