using System.Diagnostics;
using System.Threading.Channels;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.Speechify;

/// <summary>
/// Streams a dictation to Speechify while it is recorded.
/// </summary>
/// <remarks>
/// Speechify ends a dictation after five minutes, counted from its start and in audio, so a longer recording moves on to
/// a new dictation before then: after four minutes at a pause Speechify reports, and after 4:40 at the latest. The earlier
/// dictation gets <c>input.close</c> and finishes while the recording goes on. Audio goes out in frames of 100 ms to one
/// second as it arrives; one task sends it, so a new dictation never misses audio while it opens and the host's sends
/// never wait for Speechify. A frame Speechify does not take within ten seconds, or an earlier dictation that fails to
/// finish, fails the session while the recording goes on. Each update is a preview of the whole text, and the whole final text arrives as one final
/// event once every dictation finished. A session that fails makes the host transcribe the complete recording instead.
/// </remarks>
internal sealed class SpeechifyStreamingSession : IStreamingSession
{
    /// <summary>Opens a dictation that reports its live text and whether the speaker is speaking through the handlers.</summary>
    internal delegate Task<SpeechifyDictation> Opener(Action<string> onPartial, Action<bool> onSpeech, CancellationToken ct);

    internal const int MinimumFrameBytes = SpeechifyDictation.SampleRate / 10 * 2;
    internal const int MaximumFrameBytes = SpeechifyDictation.SampleRate * 2;
    /// <summary>From here on a dictation moves on to the next one at a pause.</summary>
    internal static readonly TimeSpan PauseRotation = TimeSpan.FromSeconds(240);
    /// <summary>A dictation moves on here even without a pause, 20 s before Speechify's limit, so its close and text arrive in time.</summary>
    internal static readonly TimeSpan ForcedRotation = TimeSpan.FromSeconds(280);
    /// <summary><c>dictation.done</c> followed <c>input.close</c> after 0.15 to 0.35 s in our tests.</summary>
    internal static readonly TimeSpan FinishTimeout = TimeSpan.FromSeconds(12);
    /// <summary>
    /// The host's sends return at once, so a connection that stops taking audio fails the session here, like the host's
    /// own send limit, and the host transcribes the recording instead.
    /// </summary>
    internal static readonly TimeSpan DefaultSendTimeout = TimeSpan.FromSeconds(10);

