namespace TypeWhisper.Presentation;

/// <summary>What an operation does.</summary>
public enum OngoingWorkKind
{
    /// <summary>Downloads a model.</summary>
    Download,
    /// <summary>Gets a model ready, after its download or when another one is chosen.</summary>
    Preparation,
    /// <summary>Transcribes the files of one run.</summary>
    Files,
    /// <summary>Finds out who speaks in a recording.</summary>
    Speakers
}

/// <summary>Where an operation stands.</summary>
public enum OngoingWorkState
{
    /// <summary>It still runs.</summary>
    Running,
    /// <summary>It ended as it should.</summary>
    Ready,
    /// <summary>It ended without a result.</summary>
    Failed
}

/// <summary>How to start an operation in <see cref="OngoingWork"/>.</summary>
/// <param name="Kind">What it does.</param>
/// <param name="Key">What it works on. Another attempt at the same, or its next step, takes the place of the one before.</param>
/// <param name="Text">What the bar says while it runs.</param>
/// <param name="Pages">The pages that show the operation themselves. The first one is opened from the bar.</param>
public sealed record OngoingWorkStart(OngoingWorkKind Kind, string Key, string Text, IReadOnlyList<string> Pages)
{
    /// <summary>Stops the operation, or null when something would be lost.</summary>
    public Action? Stop { get; init; }
    /// <summary>Tries again after a failure and says whether that began, or null when it cannot be repeated.</summary>
    public Func<bool>? Retry { get; init; }
    /// <summary>What to do on the opened page, such as showing the result.</summary>
    public Action? Open { get; init; }
}

/// <summary>An operation as the bar shows it.</summary>
/// <param name="Id">Stays the same as long as the operation is known.</param>
/// <param name="Kind">What it does.</param>
/// <param name="State">Where it stands.</param>
/// <param name="Text">What to say about it.</param>
/// <param name="Page">The page to open.</param>
public sealed record OngoingWorkItem(long Id, OngoingWorkKind Kind, OngoingWorkState State, string Text, string Page)
{
    /// <summary>The completed part between 0 and 1, or null when the operation does not know it.</summary>
    public double? Progress { get; init; }
    /// <summary>Why it failed, when known.</summary>
    public string? Detail { get; init; }
    /// <summary>Whether it can be stopped.</summary>
    public bool CanStop { get; init; }
    /// <summary>Whether it was asked to stop and has not ended yet.</summary>
    public bool Stopping { get; init; }
    /// <summary>Whether a failed operation can be tried again.</summary>
    public bool CanRetry { get; init; }
    /// <summary>What to do on the opened page.</summary>
    public Action? Open { get; init; }
}

/// <summary>What the bar shows now.</summary>
/// <param name="Items">All operations to show, the one in front first. Empty while there is no bar.</param>
/// <param name="Expanded">Whether all of them are shown, or only the one in front.</param>
/// <param name="Next">When something changes by itself, or null.</param>
public sealed record OngoingWorkView(IReadOnlyList<OngoingWorkItem> Items, bool Expanded, TimeSpan? Next);

/// <summary>
/// The operations that go on while the user does something else: downloads, files, speaker recognition. It knows all of
/// them at once and decides when the floating bar shows which. Operations report from any thread; the window reads.
/// </summary>
public sealed class OngoingWork(TimeProvider? clock = null)
{
    /// <summary>What is over sooner gets no bar.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(5);
    /// <summary>How long a bar stays at least, so that it does not flicker.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromSeconds(2);
    /// <summary>How long a finished operation says so.</summary>
    public static readonly TimeSpan ReadyTime = TimeSpan.FromSeconds(4);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _sync = new();
    // The oldest first.
    private readonly List<Entry> _entries = [];
    // The order of the cards while all are shown, the one in front first. Nothing moves away under the pointer.
    private readonly List<long> _order = [];
    private bool _expanded;
    private long _lastId;

    /// <summary>Raised on any thread after an operation changed.</summary>
    public event Action? Changed;

    /// <summary>Whether there is nothing the bar could show now or later.</summary>
    public bool IsEmpty { get { lock (_sync) return _entries.Count == 0; } }

