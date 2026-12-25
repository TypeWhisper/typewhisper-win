using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>Where setup is. Finished setups are stored as step 4, as before setup had four steps.</summary>
internal sealed class SetupState(SetupPreferencesStore store)
{
    internal const int Welcome = 0, Engine = 1, Shortcut = 2, Dictation = 3, Count = 4;
    internal int Step { get; private set; } = store.Current.Completed ? Welcome : Math.Min(store.Current.Step, Dictation);
    internal string? MoveTo(int step)
    {
        var error = store.Save(Math.Clamp(step, Welcome, Dictation));
        if (error is null) Step = store.Current.Step;
        return error;
    }
    internal string? Complete() => store.Save(4, completed: true);
}
