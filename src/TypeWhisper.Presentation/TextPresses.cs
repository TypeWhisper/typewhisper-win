namespace TypeWhisper.Presentation;

/// <summary>
/// Tells clicks on a text from selecting in it. Two quick clicks at one place select a word. What moved in between was no
/// click, so a click right after dragging counts as the first one.
/// </summary>
public sealed class TextPresses
{
    // Hands are not still while they click.
    private const double Steady = 8;
    // A finger that rests longer selects a word.
    private const long Resting = 500;
    private (uint Pointer, double X, double Y, long Time)? _pressed;
    private (double X, double Y, long Time)? _last;

    /// <summary>The main button went down.</summary>
    /// <param name="pointer">The pointer.</param>
    /// <param name="x">Where, from the left of the text.</param>
    /// <param name="y">Where, from the top of the text.</param>
    /// <param name="time">When, in milliseconds.</param>
    /// <param name="doubleClick">How long Windows waits for the second click, in milliseconds.</param>
    /// <param name="extends">Whether a selection is made longer, which is no click.</param>
    /// <returns>Whether it is the second press of a double click, or a further one.</returns>
    public bool Press(uint pointer, double x, double y, long time, long doubleClick, bool extends)
    {
        var again = _last is { } last && time - last.Time <= doubleClick && IsNear(x, y, last.X, last.Y);
        _last = (x, y, time);
        _pressed = again || extends ? null : (pointer, x, y, time);
        return again;
    }

    /// <summary>The button went up again.</summary>
    /// <param name="pointer">The pointer.</param>
    /// <param name="x">Where, from the left of the text.</param>
    /// <param name="y">Where, from the top of the text.</param>
    /// <param name="time">When, in milliseconds.</param>
    /// <param name="touch">Whether it was a finger.</param>
    /// <param name="click">Where the press began if it was a click, otherwise null.</param>
    /// <returns>Whether this ended a press that could have been a click.</returns>
    public bool Release(uint pointer, double x, double y, long time, bool touch, out (double X, double Y)? click)
    {
        click = null;
        if (_last is { } last && !IsNear(x, y, last.X, last.Y)) _last = null;
        if (_pressed is not { } pressed || pressed.Pointer != pointer) return false;
        _pressed = null;
        if (IsNear(x, y, pressed.X, pressed.Y) && !(touch && time - pressed.Time > Resting)) click = (pressed.X, pressed.Y);
        return true;
    }

    /// <summary>Another button was used, or Windows took the pointer away. The next press is a first one.</summary>
    public void Reset() { _pressed = null; _last = null; }

    private static bool IsNear(double x, double y, double otherX, double otherY) => Math.Abs(x - otherX) <= Steady && Math.Abs(y - otherY) <= Steady;
}
