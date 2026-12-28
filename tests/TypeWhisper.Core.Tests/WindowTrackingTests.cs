using System.Text.RegularExpressions;

namespace TypeWhisper.Core.Tests;

// Leaving the app closes every window it knows. One it does not know can keep the app running without a window.
public sealed partial class WindowTrackingTests
{
    [Fact]
    public void EveryWindowIsKnownFromItsFirstLine()
    {
        var windows = Repository.SourceFiles("src/TypeWhisper.WinUI", "*.cs").Select(file => (File: Path.GetFileName(file), Text: File.ReadAllText(file)))
            .SelectMany(source => WindowClass().Matches(source.Text).Select(match => (source.File, source.Text, Name: match.Groups[1].Value))).ToArray();

        Assert.True(windows.Length > 10);
        Assert.Empty(windows.Where(window => !Regex.IsMatch(window.Text,
            $@"(internal|private|public) {window.Name}\([^\n]*\n    \{{\r?\n        this\.Track\(\);")).Select(window => window.File));
        // One that names its base only in XAML, or has no class of its own, would not be found above.
        Assert.Empty(Repository.SourceFiles("src/TypeWhisper.WinUI", "*.xaml").Where(file => File.ReadAllText(file).Contains("<Window"))
            .Select(file => Path.GetFileNameWithoutExtension(file)).Except(windows.Select(window => window.Name)));
        Assert.DoesNotContain(Repository.SourceFiles("src/TypeWhisper.WinUI", "*.cs"), file => UnnamedWindow().IsMatch(File.ReadAllText(file)));
    }

    [Fact]
    public void TheAppClosesItsWindowsBeforeItExits()
    {
        var app = File.ReadAllText(Path.Combine(Repository.Root(), "src", "TypeWhisper.WinUI", "App.xaml.cs"));

        Assert.Matches(@"WindowEvents\.CloseAll\(\);\r?\n        AppDiagnostics\.Flush\([^\n]*\);\r?\n        Exit\(\);", app);
        // The second start and the layout probe have no window yet.
        Assert.Equal(3, Regex.Count(app, @"\bExit\(\);"));
        Assert.DoesNotMatch(@"\bExit,", app);
    }

    [GeneratedRegex(@"class (\w+)[^\n:{]* : ([\w.]+\.)?Window(Ex)?\b")]
    private static partial Regex WindowClass();

    [GeneratedRegex(@"\bnew ([\w.]+\.)?Window(Ex)?\s*[({]")]
    private static partial Regex UnnamedWindow();
}
