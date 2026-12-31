using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class TextPressesTests
{
    private readonly TextPresses _presses = new();
    private bool Press(double x, long time, uint pointer = 1, bool extends = false) => _presses.Press(pointer, x, 10, time, 500, extends);
    private (double X, double Y)? Release(double x, long time, uint pointer = 1, bool touch = false) =>
        _presses.Release(pointer, x, 10, time, touch, out var click) ? click : null;

    [Fact]
    public void A_click_counts_where_it_began_even_if_the_hand_moves_a_little()
    {
        Assert.False(Press(100, 0));
        Assert.Equal((100, 10), Release(106, 80));
    }

    [Fact]
    public void A_click_right_after_dragging_is_the_first_one()
    {
        Press(100, 0);
        Assert.Null(Release(180, 200));
        // At once and where the dragging began: neither the second of two clicks nor lost.
        Assert.False(Press(100, 260));
        Assert.Equal((100, 10), Release(100, 320));
    }

    [Fact]
    public void A_click_where_the_dragging_ended_is_the_first_one_too()
    {
        Press(100, 0);
        Release(180, 200);
        Assert.False(Press(180, 260));
        Assert.Equal((180, 10), Release(180, 320));
    }

    [Fact]
    public void Two_quick_clicks_are_told_from_two_slow_ones_and_from_two_places()
    {
        Press(100, 0); Release(100, 50);
        Assert.True(Press(103, 300));
        Assert.Null(Release(103, 350));
        // A third one still belongs to them.
        Assert.True(Press(103, 600)); Release(103, 650);
        Assert.False(Press(103, 1200)); Release(103, 1250);
        Assert.False(Press(150, 1400));
        Assert.NotNull(Release(150, 1450));
    }

    [Fact]
    public void Making_a_selection_longer_or_resting_a_finger_is_no_click()
    {
        Press(100, 0, extends: true);
        Assert.Null(Release(100, 50));
        Press(300, 2000);
        Assert.Null(Release(300, 2600, touch: true));
        Press(500, 4000);
        Assert.NotNull(Release(500, 4600));
    }

    [Fact]
    public void After_another_button_or_a_lost_pointer_the_next_click_is_a_first_one()
    {
        Press(100, 0);
        _presses.Reset();
        Assert.Null(Release(100, 50));
        Assert.False(Press(100, 100));
        Assert.Null(Release(100, 150, pointer: 2));
        Assert.NotNull(Release(100, 150));
    }
}
