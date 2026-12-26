using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class OpenWindowsTests
{
    private readonly List<string> _closed = [];
    private readonly List<Exception> _failures = [];
    private readonly OpenWindows<string> _windows;
    private Action<string> _closing = _ => { };

    // Like in the app, a window leaves the list while it closes.
    public OpenWindowsTests() => _windows = new(window =>
    {
        _windows!.Remove(window);
        _closed.Add(window);
        _closing(window);
    }, _failures.Add);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(8)]
    public void NoWindowIsLeftOverNewestFirst(int count)
    {
        var windows = Enumerable.Range(1, count).Select(number => $"window {number}").ToArray();
        foreach (var window in windows) _windows.Add(window);

        _windows.CloseAll();

        Assert.Equal(windows.Reverse(), _closed);
    }

    [Fact]
    public void AWindowThatWasClosedBeforeIsLeftAlone()
    {
        _windows.Add("main"); _windows.Add("notice"); _windows.Add("settings");
        _windows.Remove("notice");

        _windows.CloseAll();

        Assert.Equal(["settings", "main"], _closed);
    }

    [Fact]
    public void AWindowThatClosesAnotherOneOrOpensOneIsNoProblem()
    {
        _windows.Add("main"); _windows.Add("live text"); _windows.Add("overlay");
        _closing = window =>
        {
            if (window == "overlay") { _windows.Remove("live text"); _closed.Add("live text"); }
            if (window == "main") _windows.Add("late");
        };

        _windows.CloseAll();

        Assert.Equal(["overlay", "live text", "main", "late"], _closed);
    }

    [Fact]
    public void AWindowThatFailsToCloseDoesNotKeepTheOthersOpen()
    {
        _windows.Add("main"); _windows.Add("broken"); _windows.Add("settings");
        _closing = window => { if (window == "broken") throw new InvalidOperationException(); };

        _windows.CloseAll();

        Assert.Equal(["settings", "broken", "main"], _closed);
        Assert.Single(_failures);
    }
}
