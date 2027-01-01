using System.Buffers.Binary;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.Plugin.TinyAsr;

/// <summary>
/// Recognizes while the user speaks. With several possible languages it first listens until the language is clear and then
/// recognizes the audio from the start.
/// </summary>
internal sealed class TinyAsrStream : IStreamingSession
{
    private const int SampleRate = 16_000;
    /// <summary>Speech after which a clear answer about the language counts, and after which any does.</summary>
    internal const double ClearSpeechSeconds = 1.5, SufficientSpeechSeconds = 4;
    internal const double ClearProbability = 0.9;
    private const int DetectionStep = SampleRate / 2, DetectionWindow = 15 * SampleRate;

    private readonly TinyAsrRuntime.Lease _lease;
    private readonly IReadOnlyList<TinyAsrTarget> _targets;
    private readonly TinyAsrTerms _terms;
    // Keeps the audio in order while a call waits for the engine.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _ended = new();
    private readonly List<float> _heard = [];
    private readonly TinyAsrLiveWords _words = new();
    private int _nextDetection = DetectionStep;
    private TinyAsrTarget? _target;
    private ulong _session;
    private int _disposed;

    private TinyAsrStream(TinyAsrRuntime.Lease lease, IReadOnlyList<TinyAsrTarget> targets, TinyAsrTerms terms)
    {
        _lease = lease;
        _targets = targets;
        _terms = terms;
    }

    /// <inheritdoc />
    public event Action<StreamingTranscriptEvent>? TranscriptReceived;

    /// <summary>Opens a stream that owns the lease from now on.</summary>
    internal static async Task<TinyAsrStream> OpenAsync(TinyAsrRuntime.Lease lease, IReadOnlyList<TinyAsrTarget> targets, TinyAsrTerms terms, CancellationToken ct)
    {
        var stream = new TinyAsrStream(lease, targets, terms);
        try
        {
            if (targets.Count == 1) await stream.StartAsync(targets[0], ct).ConfigureAwait(false);
            else await lease.DetectorAsync(ct).ConfigureAwait(false);
            return stream;
        }
        catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <inheritdoc />
    public async Task SendAudioAsync(ReadOnlyMemory<byte> pcm16Audio, CancellationToken ct)
    {
        var samples = new float[pcm16Audio.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm16Audio.Span[(2 * i)..]) / 32768f;
        if (samples.Length == 0) return;
        await RunAsync(async stop =>
        {
            if (_target is not null) { await PushAsync(samples, stop).ConfigureAwait(false); return; }
            _heard.AddRange(samples);
            if (_heard.Count < _nextDetection) return;
            _nextDetection = _heard.Count + DetectionStep;
            await DetectAsync(last: false, stop).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task FinalizeAsync(CancellationToken ct) => RunAsync(async stop =>
    {
        if (_target is null) await DetectAsync(last: true, stop).ConfigureAwait(false);
        // Without any speech there is no language, and no text either.
        if (_target is null) return;
        _words.Apply((await _lease.Helper.FinishAsync(_session, stop).ConfigureAwait(false)).Events);
        var text = TinyAsrText.Join(_terms.Spell(_words.Final));
        if (text.Length > 0) TranscriptReceived?.Invoke(new(text, true) { DetectedLanguage = _target.Language.Code });
    }, ct);

    private async Task RunAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _ended.Token);
        await _gate.WaitAsync(stop.Token).ConfigureAwait(false);
        try { await work(stop.Token).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task StartAsync(TinyAsrTarget target, CancellationToken ct)
    {
        var model = await _lease.ModelAsync(target.Pack, ct).ConfigureAwait(false);
        _session = await _lease.Helper.OpenAsync(model, target.Language.EngineCode, live: true, _terms.Terms, ct).ConfigureAwait(false);
        _target = target;
    }

    private async Task DetectAsync(bool last, CancellationToken ct)
    {
        if (_heard.Count == 0) return;
        var detector = await _lease.DetectorAsync(ct).ConfigureAwait(false);
        var window = _heard.Skip(Math.Max(0, _heard.Count - DetectionWindow)).ToArray();
        var speech = await _lease.Helper.SpeechAsync(detector, window, ct).ConfigureAwait(false);
        if (speech <= 0 || !last && speech < ClearSpeechSeconds) return;
        var detected = await _lease.Helper.DetectAsync(detector, [.. _targets.Select(target => target.Language.EngineCode)], window, ct).ConfigureAwait(false);
        if (detected is null || !last && detected.Probability < ClearProbability && speech < SufficientSpeechSeconds) return;
        if (_targets.FirstOrDefault(target => target.Language.EngineCode.Equals(detected.Language, StringComparison.OrdinalIgnoreCase)) is not { } found) return;
        await StartAsync(found, ct).ConfigureAwait(false);
        var audio = _heard.ToArray();
        _heard.Clear();
        // In pieces, so that a canceled dictation does not work through all of it.
        for (var from = 0; from < audio.Length; from += SampleRate)
            await PushAsync(audio.AsMemory(from, Math.Min(SampleRate, audio.Length - from)), ct).ConfigureAwait(false);
    }

    private async Task PushAsync(ReadOnlyMemory<float> samples, CancellationToken ct)
    {
        var reply = await _lease.Helper.PushAsync(_session, samples, ct).ConfigureAwait(false);
        if (_words.Apply(reply.Events) && TinyAsrText.Join(_terms.Spell(_words.All)) is { Length: > 0 } text)
            TranscriptReceived?.Invoke(new(text, false));
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _ended.CancelAsync().ConfigureAwait(false);
        // Whatever still runs ends with the token above.
        await _gate.WaitAsync().ConfigureAwait(false);
        if (_session != 0) _lease.Helper.Close(_session);
        _lease.Dispose();
        _gate.Release();
        _ended.Dispose();
    }
}

/// <summary>The words of a stream, put together from the changes the engine reports.</summary>
internal sealed class TinyAsrLiveWords
{
    private List<TinyAsrWord> _final = [];
    private List<TinyAsrWord> _open = [];

    internal IReadOnlyList<TinyAsrWord> Final => _final;
    internal IReadOnlyList<TinyAsrWord> All => [.. _final, .. _open];

    /// <summary>Returns whether the words changed.</summary>
    internal bool Apply(TinyAsrHelper.Event[]? events)
    {
        if (events is null) throw new InvalidDataException("The TinyASR helper program answered without events.");
        if (events.Length == 0) return false;
        var before = All;
        foreach (var item in events)
        {
            switch (item.Type)
            {
                case "commit": _final.AddRange(Words(item.Words)); break;
                case "replace": _final = [.. Words(item.Words)]; break;
                case "partial": _open = [.. Words(item.Open), .. Words(item.Tail)]; break;
            }
        }
        return !before.SequenceEqual(All);
    }

    internal static IEnumerable<TinyAsrWord> Words(TinyAsrHelper.Word[]? words) =>
        (words ?? []).Select(word => new TinyAsrWord(word.Text, word.Start, word.End, word.Join));
}
