using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// UI-thread owner: native registration and the persisted workflow catalog change together.
internal sealed class WorkflowShortcutCatalog(ManualWorkflowStore store, IShortcutRegistrationBackend backend,
    Func<string, string?> reservedConflict)
{
    private readonly SavedShortcuts _shortcuts = new(backend);
    // Also the shortcuts that do not work: one can work again after a change.
    private Dictionary<string, Workflow> _active = new(StringComparer.Ordinal);
    internal string? Error { get; private set; }
    internal string ActiveValue => backend.Value;
    internal static string Canonical(string value) => string.Join(",", ShortcutRules.Split(value)
        .Select(ShortcutRules.Normalize).Distinct(StringComparer.Ordinal));

    /// <summary>Registers the saved shortcuts. One that another app uses does not keep the others from working.</summary>
    /// <returns>Null, or what does not work and in which workflow.</returns>
    internal string? Initialize()
    {
        try { Apply(store.Read(), () => { }, load: true); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Error = Loc.T("Workflow shortcuts are unavailable. {0}", ex.Message); }
        var problems = Problems;
        return problems.Count == 0 ? null : string.Join("\n", problems.Select(item => item.Name + ": " + item.Problem.Reason));
    }

    /// <summary>What is wrong with the saved shortcuts of workflows, by their names.</summary>
    internal IReadOnlyList<(string Name, ShortcutProblem Problem)> Problems => [.. _active.Values.DistinctBy(workflow => workflow.Id)
        .Select(workflow => (workflow.Name, Problem: ProblemOf(workflow.Id)!)).Where(item => item.Problem is not null)];

    /// <summary>What is wrong with the saved shortcuts of a workflow, or null when all work.</summary>
    /// <param name="value">The shortcuts it is about, when the user is just changing them.</param>
    internal ShortcutProblem? ProblemOf(string id, string? value = null)
    {
        var saved = _active.Where(binding => binding.Value.Id == id).Select(binding => binding.Key).ToArray();
        if (value is not null) saved = [.. saved.Intersect(ShortcutRules.Split(Canonical(value)))];
        return ShortcutProblem.Of(GlobalShortcuts.Workflows, saved, [.. _shortcuts.Refused.Where(refused => saved.Contains(refused.Chord))]);
    }

    internal Workflow? Resolve(string chord) => _active.TryGetValue(ShortcutRules.Normalize(chord), out var workflow)
        ? Snapshot(workflow) : null;

    internal string? ValidateDraft(string id, string value, bool enabled)
    {
        try
        {
            ValidateValue(value);
            if (!enabled) return null;
            var other = store.Read().Where(w => w.Id != id).ToArray();
            var bindings = Build(other);
            foreach (var chord in ShortcutRules.Split(Canonical(value)))
            {
                if (reservedConflict(chord) is { } conflict) return conflict;
                if (bindings.TryGetValue(chord, out var owner)) return Loc.T("Already used by {0}.", owner.Name);
            }
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return ex.Message; }
    }

    internal void Save(Workflow workflow)
    {
        var items = store.Read().Where(w => w.Id != workflow.Id).Append(workflow).ToArray();
        Apply(items, () => store.Save(workflow, allowAutomatic: true));
    }

    internal Workflow SetEnabled(string id, bool enabled)
    {
        var items = store.Read();
        Workflow? updated = null;
        Apply(items.Select(w => w.Id == id ? w with { IsEnabled = enabled } : w).ToArray(),
            () => updated = store.SetEnabled(id, enabled));
        return updated!;
    }

    internal void Delete(string id) => Apply(store.Read().Where(w => w.Id != id).ToArray(),
        () => store.Delete(id, allowAutomatic: true));

    private void Apply(IReadOnlyList<Workflow> items, Action persist, bool load = false)
    {
        var next = Build(items);
        var previous = backend.Value;
        var requested = string.Join(",", next.Keys);
        try
        {
            if (load) _shortcuts.Load(requested);
            else if (_shortcuts.TryChange(requested) is { } error) throw new InvalidOperationException(error);
            if (!SameBindings(_shortcuts.Value, requested)) throw new InvalidOperationException(Loc.T("Native shortcut registration was incomplete."));
            persist();
            _active = next;
            Error = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string? rollback;
            try { rollback = _shortcuts.RollBack(previous); }
            catch (Exception rollbackError) when (rollbackError is not OutOfMemoryException)
            { rollback = "Native shortcut registration could not be restored."; }
            if (rollback is not null || !SameBindings(backend.Value, previous))
            {
                // A partly restored native chord must never invoke a different or unsaved workflow.
                _active.Clear();
                Error = Loc.T("Workflow changes could not be saved and shortcut registration could not be restored. Workflow shortcuts are suspended; reassign them or restart.");
            }
            else Error = Loc.T("Workflow changes could not be saved. Previous shortcuts still apply. {0}", ex.Message);
            throw new InvalidOperationException(Error, ex);
        }
    }

    private Dictionary<string, Workflow> Build(IEnumerable<Workflow> items)
    {
        var result = new Dictionary<string, Workflow>(StringComparer.Ordinal);
        foreach (var workflow in items.Where(w => w.IsEnabled && (ManualWorkflowStore.IsSelectedTextShortcut(w) || ManualWorkflowStore.IsDictationShortcut(w))))
        {
            var value = string.Join(",", workflow.Trigger.Hotkeys);
            ValidateValue(value);
            // Copy every mutable collection used by this supported subset before publishing callbacks.
            var snapshot = Snapshot(workflow);
            foreach (var chord in ShortcutRules.Split(Canonical(value)))
            {
                if (reservedConflict(chord) is { } conflict) throw new InvalidOperationException(workflow.Name + ": " + conflict);
                if (!result.TryAdd(chord, snapshot)) throw new InvalidOperationException(Loc.T("{0} is assigned to more than one enabled workflow.", ShortcutKeys.Display(chord, ShortcutKeys.LayoutCharacter)));
                if (result.Count > 128) throw new InvalidOperationException(Loc.T("At most 128 workflow shortcuts can be active."));
            }
        }
        return result;
    }

    private static Workflow Snapshot(Workflow workflow) => workflow with
    {
        Trigger = workflow.Trigger with { Hotkeys = workflow.Trigger.Hotkeys.ToArray(), ProcessNames = workflow.Trigger.ProcessNames.ToArray(), WebsitePatterns = workflow.Trigger.WebsitePatterns.ToArray() },
        Behavior = workflow.Behavior with { Settings = new Dictionary<string, string>(workflow.Behavior.Settings), InputLanguageHints = workflow.Behavior.InputLanguageHints.ToArray() },
        Output = workflow.Output with { }
    };

    private static void ValidateValue(string value)
    {
        if (value.Length > 256 || ShortcutRules.Split(value).Length == 0 || value.Any(char.IsControl))
            throw new InvalidOperationException(Loc.T("Assign at least one shortcut (maximum 256 characters)."));
        foreach (var chord in ShortcutRules.Split(value))
            if (ShortcutRules.Validate(chord, false) is { } error) throw new InvalidOperationException(error);
    }
    private static bool SameBindings(string left, string right) => ShortcutRules.Split(left).ToHashSet(StringComparer.Ordinal)
        .SetEquals(ShortcutRules.Split(right));
}