    /// <summary>Adds an operation that just began.</summary>
    public Operation Begin(OngoingWorkStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        Entry entry;
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            // Another attempt or the next step stays the same bar, instead of leaving for five seconds.
            if (_entries.FindIndex(item => item.Start.Key == start.Key) is >= 0 and var index)
            {
                var before = _entries[index];
                var goesOn = before is { State: OngoingWorkState.Running, Ended: false };
                entry = new Entry(before.Id, start, goesOn ? before.Began : now) { Shown = before.Shown is null ? null : goesOn ? before.Shown : now };
                _entries.RemoveAt(index);
                // Something that goes on keeps its age, which decides about the order.
                if (goesOn) _entries.Insert(index, entry); else _entries.Add(entry);
            }
            else _entries.Add(entry = new Entry(++_lastId, start, now));
        }
        Notify();
        return new Operation(this, entry);
    }

    /// <summary>What to show now. Whoever shows the bar reads again after <see cref="Changed"/> and at the time it names.</summary>
    /// <param name="page">The page in front. It shows its own operations itself.</param>
    /// <param name="hidden">Whether there must be no bar, as during a recording. The operations go on.</param>
    public OngoingWorkView Read(string? page, bool hidden)
    {
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            TimeSpan? next = null;
            var visible = new List<Entry>();
            foreach (var entry in _entries.ToArray())
            {
                if (page is not null && entry.Start.Pages.Contains(page))
                {
                    // The page said how it ended.
                    if (entry.Ended || entry.State != OngoingWorkState.Running) _entries.Remove(entry);
                }
                else if (entry.Ended)
                {
                    var left = entry.Shown is { } shown && !entry.Stopping && !hidden ? Shortest - _clock.GetElapsedTime(shown, now) : TimeSpan.Zero;
                    if (left <= TimeSpan.Zero) _entries.Remove(entry);
                    else { visible.Add(entry); Wait(left); }
                }
                // Nobody waits for the end of something that was never mentioned.
                else if (entry is { State: OngoingWorkState.Ready, Shown: null }) _entries.Remove(entry);
                else if (hidden) { }
                else if (entry is { State: OngoingWorkState.Running, Shown: null } && Delay - _clock.GetElapsedTime(entry.Began, now) is var delay && delay > TimeSpan.Zero) Wait(delay);
                else { entry.Shown ??= now; visible.Add(entry); }
            }
            if (visible.Count < 2) _expanded = false;
            if (_expanded)
            {
                _order.AddRange(visible.Select(entry => entry.Id).Except(_order).ToArray());
                return View(visible.OrderBy(entry => _order.IndexOf(entry.Id)));
            }
            _order.Clear();
            while (true)
            {
                visible = [.. visible.OrderBy(entry => entry.State switch { OngoingWorkState.Failed => 0, OngoingWorkState.Ready => 1, _ => 2 })];
                // A finished one says so in front. Behind a failure, which stays there, it would wait forever.
                var saying = visible is [{ State: OngoingWorkState.Failed }, ..] ? visible.Where(entry => entry.State == OngoingWorkState.Ready) : visible.Take(1).Where(entry => entry.State == OngoingWorkState.Ready);
                var over = new List<Entry>();
                foreach (var entry in saying)
                {
                    var left = ReadyTime - _clock.GetElapsedTime(entry.Said ??= now, now);
                    if (left <= TimeSpan.Zero) over.Add(entry); else Wait(left);
                }
                if (over.Count == 0) return View(visible);
                _entries.RemoveAll(over.Contains); visible.RemoveAll(over.Contains);
            }

            void Wait(TimeSpan time) { if (next is null || time < next) next = time; }
            OngoingWorkView View(IEnumerable<Entry> entries) => new([.. entries.Select(entry => entry.Item)], _expanded, next);
        }
    }

    /// <summary>Shows all operations, in the order of the bar.</summary>
    public void Expand(IReadOnlyList<OngoingWorkItem> shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        lock (_sync)
        {
            if (_expanded || shown.Count < 2) return;
            _expanded = true;
            _order.Clear(); _order.AddRange(shown.Select(item => item.Id));
        }
        Notify();
    }

    /// <summary>Shows only the operation in front. What finished meanwhile has been seen and leaves.</summary>
    /// <returns>Whether all of them were shown.</returns>
    public bool Collapse()
    {
        lock (_sync)
        {
            if (!_expanded) return false;
            _expanded = false;
            _entries.RemoveAll(entry => entry.State == OngoingWorkState.Ready && _order.Contains(entry.Id));
            _order.Clear();
        }
        Notify();
        return true;
    }

    /// <summary>Asks a running operation to stop.</summary>
    public void Stop(long id)
    {
        Action? stop;
        lock (_sync)
        {
            if (Find(id) is not { State: OngoingWorkState.Running, Ended: false, Stopping: false } entry || entry.Start.Stop is null) return;
            entry.Stopping = true;
            stop = entry.Start.Stop;
        }
        Notify();
        // It can end in the same moment and take its cancellation source along.
        try { stop(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Tries a failed operation again.</summary>
    /// <returns>Whether that began. Otherwise its page says what is in the way.</returns>
    public bool Retry(long id)
    {
        Func<bool>? retry;
        lock (_sync) retry = Find(id) is { State: OngoingWorkState.Failed } entry ? entry.Start.Retry : null;
        return retry?.Invoke() == true;
    }

    /// <summary>Takes away an operation that is over.</summary>
    public void Dismiss(long id)
    {
        lock (_sync)
            if (Find(id) is { State: not OngoingWorkState.Running } entry) _entries.Remove(entry); else return;
        Notify();
    }

    private Entry? Find(long id) => _entries.Find(entry => entry.Id == id);

    private void Change(Entry entry, Func<bool> change)
    {
        lock (_sync)
            if (entry.Ended || entry.State != OngoingWorkState.Running || !change()) return;
        Notify();
    }

    private void Notify() => Changed?.Invoke();

    /// <summary>A running operation, for whoever carries it out. Only the first end counts.</summary>
    public sealed class Operation
    {
        private readonly OngoingWork _work;
        private readonly Entry _entry;
        internal Operation(OngoingWork work, Entry entry) => (_work, _entry) = (work, entry);

        /// <summary>Says how far it is.</summary>
        /// <param name="progress">The completed part between 0 and 1, or null when nobody knows. It is never estimated.</param>
        /// <param name="text">What to say from now on, or null for the same.</param>
        public void Report(double? progress, string? text = null) => _work.Change(_entry, () =>
        {
            text ??= _entry.Text;
            if (progress is { } value) progress = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : null;
            // Only what can be seen counts as a change. A download reports many times a second.
            var changed = text != _entry.Text || Percent(progress) != Percent(_entry.Progress);
            (_entry.Progress, _entry.Text) = (progress, text);
            return changed;
        });

        /// <summary>It is done.</summary>
        public void Succeed(string text) => _work.Change(_entry, () => { (_entry.State, _entry.Text) = (OngoingWorkState.Ready, text); return true; });

        /// <summary>It failed.</summary>
        /// <param name="text">What failed.</param>
        /// <param name="detail">Why, when known.</param>
        public void Fail(string text, string? detail = null) => _work.Change(_entry, () => { (_entry.State, _entry.Text, _entry.Detail) = (OngoingWorkState.Failed, text, detail); return true; });

        /// <summary>It ended and there is nothing to say about that, as after it was stopped.</summary>
        public void End() => _work.Change(_entry, () => _entry.Ended = true);

        private static int? Percent(double? progress) => progress is { } value ? (int)Math.Round(value * 100) : null;
    }

    internal sealed class Entry(long id, OngoingWorkStart start, long began)
    {
        internal long Id => id;
        internal OngoingWorkStart Start => start;
        internal long Began => began;
        // When the bar mentioned it first, and since when it says that it is done.
        internal long? Shown { get; set; }
        internal long? Said { get; set; }
        internal OngoingWorkState State { get; set; }
        internal string Text { get; set; } = start.Text;
        internal string? Detail { get; set; }
        internal double? Progress { get; set; }
        internal bool Ended { get; set; }
        internal bool Stopping { get; set; }

        internal OngoingWorkItem Item => new(id, start.Kind, State, Text, start.Pages[0])
        {
            Progress = State == OngoingWorkState.Running ? Progress : null, Detail = Detail, Stopping = Stopping,
            CanStop = State == OngoingWorkState.Running && !Ended && start.Stop is not null, CanRetry = State == OngoingWorkState.Failed && start.Retry is not null, Open = start.Open
        };
    }
}

/// <summary>What the bar says about files that were started together.</summary>
public static class OngoingFiles
{
    /// <summary>What it says while they are transcribed.</summary>
    public static string Running(IReadOnlyList<FileTranscriptionJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var over = jobs.Count(job => job.Status is not (FileTranscriptionStatus.Queued or FileTranscriptionStatus.Processing));
        return jobs is [var only] ? Loc.T("Transcribing {0}", only.Name) : Loc.T("Transcribing {0} of {1}", Math.Min(over + 1, jobs.Count), jobs.Count);
    }

    /// <summary>Reports how they ended.</summary>
    public static void Finish(OngoingWork.Operation operation, IReadOnlyList<FileTranscriptionJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(jobs);
        var failed = jobs.Where(job => job.Status == FileTranscriptionStatus.Failed || job.RepeatError is not null).ToArray();
        // Stopping one file does not hide that another one failed.
        if (failed.Length > 0)
            operation.Fail(jobs.Count == 1 ? Loc.T("Transcription failed") : Loc.T("{0} of {1} files failed", failed.Length, jobs.Count),
                string.Join("\n", failed.Select(job => job.Name + ": " + (job.RepeatError ?? job.Stage))));
        else if (jobs.Any(job => job.Status != FileTranscriptionStatus.Ready || job.RepeatStopped)) operation.End();
        else operation.Succeed(jobs is [var only] ? Loc.T("{0} is ready", only.Name) : Loc.T("{0} files are ready", jobs.Count));
    }
}
