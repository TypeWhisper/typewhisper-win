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
        public string? Taken { get; private set; }
        internal string? Broken { get; init; }
        public string Value { get; private set; } = "";
        public string? TryChange(string value)
        {
            Taken = value.Split(',').FirstOrDefault(Elsewhere.Contains);
            if (Taken is not null) return Refused;
            if (value.Split(',').Contains(Broken)) return "The mouse cannot be used.";
            Value = value;
            return null;
        }
    }

    private static RefusedShortcut[] TakenOnes(params string[] chords) => [.. chords.Select(chord => new RefusedShortcut(chord, Refused, true))];

    [Fact]
    public void ATakenShortcutStaysVisibleAndNamesTheOtherApp()
    {
        var problems = new ShortcutProblems();
        problems.Loaded(GlobalShortcuts.MainDictation, "Ctrl+Shift+D", TakenOnes("CTRL+SHIFT+D"), Refused);
        Assert.Equal("CTRL+SHIFT+D", problems.Shown(GlobalShortcuts.MainDictation, ""));
        var problem = Assert.IsType<ShortcutProblem>(problems.Blocking);
        Assert.Equal("CTRL+SHIFT+D", problem.Chord);
        // Nothing stayed unchanged at startup, so those words are only for a change.
        Assert.Equal("Ctrl + Shift + D is used by another app.", problem.Reason);
        Assert.False(problems.AnyOther);
    }

    [Fact]
    public void OfSeveralShortcutsTheTakenOneIsNamed()
    {
        var problems = new ShortcutProblems();
        var problem = problems.Loaded(GlobalShortcuts.MainDictation, "F9,CTRL+ALT+K", TakenOnes("CTRL+ALT+K"), Refused)!;
        Assert.Equal(("F9,CTRL+ALT+K", "F9"), (problem.Saved, problem.Working));
        Assert.Equal("F9,CTRL+ALT+K", problems.Shown(GlobalShortcuts.MainDictation, "F9"));
        Assert.Equal("CTRL+ALT+K", problem.Chord);
        Assert.Equal("Ctrl + Alt + K is used by another app.", problem.Reason);
        problem = problems.Loaded(GlobalShortcuts.MainDictation, "F9,CTRL+ALT+K,F8", TakenOnes("F9", "F8"), Refused)!;
        Assert.Equal(("F9", "CTRL+ALT+K", "Used by other apps: F9, F8."), (problem.Chord, problem.Working, problem.Reason));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a shortcut")]
    [InlineData("CTRL+SHIFT+D,\u0007")]
    public void TextThatIsNoShortcutIsNotShownAsOne(string saved)
    {
        var problems = new ShortcutProblems();
        var problem = problems.Loaded(GlobalShortcuts.PushToTalk, saved, [], "Could not be loaded.")!;
        Assert.Equal(("", "", "Could not be loaded."), (problem.Saved, problem.Chord, problem.Reason));
        Assert.Equal("", problems.Shown(GlobalShortcuts.PushToTalk, ""));
    }

    [Fact]
    public void WhileAnotherShortcutWorksOnlyTheMainOneIsMentionedOnTheStartPage()
    {
        var problems = new ShortcutProblems();
        problems.Loaded(GlobalShortcuts.HoldOnly, "F8", TakenOnes("F8"), Refused);
        Assert.Equal(GlobalShortcuts.HoldOnly, problems.ForStart(anotherWorks: false)?.Key);
        Assert.Null(problems.ForStart(anotherWorks: true));
        problems.Loaded(GlobalShortcuts.MainDictation, "F9", TakenOnes("F9"), Refused);
        Assert.Equal(GlobalShortcuts.MainDictation, problems.ForStart(anotherWorks: true)?.Key);
        Assert.Equal(GlobalShortcuts.MainDictation, problems.Blocking?.Key);
        Assert.True(problems.AnyOther);
    }

    [Fact]
    public void AShortcutThatStartsNoDictationDoesNotBlockOne()
    {
        var problems = new ShortcutProblems();
        problems.Loaded(GlobalShortcuts.WorkflowPalette, "CTRL+ALT+P", TakenOnes("CTRL+ALT+P"), Refused);
        Assert.Null(problems.Blocking);
        Assert.Null(problems.ForStart(anotherWorks: false));
        Assert.Equal("CTRL+ALT+P", problems.Shown(GlobalShortcuts.WorkflowPalette, ""));
        Assert.True(problems.AnyOther);
        // A refused choice changes nothing, one that applies does.
        problems.Changed(GlobalShortcuts.WorkflowPalette, "CTRL+ALT+P", TakenOnes("CTRL+ALT+P"), Refused);
        Assert.True(problems.AnyOther);
        problems.Changed(GlobalShortcuts.WorkflowPalette, "", [], null);
        Assert.False(problems.AnyOther);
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

        var small = FlyoutSettings.Shortcut("CTRL+SHIFT+D", problem: ShortcutProblem.Of("", ["CTRL+SHIFT+D"], TakenOnes("CTRL+SHIFT+D")));
        Assert.Equal((reason, true), (small.Value, small.Problem));
        Assert.NotEqual(small, FlyoutSettings.Shortcut("CTRL+SHIFT+D"));
        var partly = FlyoutSettings.Shortcut("CTRL+SHIFT+D,F9", problem: ShortcutProblem.Of("", ["CTRL+SHIFT+D", "F9"], TakenOnes("CTRL+SHIFT+D")));
        Assert.Equal("F9\n" + reason, partly.Value);
    }

    [Theory]
    [InlineData("F7", "F8,F9")]
    [InlineData("F8", "F7,F9")]
    [InlineData("F9", "F7,F8")]
    [InlineData("F7,F9", "F8")]
    [InlineData("F7,F8,F9", "")]
    public void TheOtherShortcutsOfAnActionWork(string taken, string working)
    {
        File.WriteAllText(_path, "F7,F8,F9");
        var written = File.GetLastWriteTimeUtc(_path);
        var settings = new PersistedShortcut(_path, new Backend(taken.Split(',')), _ => null, "Recording shortcuts");
        Assert.Equal(Refused, settings.Initialize());
        Assert.Equal((working, "F7,F8,F9"), (settings.Value, settings.Saved));
        Assert.Equal(taken.Split(','), settings.Refused.Select(refused => refused.Chord));
        Assert.Equal(("F7,F8,F9", written), (File.ReadAllText(_path), File.GetLastWriteTimeUtc(_path)));
    }

    [Fact]
    public void ATakenShortcutStaysSavedUntilTheUserRemovesIt()
    {
        File.WriteAllText(_path, "F7,F8");
        var backend = new Backend("F7", "F10");
        var settings = new PersistedShortcut(_path, backend, _ => null, "Recording shortcuts");
        settings.Initialize();
        Assert.Null(settings.Save("F7,F8,F9"));
        Assert.Equal(("F8,F9", "F7,F8,F9"), (settings.Value, File.ReadAllText(_path)));
        // A new one that is taken as well makes the whole change fail.
        Assert.Equal(Refused, settings.Save("F7,F8,F10"));
        Assert.Equal(("F8,F9", "F7,F8,F9"), (settings.Value, File.ReadAllText(_path)));
        Assert.Equal("F7", Assert.Single(settings.Refused).Chord);
        Assert.Null(settings.Save("F8,F9"));
        Assert.Equal(("F8,F9", "F8,F9"), (settings.Value, File.ReadAllText(_path)));
        Assert.Empty(settings.Refused);
    }

    [Fact]
    public void ATakenShortcutWorksAgainWithTheNextChangeOnceTheOtherAppIsClosed()
    {
        File.WriteAllText(_path, "F7,F8");
        var backend = new Backend("F7");
        var settings = new PersistedShortcut(_path, backend, _ => null, "Recording shortcuts");
        settings.Initialize();
        // Choosing the same keys asks once more.
        Assert.Equal(Refused, settings.Save("F7,F8"));
        Assert.Equal(("F8", "F7,F8"), (settings.Value, File.ReadAllText(_path)));
        backend.Elsewhere.Clear();
        Assert.Equal("F8", settings.Value);
        Assert.Null(settings.Save("F7,F8"));
        Assert.Equal("F7,F8", settings.Value);
        Assert.Empty(settings.Refused);
    }

    [Fact]
    public void AFailedSaveLeavesTheTakenShortcutAsItWas()
    {
        File.WriteAllText(_path, "F7,F8");
        var backend = new Backend("F7");
        var settings = new PersistedShortcut(_path, backend, _ => null, "Recording shortcuts");
        settings.Initialize();
        backend.Elsewhere.Clear();
        // A folder in place of the file makes saving fail on every system.
        File.Delete(_path); Directory.CreateDirectory(_path);
        try { Assert.NotNull(settings.Save("F7,F9")); }
        finally { Directory.Delete(_path); }
        Assert.Equal(("F8", "F7,F8"), (settings.Value, settings.Saved));
        Assert.Equal("F7", Assert.Single(settings.Refused).Chord);
    }

    // The main shortcut keeps its own file, and loads again only with a change.
    [Fact]
    public void LoadingKeepsWhatWorksAndEndsWhatIsNoLongerWanted()
    {
        var backend = new Backend("F9") { Broken = "MOUSE4" };
        var shortcuts = new SavedShortcuts(backend);
        shortcuts.Load("F7,F8");
        Assert.Equal(("F7,F8", "F7,F8"), (shortcuts.Registered, shortcuts.Value));
        shortcuts.Load("MOUSE4,F8,F9,F10");
        Assert.Equal(("F8,F10", "MOUSE4,F8,F9,F10"), (shortcuts.Registered, shortcuts.Value));
        Assert.Equal([("MOUSE4", false), ("F9", true)], shortcuts.Refused.Select(refused => (refused.Chord, refused.Taken)));
        // Also when the only one that is left is refused.
        shortcuts.Load("F9");
        Assert.Equal(("", "F9"), (shortcuts.Registered, shortcuts.Value));
        Assert.Equal(("F9", true), (Assert.Single(shortcuts.Refused).Chord, shortcuts.Refused[0].Taken));
        shortcuts.Load("F8");
        shortcuts.Load("");
        Assert.Equal(("", ""), (shortcuts.Registered, shortcuts.Value));
        Assert.Empty(shortcuts.Refused);
    }
}
