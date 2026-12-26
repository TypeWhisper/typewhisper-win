using TypeWhisper.Presentation;
using TypeWhisper.WinUI;
using Xunit;

public sealed class ShortcutProblemsTests : IDisposable
{
    private const string Refused = "CTRL+SHIFT+D is unavailable. Your previous shortcuts are unchanged.";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"typewhisper-shortcut-problems-{Guid.NewGuid():N}.txt");
    public void Dispose() => File.Delete(_path);

    // Another app holds some shortcuts, and lets go of them later.
    private sealed class Backend(params string[] taken) : IShortcutRegistrationBackend
    {
        internal HashSet<string> Elsewhere { get; } = [.. taken];
        internal string? Taken { get; private set; }
        public string Value { get; private set; } = "";
        public string? TryChange(string value)
        {
            Taken = value.Split(',').FirstOrDefault(Elsewhere.Contains);
            if (Taken is not null) return Refused;
            Value = value;
            return null;
        }
    }

    [Fact]
    public void ATakenShortcutStaysVisibleAndNamesTheOtherApp()
    {
        var problems = new ShortcutProblems();
        problems.Loaded(GlobalShortcuts.MainDictation, "Ctrl+Shift+D", Refused, "CTRL+SHIFT+D");
        Assert.Equal("CTRL+SHIFT+D", problems.Shown(GlobalShortcuts.MainDictation, ""));
        var problem = Assert.IsType<ShortcutProblem>(problems.Blocking);
        Assert.Equal("CTRL+SHIFT+D", problem.Chord);
        // Nothing stayed unchanged at startup, so those words are only for a change.
        Assert.Equal("Ctrl + Shift + D is used by another app.", problem.Reason);
        Assert.Empty(problems.Others);
    }

    [Fact]
    public void OfSeveralShortcutsTheTakenOneIsNamed()
    {
        var problems = new ShortcutProblems();
        var problem = problems.Loaded(GlobalShortcuts.MainDictation, "F9,CTRL+ALT+K", Refused, "CTRL+ALT+K")!;
        Assert.Equal("F9,CTRL+ALT+K", problem.Saved);
        Assert.Equal("CTRL+ALT+K", problem.Chord);
        Assert.StartsWith("Ctrl + Alt + K ", problem.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a shortcut")]
    [InlineData("CTRL+SHIFT+D,\u0007")]
    public void TextThatIsNoShortcutIsNotShownAsOne(string saved)
    {
        var problems = new ShortcutProblems();
        var problem = problems.Loaded(GlobalShortcuts.PushToTalk, saved, "Could not be loaded.", null)!;
        Assert.Equal(("", "", "Could not be loaded."), (problem.Saved, problem.Chord, problem.Reason));
        Assert.Equal("", problems.Shown(GlobalShortcuts.PushToTalk, ""));
    }

    [Fact]
    public void WhileAnotherShortcutWorksOnlyTheMainOneIsMentionedOnTheStartPage()
    {
        var problems = new ShortcutProblems();
        problems.Loaded(GlobalShortcuts.HoldOnly, "F8", Refused, "F8");
        Assert.Equal(GlobalShortcuts.HoldOnly, problems.ForStart(anotherWorks: false)?.Key);
        Assert.Null(problems.ForStart(anotherWorks: true));
        problems.Loaded(GlobalShortcuts.MainDictation, "F9", Refused, "F9");
        Assert.Equal(GlobalShortcuts.MainDictation, problems.ForStart(anotherWorks: true)?.Key);
        Assert.Equal(GlobalShortcuts.MainDictation, problems.Blocking?.Key);
        Assert.Equal(["F8 is used by another app."], problems.Others);
    }

    [Fact]
    public void AShortcutThatStartsNoDictationDoesNotBlockOne()
    {
        var problems = new ShortcutProblems();
        problems.Loaded(GlobalShortcuts.WorkflowPalette, "CTRL+ALT+P", Refused, "CTRL+ALT+P");
        Assert.Null(problems.Blocking);
        Assert.Null(problems.ForStart(anotherWorks: false));
        Assert.Equal("CTRL+ALT+P", problems.Shown(GlobalShortcuts.WorkflowPalette, ""));
        Assert.Single(problems.Others);
        problems.Solved(GlobalShortcuts.WorkflowPalette);
        Assert.Empty(problems.Others);
        Assert.Equal("", problems.Shown(GlobalShortcuts.WorkflowPalette, ""));
    }

    [Fact]
    public void TheFileStaysUntilTheUserChangesTheShortcutAndTheSameOneCanBeTakenAgain()
    {
        File.WriteAllText(_path, "CTRL+SHIFT+D");
        var backend = new Backend("CTRL+SHIFT+D", "F9");
        var settings = new PersistedShortcut(_path, backend, _ => null, "Recording shortcuts");
        Assert.Equal(Refused, settings.Initialize());
        Assert.Equal(("", "CTRL+SHIFT+D", "CTRL+SHIFT+D"), (settings.Value, settings.Saved, backend.Taken));
        // A refused choice leaves the file and what the settings show alone.
        Assert.NotNull(settings.Save("F9"));
        Assert.Equal("CTRL+SHIFT+D", settings.Saved);
        Assert.Equal("CTRL+SHIFT+D", File.ReadAllText(_path));

        backend.Elsewhere.Clear();
        Assert.Null(settings.Save("CTRL+SHIFT+D"));
        Assert.Equal("CTRL+SHIFT+D", settings.Value);
        Assert.Null(settings.Save(""));
        Assert.Equal(("", ""), (settings.Saved, File.ReadAllText(_path)));
    }

    [Fact]
    public void EveryPlaceSaysWhichShortcutIsTaken()
    {
        const string reason = "Ctrl + Shift + D is used by another app.";
        var view = new ReadinessView(DictationReadiness.ShortcutUnavailable, Detail: reason);
        Assert.Equal(reason, ReadinessTexts.Why(view));
        Assert.Equal("Shortcut unavailable", ReadinessTexts.Title(view.State));
        Assert.Equal("Shortcut unavailable", ReadinessTexts.Waiting(view.State, loadingModel: false));
        Assert.Equal("Choose another", ReadinessTexts.Action(view.State));
        Assert.Equal("No shortcut yet", ReadinessTexts.Why(new(DictationReadiness.NoShortcut)));

        var small = FlyoutSettings.Shortcut("CTRL+SHIFT+D", problem: reason);
        Assert.Equal((reason, true), (small.Value, small.Problem));
        Assert.NotEqual(small, FlyoutSettings.Shortcut("CTRL+SHIFT+D"));
    }
}
