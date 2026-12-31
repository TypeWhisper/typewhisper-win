using TypeWhisper.Presentation;
using Xunit;

public sealed class WindowPlacementTests : IDisposable
{
    private static readonly DisplayWorkArea Main = new(0, 0, 1920, 1032, 1);
    private static readonly DisplayWorkArea Right = new(1920, 0, 3840, 2112, 1.5);
    private readonly string _directory = Path.Join(Path.GetTempPath(), "typewhisper-window-placement-" + Guid.NewGuid().ToString("N"));
    private string File => Path.Join(_directory, "settings-window.json");

    [Fact]
    public void AWindowReturnsToItsPlace() =>
        Assert.Equal(new WindowBounds(100, 80, 1100, 800), new WindowPlacement(100, 80, 1100, 800).Fit([Main, Right]));

    [Fact]
    public void ThePlacementKeepsTheSizeForEveryScaling()
    {
        var placement = WindowPlacement.From(new(2100, 300, 1650, 1200), 1.5, maximized: true);
        Assert.Equal(new WindowPlacement(2100, 300, 1100, 800, true), placement);
        Assert.Equal(new WindowBounds(2100, 300, 1650, 1200), placement.Fit([Main, Right]));
        // The display now shows everything twice as large.
        Assert.Equal(new WindowBounds(2100, 300, 2200, 1600), placement.Fit([Main, Right with { Scale = 2 }]));
    }

    [Fact]
    public void AWindowOnADisplayThatIsGoneHasNoPlace() =>
        Assert.Null(new WindowPlacement(2100, 300, 1100, 800).Fit([Main]));

    [Fact]
    public void AWindowThatShowsOnlyACornerHasNoPlace() =>
        Assert.Null(new WindowPlacement(1800, 900, 1100, 800).Fit([Main]));

    [Fact]
    public void AWindowIsMovedAndShrunkUntilItIsVisible()
    {
        Assert.Equal(new WindowBounds(820, 232, 1100, 800), new WindowPlacement(1300, 400, 1100, 800).Fit([Main]));
        Assert.Equal(new WindowBounds(0, 0, 1920, 1032), new WindowPlacement(-20, -30, 2600, 1400).Fit([Main]));
    }

    [Fact]
    public void ANewWindowGrowsWithTheScalingAndStaysOnItsDisplay()
    {
        Assert.Equal(new WindowBounds(2000, 100, 1020, 780), WindowPlacement.At(Right, 2000, 100, 680, 520));
        // A notebook at 200 %: 1366 x 720 pixels are left.
        Assert.Equal(new WindowBounds(6, 0, 1360, 720), WindowPlacement.At(new(0, 0, 1366, 720, 2), 300, 200, 680, 520));
    }

    [Fact]
    public void TheSmallestSizeFitsOnTheDisplay()
    {
        Assert.Equal((1110, 780), WindowPlacement.Smallest(Right, 740, 520));
        Assert.Equal((1366, 720), WindowPlacement.Smallest(new(0, 0, 1366, 720, 2), 740, 520));
    }

    [Fact]
    public void AWindowBetweenTwoDisplaysGoesToTheOneThatShowsMore() =>
        Assert.Equal(new WindowBounds(1920, 100, 1650, 1200), new WindowPlacement(1700, 100, 1100, 800).Fit([Main, Right]));

    [Fact]
    public void WithoutADisplayThereIsNoPlace() => Assert.Null(new WindowPlacement(0, 0, 1100, 800).Fit([]));

    [Fact]
    public void ANewWindowOpensInTheMiddle()
    {
        Assert.Equal(new WindowBounds(400, 116, 1120, 800), WindowPlacement.Center(Main, 1120, 800));
        Assert.Equal(new WindowBounds(1920 + 1080, 456, 1680, 1200), WindowPlacement.Center(Right, 1120, 800));
        // A small display keeps some room around the window.
        Assert.Equal(new WindowBounds(24, 24, 976, 552), WindowPlacement.Center(new(0, 0, 1024, 600, 1), 1120, 800));
    }

    [Fact]
    public void ASavedPlacementSurvivesReload()
    {
        Assert.Null(WindowPlacement.Read(File));
        var placement = new WindowPlacement(-1900, 40, 980.5, 700, true);
        Assert.True(placement.Save(File));
        Assert.Equal(placement, WindowPlacement.Read(File));
    }

    [Fact]
    public void AWindowOnASmallAndStronglyEnlargedDisplayComesBack()
    {
        var bounds = WindowPlacement.Center(new(0, 0, 1024, 600, 3), 1120, 800);
        var placement = WindowPlacement.From(bounds, 3, maximized: true);
        Assert.True(placement.Save(File));
        Assert.Equal(placement, WindowPlacement.Read(File));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"X\":10,\"Y\":10}")]
    [InlineData("{\"X\":10,\"Y\":10,\"Width\":0,\"Height\":700}")]
    [InlineData("{\"X\":10,\"Y\":10,\"Width\":900,\"Height\":1e300}")]
    public void AnUnusableFileIsIgnored(string content)
    {
        Directory.CreateDirectory(_directory);
        System.IO.File.WriteAllText(File, content);
        Assert.Null(WindowPlacement.Read(File));
    }

    [Fact]
    public void AFailedSaveChangesNothing()
    {
        Directory.CreateDirectory(File);
        Assert.False(new WindowPlacement(0, 0, 900, 700).Save(File));
        Assert.Null(WindowPlacement.Read(File));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