    private readonly Opener _open;
    private readonly bool _verbatim;
    private readonly Func<TimeSpan> _clock;
    private readonly TimeSpan _sendTimeout;
    private readonly Channel<byte[]> _audio = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true, SingleWriter = true });
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _sync = new();
    private readonly SortedDictionary<int, string> _texts = [];
    private readonly HashSet<int> _pauses = [];
    private readonly List<SpeechifyDictation> _dictations = [];
    private Task<IReadOnlyList<SpeechifyDictationResult>>? _pump;
    private string _preview = "";
    private int _finalizing;
    private int _disposed;

    public event Action<StreamingTranscriptEvent>? TranscriptReceived;

    private SpeechifyStreamingSession(Opener open, bool verbatim, Func<TimeSpan>? clock, TimeSpan? sendTimeout)
    {
        _open = open;
        _verbatim = verbatim;
        _sendTimeout = sendTimeout ?? DefaultSendTimeout;
        if (clock is null) { var watch = Stopwatch.StartNew(); _clock = () => watch.Elapsed; }
        else _clock = clock;
    }

    /// <summary>Opens the first dictation and returns once Speechify started it.</summary>
    internal static async Task<SpeechifyStreamingSession> StartAsync(Opener open, bool verbatim, CancellationToken ct,
        Func<TimeSpan>? clock = null, TimeSpan? sendTimeout = null)
    {
        var session = new SpeechifyStreamingSession(open, verbatim, clock, sendTimeout);
        try
        {
            var first = await session.OpenDictationAsync(0, ct).ConfigureAwait(false);
            session._pump = session.PumpAsync(first, session._lifetime.Token);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The live text of all dictations so far, in order.</summary>
    internal string CurrentText { get { lock (_sync) return Joined(_texts.Values); } }

    public Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct)
    {
        if (pcm16Audio.Length % 2 != 0) throw new ArgumentException("PCM16 requires complete samples.");
        if (Volatile.Read(ref _disposed) != 0) throw SpeechifyErrors.Closed("live session is closed");
        if (Volatile.Read(ref _finalizing) != 0) throw new InvalidOperationException("Stream already finalized.");
        // A failed dictation fails the session at once, so the host stops streaming and transcribes the recording.
        if (_pump is { IsFaulted: true } failed) return failed;
        if (pcm16Audio.IsEmpty) return Task.CompletedTask;
        if (!_audio.Writer.TryWrite(pcm16Audio.ToArray())) throw SpeechifyErrors.Closed("live session is closed");
        return Task.CompletedTask;
    }

    public async Task FinalizeAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _finalizing, 1) != 0) throw new InvalidOperationException("Stream already finalized.");
        _audio.Writer.TryComplete();
        var pump = _pump ?? throw SpeechifyErrors.Closed("live session did not start");
        var results = await pump.WaitAsync(ct).ConfigureAwait(false);
        var text = Joined(results.Select(result => result.Output(_verbatim)));
        if (text.Length > 0) TranscriptReceived?.Invoke(new(text, true) { DetectedLanguage = SpeechifyPlugin.LanguageCode });
    }

    private async Task<IReadOnlyList<SpeechifyDictationResult>> PumpAsync(SpeechifyDictation first, CancellationToken ct)
    {
        await Task.Yield();
        var current = first;
        var number = 0;
        var openedAt = _clock();
        var finishing = new List<Task<SpeechifyDictationResult>>();
        using var buffer = new MemoryStream();
        try
        {
            await foreach (var chunk in _audio.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                buffer.Write(chunk);
                while (buffer.Length >= MinimumFrameBytes)
                {
                    // A finished dictation that failed fails the session now, not when the recording ends.
                    if (finishing.Find(static task => task.IsFaulted) is { } failed) await failed.ConfigureAwait(false);
                    if (ShouldMoveOn(current.SentSeconds, _clock() - openedAt, PauseReported(number)))
                    {
                        finishing.Add(FinishAsync(current, number, ct));
                        number++;
                        current = await OpenDictationAsync(number, ct).ConfigureAwait(false);
                        openedAt = _clock();
                    }
                    var count = (int)Math.Min(buffer.Length, MaximumFrameBytes);
                    await SendAsync(current, buffer.GetBuffer().AsMemory(0, count), ct).ConfigureAwait(false);
                    var rest = buffer.GetBuffer().AsSpan(count, (int)buffer.Length - count).ToArray();
                    buffer.SetLength(0);
                    buffer.Write(rest);
                }
            }
            if (buffer.Length > 0) await SendAsync(current, buffer.GetBuffer().AsMemory(0, (int)buffer.Length), ct).ConfigureAwait(false);
            finishing.Add(FinishAsync(current, number, ct));
            var results = new List<SpeechifyDictationResult>();
            foreach (var task in finishing) results.Add(await task.ConfigureAwait(false));
            return results;
        }
        catch
        {
            AbortAll();
            // The finishing dictations fail with the aborted sockets; their faults are this one.
            foreach (var task in finishing) _ = task.ContinueWith(static t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    private async Task SendAsync(SpeechifyDictation dictation, ReadOnlyMemory<byte> audio, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_sendTimeout);
        try { await dictation.SendAudioAsync(audio, SpeechifyDictation.MaximumFrameBytes, deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw SpeechifyErrors.Closed("stopped accepting audio");
        }
    }

    /// <summary>Whether the audio from here on goes to a new dictation.</summary>
    internal static bool ShouldMoveOn(double sentSeconds, TimeSpan openFor, bool pauseReported)
    {
        var elapsed = Math.Max(sentSeconds, openFor.TotalSeconds);
        return elapsed >= ForcedRotation.TotalSeconds || (elapsed >= PauseRotation.TotalSeconds && pauseReported);
    }

    private bool PauseReported(int number) { lock (_sync) return _pauses.Contains(number); }

    /// <summary>Finishes a dictation; its final text then replaces its live text, also in the preview while the recording goes on.</summary>
    private async Task<SpeechifyDictationResult> FinishAsync(SpeechifyDictation dictation, int number, CancellationToken ct)
    {
        var result = await dictation.FinishAsync(FinishTimeout, ct).ConfigureAwait(false);
        Received(number, result.Output(_verbatim));
        return result;
    }

    private async Task<SpeechifyDictation> OpenDictationAsync(int number, CancellationToken ct)
    {
        var dictation = await _open(text => Received(number, text), speaking => Spoke(number, speaking), ct).ConfigureAwait(false);
        bool disposed;
        lock (_sync)
        {
            disposed = Volatile.Read(ref _disposed) != 0;
            if (!disposed) _dictations.Add(dictation);
        }
        if (disposed)
        {
            await dictation.DisposeAsync().ConfigureAwait(false);
            throw new OperationCanceledException(ct);
        }
        return dictation;
    }

    private void Received(int number, string text)
    {
        string preview;
        lock (_sync)
        {
            _texts[number] = text;
            preview = Joined(_texts.Values);
            // Once the recording ended, the final event brings the whole text.
            if (preview.Length == 0 || preview == _preview || Volatile.Read(ref _finalizing) != 0 || Volatile.Read(ref _disposed) != 0) return;
            _preview = preview;
        }
        TranscriptReceived?.Invoke(new(preview, false));
    }

    private void Spoke(int number, bool speaking)
    {
        lock (_sync)
        {
            if (speaking) _pauses.Remove(number);
            else _pauses.Add(number);
        }
    }

    private void AbortAll()
    {
        SpeechifyDictation[] dictations;
        lock (_sync) dictations = [.. _dictations];
        foreach (var dictation in dictations) dictation.Abort();
    }

    internal static string Joined(IEnumerable<string> texts) =>
        string.Join(" ", texts.Select(text => text.Trim()).Where(text => text.Length > 0));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Speechify bills the audio it receives; a cancelled dictation closes its connections at once.
        _audio.Writer.TryComplete();
        _lifetime.Cancel();
        AbortAll();
        if (_pump is not null)
        {
            try { await _pump.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        SpeechifyDictation[] dictations;
        lock (_sync) { dictations = [.. _dictations]; _dictations.Clear(); }
        foreach (var dictation in dictations) await dictation.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }
}
