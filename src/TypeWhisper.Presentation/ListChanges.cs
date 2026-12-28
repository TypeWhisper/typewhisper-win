namespace TypeWhisper.Presentation;

/// <summary>
/// Turns one list into another and leaves as many entries as possible in place, so that a list on the screen keeps the
/// focus and does not jump.
/// </summary>
public static class ListChanges
{
    /// <param name="current">The entries there are now, each one once.</param>
    /// <param name="target">The entries there should be, in their order, each one once.</param>
    /// <param name="fixedAt">The entry that must not be touched while it is in both lists, such as the one with the focus, or -1.</param>
    /// <param name="remove">Takes out the entry at an index. One that only moves is taken out and inserted again.</param>
    /// <param name="insert">Puts an entry of the target at its index.</param>
    public static void Apply<T>(IReadOnlyList<T> current, IReadOnlyList<T> target, int fixedAt, Action<int> remove, Action<int, T> insert) where T : notnull
    {
        var stays = Staying(current, target, fixedAt);
        var kept = new HashSet<T>();
        for (var i = current.Count - 1; i >= 0; i--) if (stays[i]) kept.Add(current[i]); else remove(i);
        for (var i = 0; i < target.Count; i++) if (!kept.Contains(target[i])) insert(i, target[i]);
    }

    // The longest run of entries that have the same order in both lists, through the fixed one if there is one.
    private static bool[] Staying<T>(IReadOnlyList<T> current, IReadOnlyList<T> target, int fixedAt) where T : notnull
    {
        var places = new Dictionary<T, int>();
        for (var i = 0; i < target.Count; i++) places.Add(target[i], i);
        var to = current.Select(entry => places.GetValueOrDefault(entry, -1)).ToArray();
        if (fixedAt >= 0 && to[fixedAt] >= 0)
            for (var i = 0; i < to.Length; i++)
                if (i < fixedAt ? to[i] > to[fixedAt] : to[i] < to[fixedAt]) to[i] = -1;

        var length = new int[to.Length]; var before = new int[to.Length]; var last = -1;
        for (var i = 0; i < to.Length; i++)
        {
            before[i] = -1;
            if (to[i] < 0) continue;
            length[i] = 1;
            for (var j = 0; j < i; j++)
                if (to[j] >= 0 && to[j] < to[i] && length[j] >= length[i]) { length[i] = length[j] + 1; before[i] = j; }
            if (last < 0 || length[i] > length[last]) last = i;
        }
        var stays = new bool[to.Length];
        for (; last >= 0; last = before[last]) stays[last] = true;
        return stays;
    }
}
