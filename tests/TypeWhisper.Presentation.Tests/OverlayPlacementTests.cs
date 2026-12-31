using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class OverlayPlacementTests
{
    // A second display to the left of the first one, with the taskbar at the bottom.
    private static readonly OverlayBounds Work = new(-1920, 0, 1920, 1040);
    private static readonly OverlayPreferences Layout = OverlayPreferences.Default;

    // The pill without the room for its shadow.
    private static OverlayBounds Pill(OverlayBounds window, double scale)
    {
        var edge = (int)Math.Round(OverlayPlacement.Edge * scale);
        return new(window.X + edge, window.Y + edge, window.Width - 2 * edge, window.Height - 2 * edge);
    }

    [Theory]
    [InlineData(0, -1920, 0)]
    [InlineData(1, -1180, 0)]
    [InlineData(2, -440, 0)]
    [InlineData(3, -1920, 860)]
    [InlineData(4, -1180, 860)]
    [InlineData(5, -440, 860)]
    public void AnAnchorKeepsTheWindowAtItsEdge(int anchor, int x, int y) =>
        Assert.Equal(new OverlayBounds(x, y, 440, 180), OverlayPlacement.Window(Work, Layout with { Anchor = (OverlayAnchor)anchor }, 400, 140, 1));

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void DroppedAtAFreePlaceItStaysThereAndGrowsAwayFromItsEdge(double scale)
    {
        foreach (var (x, y) in new[] { (-1500, 200), (-1300, 640) })
        {
            var pill = new OverlayBounds(x, y, (int)(300 * scale), (int)(40 * scale));
            var chosen = OverlayPlacement.Drop(Work, pill, Layout, scale);
            Assert.NotNull(chosen.Place);
            var small = Pill(OverlayPlacement.Window(Work, chosen, 300, 40, scale), scale);
            Assert.InRange(small.X - pill.X, -1, 1);
            Assert.InRange(small.Y - pill.Y, -1, 1);

            var tall = Pill(OverlayPlacement.Window(Work, chosen, 300, 140, scale), scale);
            Assert.Equal(chosen.AtTop ? small.Y : small.Bottom, chosen.AtTop ? tall.Y : tall.Bottom);
        }
    }

    [Fact]
    public void CloseToAnAnchorItGoesBackToIt()
    {
        foreach (var scale in new[] { 1.0, 1.75 })
            foreach (var anchor in Enum.GetValues<OverlayAnchor>())
            {
                var pill = Pill(OverlayPlacement.Window(Work, Layout with { Anchor = anchor }, 300, 40, scale), scale);
                var moved = OverlayPlacement.Drop(Work, pill with { X = pill.X + 15, Y = pill.Y - 15 }, Layout with { Place = new(0.3, 0.3) }, scale);
                Assert.Equal((anchor, null), (moved.Anchor, moved.Place));
            }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(0, 0.49)]
    [InlineData(1, 0.5)]
    public void ThePillNeverLeavesTheDisplay(double x, double y)
    {
        foreach (var scale in new[] { 1.0, 1.5 })
        {
            var pill = Pill(OverlayPlacement.Window(Work, Layout with { Place = new(x, y) }, 400, 200, scale), scale);
            Assert.True(pill.X >= Work.X && pill.Right <= Work.Right && pill.Y >= Work.Y && pill.Bottom <= Work.Bottom, pill.ToString());
        }
    }

    [Fact]
    public void AWindowLargerThanTheDisplayFillsIt()
    {
        var small = new OverlayBounds(0, 0, 640, 360);
        Assert.Equal(small, OverlayPlacement.Window(small, Layout, 900, 700, 1));
        var placed = OverlayPlacement.Window(small, Layout with { Place = new(0.9, 0.9) }, 900, 700, 1);
        Assert.Equal((640, 360), (placed.Width, placed.Height));
    }

    // Both sides move, so the nearer edge of the display is the limit.
    [Theory]
    [InlineData(760, 1880)]
    [InlineData(8, 376)]
    [InlineData(1512, 376)]
    public void AFreePillGrowsOnlyToTheNearerEdge(int x, double room) =>
        Assert.Equal(room, OverlayPlacement.RoomAround(new(0, 0, 1920, 1040), new(x, 100, 400, 60), 1));

    // The corner is at the free end of the pill. In the middle both sides move, so the corner stays under the pointer.
    [Theory]
    [InlineData(0, false, 50, -40, 450, 7)]
    [InlineData(1, false, 50, -40, 500, 7)]
    [InlineData(2, false, -50, -40, 450, 7)]
    [InlineData(1, true, 50, 40, 500, 7)]
    [InlineData(1, false, -500, 500, 320, 2)]
    [InlineData(1, false, 900, -900, 700, 14)]
    public void TheCornerChangesWidthAndLines(int side, bool atTop, double dx, double dy, double width, int lines) =>
        Assert.Equal((width, lines), OverlayPlacement.Resize(400, 5, side, atTop, dx, dy, 20, 700));
}
