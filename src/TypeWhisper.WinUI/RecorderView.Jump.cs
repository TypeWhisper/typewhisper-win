using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;
using global::Windows.Foundation;
using global::Windows.Media.Playback;

namespace TypeWhisper.WinUI;

// A click into the text of the open entry plays it from there, and what is heard is marked.
public sealed partial class RecorderView
{
    // Marks what is said at a time of the sound, or nothing. It belongs to the text that is shown.
    private Action<TimeSpan?>? _showSpoken;
    // A later click, or the second one of a double click, takes the place of the one before it.
    private int _jumpAsked;
    // Where the sound was before the last jump, for a second click that comes late.
    private (long At, bool Loaded, bool Playing, TimeSpan Position)? _beforeJump;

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
            _beforeJump = null;
            if (selected || Environment.TickCount64 - cleared < 400 || LetterAt(text, e.GetPosition(text)) is not { } letter) return;
            _ = JumpAsync(++_jumpAsked, letter);
        }), true);
        text.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler((_, _) => { _jumpAsked++; JumpBack(path); }), true);

        async Task JumpAsync(int asked, int letter)
        {
            // Two clicks select a word. Windows allows more time between them than somebody wants to wait for the sound.
            await Task.Delay(250);
            if (asked != _jumpAsked || selected || !text.IsLoaded || timeAt(letter) is not { } time) return;
            var session = Same(_playingPath, path) ? _player?.PlaybackSession : null;
            _beforeJump = (Environment.TickCount64, session is not null, session?.PlaybackState == MediaPlaybackState.Playing, session?.Position ?? default);
            JumpTo(path, time);
        }
    }

    // The click before this one was the first half of a double click after all.
    private void JumpBack(string path)
    {
        if (_beforeJump is not { } before) return;
        _beforeJump = null;
        // The longest time Windows can be set to is 900 ms.
        if (Environment.TickCount64 - before.At > 900) return;
        if (!before.Loaded) { StopAudioPlayback(); return; }
        if (_player is not { } player || !Same(_playingPath, path)) return;
        Seek(player, before.Position);
        if (!before.Playing) PlayFrom(path);
    }

    // The letter at a point of a text, or the nearest one of that line.
    private static int? LetterAt(TextBlock text, Point point)
    {
        if (text.Inlines.Count != 1 || text.Inlines[0] is not Run run || run.Text.Length == 0) return null;
        // The first letter of the line, and then the nearest one in it: some languages run from right to left.
        int low = 0, high = run.Text.Length - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (PlaceOf(middle) is not { } place) return null;
            if (place.Bottom <= point.Y) low = middle + 1; else high = middle;
        }
        if (PlaceOf(low) is not { } line) return null;
        var (nearest, distance) = (low, Math.Abs(line.X - point.X));
        for (var letter = low + 1; letter < run.Text.Length && PlaceOf(letter) is { } place && place.Top < line.Bottom; letter++)
            if (Math.Abs(place.X - point.X) < distance) (nearest, distance) = (letter, Math.Abs(place.X - point.X));
        return nearest;

        Rect? PlaceOf(int letter) => run.ContentStart.GetPositionAtOffset(letter, LogicalDirection.Forward)?.GetCharacterRect(LogicalDirection.Forward);
    }
}
