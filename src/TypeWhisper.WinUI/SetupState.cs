using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>Where setup is. Finished setups are stored as step 4, as before setup had four steps.</summary>
internal sealed class SetupState(SetupPreferencesStore store, int? start = null)
{
    internal const int Welcome = 0, Engine = 1, Shortcut = 2, Dictation = 3, Count = 4;
    // Someone who looks at setup again has finished it. It must not come back by itself at the next start.
    private readonly bool _finished = store.Current.Completed;
    internal int Step { get; private set; } = start ?? (store.Current.Completed ? Welcome : Math.Min(store.Current.Step, Dictation));
    internal string? MoveTo(int step)
    {
        step = Math.Clamp(step, Welcome, Dictation);
        var error = _finished ? null : store.Save(step);
        if (error is null) Step = step;
        return error;
    }
    internal string? Complete() => store.Save(4, completed: true);
}
