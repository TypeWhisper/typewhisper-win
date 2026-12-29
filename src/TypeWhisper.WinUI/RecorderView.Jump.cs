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

    private static Brush SpokenBrush() => Look.HighContrast ? Look.Brush("SelectionFillBrush") : Faint(46);

    private static Brush Faint(byte alpha) => Look.Brush("SelectionFillBrush") is SolidColorBrush { Color: var color } ? new SolidColorBrush(global::Windows.UI.Color.FromArgb(alpha, color.R, color.G, color.B)) : Look.Brush("SelectionFillBrush");

    private void ShowSpoken(TimeSpan? time) => _showSpoken?.Invoke(time);

    // The text without speakers.
    private TextBlock SpokenWords(RecordingItem item, string shown)
    {
        var times = new Lazy<SpokenTimes>(() => item.SpokenTimes);
        var block = new SpokenBlock(this, item.Path, shown, times, 0, null);
        _showSpoken = time =>
        {
            var place = time is { } now ? times.Value.PlaceAt(now) : null;
            block.Mark(place, time is { } moment ? times.Value.WordAt(moment) : null);
        };
        return block.Text;
    }

    // Following ---------------------------------------------------------------------------

    // Whether what is heard was last seen on the page. Only then the page goes along with it.
    private bool _spokenSeen, _follows;
    private (TextBlock Text, int Letter)? _spokenAt;

    private void FollowScrolling()
    {
        // The hand of the user comes first, also in the middle of going along.
        _listScroll.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => _follows = false), true);
        _listScroll.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _follows = false), true);
        _listScroll.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => _follows = false), true);
        _listScroll.ViewChanged += (_, e) =>
        {
            if (!_follows) _spokenSeen = _spokenAt is { } at && IsSeen(at.Text, at.Letter) is { Seen: true };
            else if (!e.IsIntermediate) _follows = false;
        };
    }

    private (bool Seen, double Top)? IsSeen(TextBlock text, int letter)
    {
        if (!text.IsLoaded || PlaceOf(text, letter) is not { } place) return null;
        var top = text.TransformToVisual(_listScroll).TransformPoint(new Point(0, place.Y)).Y;
        return (top >= 0 && top + place.Height <= _listScroll.ViewportHeight, top);
    }

    private void Follow(TextBlock text, int letter)
    {
        _spokenAt = (text, letter);
        if (_follows || IsSeen(text, letter) is not { } now) return;
        if (now.Seen || !_spokenSeen || text.SelectedText.Length > 0 || _player?.PlaybackSession.PlaybackState != MediaPlaybackState.Playing) { _spokenSeen = now.Seen; return; }
        _follows = _listScroll.ChangeView(null, Math.Max(0, _listScroll.VerticalOffset + now.Top - _listScroll.ViewportHeight / 4), null);
    }

    // The words ---------------------------------------------------------------------------

    /// <summary>Words that were said. A click goes to their sound, and what is heard is marked in them.</summary>
    private sealed class SpokenBlock
    {
        private static readonly global::Windows.UI.ViewManagement.UISettings Mouse = new();
        // Hands are not still while they click.
        private const double Steady = 8;
        private readonly RecorderView _view;
        private readonly string _path, _shown;
        private readonly Lazy<SpokenTimes> _times;
        private readonly int _from;
        private readonly TimeSpan? _start;
        private (int Start, int Length) _sentence, _word, _over;
        private (uint Pointer, Point At, long Time)? _pressed;
        private (Point At, long Time)? _lastPress;
        private long _looked;

        internal TextBlock Text { get; }

        /// <param name="from">Where these words begin in the text the times belong to.</param>
        /// <param name="start">When they begin, for words without times of their own.</param>
        internal SpokenBlock(RecorderView view, string path, string shown, Lazy<SpokenTimes> times, int from, TimeSpan? start)
        {
            (_view, _path, _shown, _times, _from, _start) = (view, path, shown, times, from, start);
            Text = Look.Text(shown, 15); Text.IsTextSelectionEnabled = true; Text.LineHeight = 24; Text.ContextFlyout = null;
            Text.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
            {
                var point = e.GetCurrentPoint(Text);
                if (!point.Properties.IsLeftButtonPressed) { _pressed = null; _lastPress = null; return; }
                var again = IsAgain(point.Position);
                // Two clicks select a word, so the sound goes back to where the first one took it from. Only here is it certain
                // which click this is: the event for two clicks comes before the second one is released, or after it.
                if (again) { _pressed = null; _view._jumpAsked++; _view.JumpBack(_path); return; }
                // With Shift a selection is made longer.
                _pressed = !e.KeyModifiers.HasFlag(global::Windows.System.VirtualKeyModifiers.Shift) ? (e.Pointer.PointerId, point.Position, Environment.TickCount64) : null;
            }), true);
            Text.AddHandler(PointerReleasedEvent, new PointerEventHandler(Released), true);
            Text.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) => _pressed = null), true);
            Text.PointerMoved += (_, e) => { if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch) Over(e.GetCurrentPoint(Text)); };
            Text.PointerExited += (_, _) => Show(ref _over, default);
        }

        /// <summary>Marks the sentence and the word at these places, or nothing.</summary>
        internal void Mark(int? sentence, (int First, int Last)? word)
        {
            var spoken = default((int Start, int Length));
            if (word is { } place && place.First >= 0 && place.Last < _shown.Length)
            {
                var (from, to) = (SpokenTimes.Word(_shown, place.First), SpokenTimes.Word(_shown, place.Last));
                spoken = (from.Start, to.Start + to.Length - from.Start);
            }
            var around = sentence is { } at && at < _shown.Length ? SpokenTimes.Sentence(_shown, at) : default;
            if (around == _sentence && spoken == _word) return;
            (_sentence, _word) = (around, spoken);
            Draw();
            if ((word?.Last ?? sentence) is { } heard && heard < _shown.Length) _view.Follow(Text, heard);
        }

        // Whether this press follows the one before it as the second one of a double click, or as a further one.
        private bool IsAgain(Point at)
        {
            var (before, now) = (_lastPress, Environment.TickCount64);
            _lastPress = (at, now);
            return before is { } last && now - last.Time <= Mouse.DoubleClickTime && IsNear(at, last.At);
        }

        private static bool IsNear(Point at, Point other) => Math.Abs(at.X - other.X) <= Steady && Math.Abs(at.Y - other.Y) <= Steady;

        // Selecting stays as it is. A hand that moves a little while it clicks has not selected anything.
        private void Released(object sender, PointerRoutedEventArgs e)
        {
            var at = e.GetCurrentPoint(Text).Position;
            // What moved was no click, so the next one is not the second of two.
            if (_lastPress is { } last && !IsNear(at, last.At)) _lastPress = null;
            if (_pressed is not { } pressed || pressed.Pointer != e.Pointer.PointerId) return;
            _pressed = null;
            _view._beforeJump = null;
            if (!IsNear(at, pressed.At)) return;
            // A finger that rests selects a word.
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch && Environment.TickCount64 - pressed.Time > 500) return;
            if (LetterAt(Text, pressed.At) is { } letter) _ = JumpAsync(++_view._jumpAsked, letter);
        }

        private async Task JumpAsync(int asked, int letter)
        {
            // Two clicks select a word. Windows allows more time between them than somebody wants to wait for the sound.
            await Task.Delay(250);
            if (asked != _view._jumpAsked || !Same(_view._openedPath, _path)) return;
            if (Text.SelectedText.Length > 0) Text.Select(Text.ContentStart, Text.ContentStart);
            if ((_times.Value.IsEmpty ? _start : _times.Value.At(_from + letter)) is not { } time)
            {
                _view.Notify(Loc.T("This text has no times. Transcribe it again to play it from a word."));
                return;
            }
            var session = Same(_view._playingPath, _path) ? _view._player?.PlaybackSession : null;
            _view._beforeJump = (Environment.TickCount64, session is not null, session?.PlaybackState == MediaPlaybackState.Playing, session?.Position ?? default);
            _view.JumpTo(_path, time);
        }

        // The word under the pointer looks like something to click.
        private void Over(Microsoft.UI.Input.PointerPoint point)
        {
            if (point.Properties.IsLeftButtonPressed || _times.Value.IsEmpty) { Show(ref _over, default); return; }
            if (Environment.TickCount64 - _looked < 30) return;
            _looked = Environment.TickCount64;
            var letter = LetterAt(Text, point.Position);
            Show(ref _over, letter is { } at ? SpokenTimes.Word(_shown, at) : default);
        }

        private void Show(ref (int, int) place, (int, int) now)
        {
            if (place == now) return;
            place = now;
            Draw();
        }

        private void Draw()
        {
            Text.TextHighlighters.Clear();
            if (Look.HighContrast) { Add(_word.Length > 0 ? _word : _sentence, Look.Brush("SelectionFillBrush"), "OnSelectionBrush"); Add(_over, null, "AccentBrush"); return; }
            Add(_sentence, Faint(46), "TextBrush");
            Add(_over, null, "AccentBrush");
            Add(_word, Look.Brush("SelectionFillBrush"), "OnSelectionBrush");
        }

        private void Add((int Start, int Length) place, Brush? ground, string letters)
        {
            if (place.Length == 0) return;
            var mark = new TextHighlighter { Background = ground ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = Look.Brush(letters) };
            mark.Ranges.Add(new TextRange(place.Start, place.Length));
            Text.TextHighlighters.Add(mark);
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
            if (PlaceOf(text, middle) is not { } place) return null;
            if (place.Bottom <= point.Y) low = middle + 1; else high = middle;
        }
        if (PlaceOf(text, low) is not { } line) return null;
        var (nearest, distance) = (low, Math.Abs(line.X - point.X));
        for (var letter = low + 1; letter < run.Text.Length && PlaceOf(text, letter) is { } place && place.Top < line.Bottom; letter++)
            if (Math.Abs(place.X - point.X) < distance) (nearest, distance) = (letter, Math.Abs(place.X - point.X));
        return nearest;
    }

    private static Rect? PlaceOf(TextBlock text, int letter) => text.Inlines is [Run run] && letter < run.Text.Length
        ? run.ContentStart.GetPositionAtOffset(letter, LogicalDirection.Forward)?.GetCharacterRect(LogicalDirection.Forward) : null;
}
