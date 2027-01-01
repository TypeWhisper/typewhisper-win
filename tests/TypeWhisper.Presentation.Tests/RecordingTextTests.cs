using Xunit;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecordingTextTests : IAsyncLifetime
{
    private const int Rate = 16000;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "recording-texts-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new();

    private readonly List<RecordingTexts> _started = [];
    // In the app, everything about the texts belongs to the UI thread. Here this scheduler never runs two steps at once.
    private readonly TaskScheduler _turns = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
    private Task OneAtATime(Func<Task> test) => Task.Factory.StartNew(test, CancellationToken.None, TaskCreationOptions.None, _turns).Unwrap();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync()
    {
        // A text counts as ready before its file is written.
        await OneAtATime(async () => { foreach (var texts in _started) await texts.ShutdownAsync(); });
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task LongNamesKeepTheirTextsApart()
    {
        var name = new string('a', 119) + "\U0001F600" + new string('b', 120);
        var store = new RecordingTextStore(_directory);
        store.Write(Path.Combine("one", name + ".wav"), new() { Status = RecordingTextStatus.Ready, Text = "first" });
        store.Write(Path.Combine("two", name + ".wav"), new() { Status = RecordingTextStatus.Ready, Text = "second" });
        var saved = await store.ReadAllAsync();
        Assert.Equal(["first", "second"], saved.Values.Select(text => text.Text).Order());
        Assert.All(saved.Keys, key => { Assert.True(Path.GetFileName(key).Length <= 145); Assert.DoesNotContain(key, char.IsSurrogate); });
        store.Delete(Path.Combine("one", name + ".wav"));
        Assert.Equal("second", Assert.Single(await store.ReadAllAsync()).Value.Text);
    }

    // A part that takes a third of a second per minute lets the next one grow, and each cut is in the pause before a word.
    [Fact]
    public async Task ALongRecordingIsReadInPartsCutWhereNobodySpeaks()
    {
        var samples = Speech(40 * 60);
        var lengths = new List<int>();
        var progress = new List<double>();
        var result = await RecordingTranscriber.RunAsync(RecordingAudio.FromSamples(samples), local: true, (part, _) =>
        {
            Assert.Equal(0f, part[0]);
            lengths.Add(part.Length);
            if (lengths.Sum() < samples.Length) Assert.Equal(0f, part[^1]);
            _clock.Advance(TimeSpan.FromSeconds(part.Length / (double)Rate / 180));
            return Task.FromResult(new RecordingPart("a", $"part {lengths.Count}", [new("x", 0, 1)], "de"));
        }, new Collect(progress), CancellationToken.None, _clock);

        Assert.InRange(lengths[0], 45 * Rate, 60 * Rate);
        Assert.InRange(lengths[1], 585 * Rate, 600 * Rate);
        Assert.Equal(samples.Length, lengths.Sum());
        Assert.StartsWith("part 1 part 2", result.Text, StringComparison.Ordinal);
        Assert.Equal(lengths[0] / (double)Rate, result.Segments[1].Start, 6);
        Assert.Equal("de", result.Language);
        Assert.Equal(1, progress[^1]);
        Assert.Equal(progress.Order(), progress);
    }

    [Fact]
    public async Task ASlowEngineGetsPartsOfHalfAMinuteAndAServiceLongerOnes()
    {
        async Task<List<int>> Lengths(bool local, double speed)
        {
            var lengths = new List<int>();
            await RecordingTranscriber.RunAsync(RecordingAudio.FromSamples(Speech(20 * 60)), local, (part, _) =>
            {
                lengths.Add(part.Length / Rate);
                _clock.Advance(TimeSpan.FromSeconds(part.Length / (double)Rate / speed));
                return Task.FromResult(new RecordingPart("a", "x", [], null));
            }, null, CancellationToken.None, _clock);
            return lengths;
        }
        Assert.All((await Lengths(local: true, speed: 1)).Skip(1).SkipLast(1), seconds => Assert.InRange(seconds, 14, 30));
        Assert.InRange((await Lengths(local: false, speed: 50))[0], 285, 300);
    }

    [Fact]
    public async Task SilenceIsNeverHandedToAnEngine()
    {
        var samples = new float[Rate * 60 * 10];
        var result = await RecordingTranscriber.RunAsync(RecordingAudio.FromSamples(samples), true, (_, _) => throw new InvalidOperationException("silent"), null, CancellationToken.None, _clock);
        Assert.Equal("", result.Text);
    }

    [Fact]
    public async Task AnotherEngineStartsTheRecordingOver()
    {
        var calls = 0;
        var result = await RecordingTranscriber.RunAsync(RecordingAudio.FromSamples(Speech(150)), true,
            (_, _) => { calls++; return Task.FromResult(new RecordingPart(calls == 1 ? "a" : "b", calls == 1 ? "old" : "new", [], null) { Raw = calls == 1 ? "raw old" : "raw " + calls }); }, null, CancellationToken.None, _clock);
        Assert.Equal("b", result.Engine);
        Assert.DoesNotContain("old", result.Text, StringComparison.Ordinal);
        // The second part showed that the engine is another one. It was read again from the start.
        Assert.StartsWith("raw 3", result.Raw, StringComparison.Ordinal);
        Assert.Equal(calls - 2, result.Raw.Split("raw").Length - 1);
    }

    [Fact]
    public async Task ARecordingOfTheRecorderIsReadFromDisk()
    {
        var spool = new RecorderSpool(Path.Combine(_directory, "unsaved"));
        var samples = Speech(3);
        spool.Append(RecorderTrack.System, samples);
        spool.EndSegment(TimeSpan.FromSeconds(3));
        var path = await RecorderWavStore.SaveAsync(_directory, spool);
        spool.Delete();
        using var audio = Assert.IsType<RecordingAudio>(RecordingAudio.TryOpen(path));
        Assert.Equal(samples.Length, audio.Length);
        var read = audio.Read(Rate, Rate * 5);
        Assert.Equal(Rate * 2, read.Length);
        for (var index = 0; index < read.Length; index += 97) Assert.InRange(read[index] - samples[Rate + index], -0.0001f, 0.0001f);
        await File.WriteAllTextAsync(path + ".wav", "something else entirely");
        Assert.Null(RecordingAudio.TryOpen(path + ".wav"));
    }

    [Fact]
    public async Task WordsKeepTheirPlaceInTheWholeRecording()
    {
        var samples = Speech(150);
        var starts = new List<double>();
        var read = 0;
        var result = await RecordingTranscriber.RunAsync(RecordingAudio.FromSamples(samples), local: true, (part, _) =>
        {
            starts.Add(read / (double)Rate);
            read += part.Length;
            return Task.FromResult(new RecordingPart("a", "one two", [], null) { Words = [new("one", 1, 1.5), new("two", 2, 2.5)] });
        }, null, CancellationToken.None, _clock);

        Assert.True(starts.Count > 1);
        Assert.Equal(starts.SelectMany(start => new[] { start + 1, start + 2 }), result.Words.Select(word => word.Start), (left, right) => Math.Abs(left - right) < 0.001);
    }

    [Fact]
    public async Task WordsOfOnlySomePartsAreLeftOut()
    {
        async Task<RecordingPart> Run(string withoutWords)
        {
            var parts = 0;
            var result = await RecordingTranscriber.RunAsync(RecordingAudio.FromSamples(Speech(150)), local: true, (_, _) => Task.FromResult(++parts == 1
                ? new RecordingPart("a", withoutWords, [new("first", 0, 1)], null)
                : new RecordingPart("a", "two", [new("two", 1, 2)], null) { Words = [new("two", 1, 2)] }), null, CancellationToken.None, _clock);
            Assert.True(parts > 1);
            return result;
        }
        var result = await Run("first");
        Assert.Empty(result.Words);
        Assert.Equal("first", result.Segments[0].Text);
        // A part in which nobody spoke is not missing.
        Assert.NotEmpty((await Run(" ")).Words);
    }

    [Theory]
    [InlineData("\u2581Good|\u2581mor|ning|,|\u2581Anna", "Good|morning,|Anna")]
    [InlineData(" Good| mor|ning|,| Anna", "Good|morning,|Anna")]
    [InlineData("Good|morning,|Anna", "Good|morning,|Anna")]
    [InlineData("Go|od| |\u2581Anna", "Good|Anna")]
    [InlineData("\u2581hel|lo", "hello")]
    [InlineData("\u2581hello|\u2581|world", "hello|world")]
    [InlineData(" hel|lo |wor|ld", "hello|world")]
    [InlineData("", "")]
    public void PiecesOfWordsArePutTogether(string pieces, string words)
    {
        var split = pieces.Length == 0 ? [] : pieces.Split('|');
        var joined = RecordingWords.Of([.. split.Select((text, index) => new TranscriptionSegment(text, index, index + 1))]);
        Assert.Equal(words, string.Join('|', joined.Select(word => word.Text)));
        if (words.StartsWith("Good|morning,", StringComparison.Ordinal) && split.Length == 5) Assert.Equal((1d, 4d), (joined[1].Start, joined[1].End));
    }

    // Both sides of a song or a call are nearly the same sound. Added up like the sources of a recording they would clip.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyAStereoFileOfTheRecorderKeepsItsSourcesApart(bool recorded)
    {
        using var file = new MemoryStream();
        using var writer = new BinaryWriter(file);
        writer.Write("RIFF"u8); writer.Write(44); writer.Write("WAVEfmt "u8); writer.Write(16);
        writer.Write((short)1); writer.Write((short)2); writer.Write(Rate); writer.Write(Rate * 4); writer.Write((short)4); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(8);
        foreach (var sample in new short[] { 20000, 20000, -20000, -20000 }) writer.Write(sample);
        // Another program's own chunk, with an odd length and its filler.
        writer.Write("LIST"u8); writer.Write(3); writer.Write([1, 2, 3, 0]);
        if (recorded) { writer.Write(RecordingInfo.ChunkId); writer.Write(0); }
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "stereo.wav");
        await File.WriteAllBytesAsync(path, file.ToArray());
        using var audio = RecordingAudio.TryOpen(path);
        Assert.Equal(recorded, audio is not null);
        if (recorded) Assert.Equal(2, audio!.Length);
    }

    [Theory]
    [InlineData(null, RecordingTextPlan.Transcribe)]
    [InlineData("cloud", RecordingTextPlan.Ask)]
    public void AModelOnThisPcStartsAtOnceAndAServiceIsAskedAboutOnce(string? service, RecordingTextPlan expected)
    {
        var preferences = new RecorderPreferences();
        Assert.Equal(expected, preferences.PlanFor(service));
        Assert.Equal(RecordingTextPlan.Nothing, (preferences with { TranscribeAfterStopping = false }).PlanFor(service));
        var allowed = preferences with { AskedService = "cloud", ServiceAllowed = true };
        Assert.Equal(RecordingTextPlan.Transcribe, allowed.PlanFor("cloud"));
        Assert.Equal(RecordingTextPlan.Ask, allowed.PlanFor("other"));
        Assert.Equal(RecordingTextPlan.Nothing, (allowed with { ServiceAllowed = false }).PlanFor("cloud"));
        Assert.Equal(RecordingTextPlan.Transcribe, (allowed with { ServiceAllowed = false }).PlanFor(null));
    }

    [Fact]
    public Task RecordingsAreTranscribedOneAfterAnotherAndTheTextsStay() => OneAtATime(async () =>
    {
        var running = 0;
        var texts = Texts(async (path, service, _, ct) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref running));
            await Task.Delay(5, ct);
            Interlocked.Decrement(ref running);
            return Output($"{path} {service}");
        });
        texts.Add("one.wav", null); texts.Add("two.wav", "cloud"); texts.Add("two.wav", null);
        await Until(() => texts.Of("two.wav")?.Status == RecordingTextStatus.Ready);
        Assert.Equal("two.wav cloud", texts.Of("two.wav")!.Text);

        var next = Texts((_, _, _, _) => throw new InvalidOperationException("must not run again"));
        await next.ResumeAsync(Found("one.wav", "two.wav"));
        Assert.Equal("one.wav ", next.Of("one.wav")!.Text);
        Assert.Equal(new TranscriptionSegment("a", 0, 1), Assert.Single(next.Of("one.wav")!.Segments));
    });

    [Fact]
    public Task AFailureKeepsItsReasonAndCanBeTriedAgain() => OneAtATime(async () =>
    {
        var fail = true;
        var texts = Texts((_, _, _, _) => fail ? throw new IOException("no answer") : Task.FromResult(Output("text")));
        texts.Add("one.wav", null);
        await Until(() => texts.Of("one.wav")?.Status == RecordingTextStatus.Failed);
        Assert.Equal("no answer", texts.Of("one.wav")!.Error);
        fail = false;
        texts.Add("one.wav", null);
        await Until(() => texts.Of("one.wav")?.Status == RecordingTextStatus.Ready);
    });

    [Fact]
    public Task AServiceTheUserDidNotAllowLeadsToTheQuestion() => OneAtATime(async () =>
    {
        var texts = Texts((_, service, _, _) => service == "new" ? Task.FromResult(Output("text")) : throw new RecordingServiceNotAllowedException("Cloud"));
        texts.Add("one.wav", "old"); texts.Add("two.wav", null);
        await Until(() => texts.Of("two.wav")?.Status == RecordingTextStatus.Asking);
        texts.Answer(["one.wav"], "new", transcribe: true);
        texts.Answer(["two.wav"], null, transcribe: false);
        await Until(() => texts.Of("one.wav")?.Status == RecordingTextStatus.Ready);
        Assert.Null(texts.Of("two.wav"));
    });

    [Fact]
    public Task AModelAskedForOnceIsNotReplacedWhenItsServiceIsNotAllowed() => OneAtATime(async () =>
    {
        var texts = Texts((_, _, _, _) => throw new RecordingServiceNotAllowedException("Cloud"));
        texts.Add("one.wav", null, new("provider", "model"));
        await Until(() => texts.Of("one.wav")?.Status == RecordingTextStatus.Failed);
        Assert.Contains("Cloud", texts.Of("one.wav")!.Error, StringComparison.Ordinal);
        // The answer about the model for all recordings does not start it.
        texts.Answer(["one.wav"], "other", transcribe: true);
        Assert.Equal(RecordingTextStatus.Failed, texts.Of("one.wav")!.Status);
    });

    [Fact]
    public Task ClosingTheAppGoesOnWithTheNextStartButNotForever() => OneAtATime(async () =>
    {
        var started = new TaskCompletionSource();
        async Task<FileTranscriptionOutput> Endless(string path, string? service, IProgress<double> progress, CancellationToken ct)
        { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return Output("never"); }
        var texts = Texts(Endless);
        texts.Add("one.wav", null); texts.Add("two.wav", null);
        await started.Task;
        await texts.ShutdownAsync();
        Assert.Equal(RecordingTextStatus.Waiting, texts.Of("one.wav")!.Status);

        // The app ended while it transcribed this one, twice.
        new RecordingTextStore(_directory).Write("one.wav", new() { Status = RecordingTextStatus.Transcribing, Attempts = 2 });
        var next = Texts((path, _, _, _) => Task.FromResult(Output(path)));
        await next.ResumeAsync(Found("one.wav", "two.wav", "never-asked.wav"));
        await Until(() => next.Of("two.wav")?.Status == RecordingTextStatus.Ready);
        Assert.Equal(RecordingTextStatus.Failed, next.Of("one.wav")!.Status);
        Assert.Null(next.Of("never-asked.wav"));
    });

    [Fact]
    public Task AFolderThatIsSlowToAnswerHoldsNobodyUp() => OneAtATime(async () =>
    {
        var store = new RecordingTextStore(_directory);
        foreach (var path in new[] { "here.wav", "far.wav" }) store.Write(path, new() { Status = RecordingTextStatus.Waiting });
        var answer = new TaskCompletionSource();
        var texts = Texts((path, _, _, _) => Task.FromResult(Output(path)));
        async IAsyncEnumerable<IReadOnlyList<string>> Slow()
        {
            yield return ["here.wav"];
            await answer.Task;
            yield return ["here.wav", "far.wav"];
        }
        var resumed = texts.ResumeAsync(Slow());
        await Until(() => texts.Of("here.wav")?.Status == RecordingTextStatus.Ready);
        Assert.Equal(RecordingTextStatus.Waiting, texts.Of("far.wav")!.Status);
        answer.SetResult();
        await resumed;
        await Until(() => texts.Of("far.wav")?.Status == RecordingTextStatus.Ready);
    });

    private static async IAsyncEnumerable<IReadOnlyList<string>> Found(params string[] recordings)
    {
        await Task.Yield();
        yield return recordings;
    }

    [Fact]
    public Task StoppingKeepsAFinishedTextAndDropsAWaitingOne() => OneAtATime(async () =>
    {
        var texts = Texts(async (path, _, _, ct) => { if (path != "one.wav") await Task.Delay(Timeout.Infinite, ct); return Output(path); });
        texts.Add("one.wav", null); texts.Add("two.wav", null); texts.Add("three.wav", null);
        await Until(() => texts.Current == "two.wav");
        foreach (var path in new[] { "one.wav", "three.wav", "two.wav" }) await texts.StopAsync(path);
        Assert.Equal("one.wav", texts.Of("one.wav")!.Text);
        Assert.Null(texts.Of("two.wav"));
        Assert.Null(texts.Of("three.wav"));
    });

    [Fact]
    public Task TheTextFromBeforeStaysWhenItIsNotWrittenAgain() => OneAtATime(async () =>
    {
        var attempt = 0;
        var texts = Texts(async (_, _, _, ct) =>
        {
            if (++attempt == 2) throw new IOException("no answer");
            if (attempt == 3) await Task.Delay(Timeout.Infinite, ct);
            return Output("text " + attempt);
        });
        texts.Add("one.wav", null);
        await Until(() => texts.Of("one.wav")?.Status == RecordingTextStatus.Ready);
        texts.Add("one.wav", null);
        await Until(() => texts.Of("one.wav") is { RepeatError: "no answer", Text: "text 1", Status: RecordingTextStatus.Ready });
        await Until(() => texts.Current is null);
        texts.Add("one.wav", null);
        await Until(() => attempt == 3);
        await texts.StopAsync("one.wav");
        await Until(() => texts.Of("one.wav") is { RepeatError: null, Text: "text 1", Status: RecordingTextStatus.Ready, Earlier: null });
        texts.Add("one.wav", null);
        await Until(() => texts.Of("one.wav") is { Text: "text 4", Earlier: null });
    });

    [Fact]
    public Task ForgettingWaitsUntilNothingReadsTheRecording() => OneAtATime(async () =>
    {
        var reading = false;
        var texts = Texts(async (_, _, _, ct) =>
        {
            reading = true;
            try { await Task.Delay(Timeout.Infinite, ct); } finally { await Task.Delay(50, CancellationToken.None); reading = false; }
            return Output("never");
        });
        texts.Add("one.wav", null);
        await Until(() => reading);
        await texts.ForgetAsync("one.wav");
        Assert.False(reading);
        Assert.Null(texts.Of("one.wav"));
        Assert.Empty(Directory.EnumerateFiles(_directory));
    });

    [Fact]
    public Task AModelForThisOneTimeStaysWithTheRecordingOnlyUntilItsTextIsThere() => OneAtATime(async () =>
    {
        var asked = new List<RecordingModel?>();
        var hold = new TaskCompletionSource();
        var texts = new RecordingTexts(new(_directory), async (_, text, _, ct) =>
        {
            asked.Add(text.With);
            if (asked.Count == 1) await hold.Task.WaitAsync(ct);
            return Output("text");
        }, (_, _) => null);
        _started.Add(texts);
        texts.Add("one.wav", null, new("groq", "large"));
        await Until(() => asked.Count == 1);
        await texts.ShutdownAsync();

        // The app was closed meanwhile. The same model goes on.
        var again = new RecordingTexts(new(_directory), (_, text, _, _) => { asked.Add(text.With); return Task.FromResult(Output("text")); }, (_, _) => null);
        _started.Add(again);
        await again.ResumeAsync(Found("one.wav"));
        await Until(() => again.Of("one.wav")?.Status == RecordingTextStatus.Ready);
        again.Add("one.wav", null);
        await Until(() => asked.Count == 3 && again.Of("one.wav")?.Status == RecordingTextStatus.Ready);
        Assert.Equal([new("groq", "large"), new("groq", "large"), null], asked);
    });

    [Fact]
    public Task RenamedRecordingsKeepSeparateTextsAndPermissionsAcrossDeletion() => OneAtATime(async () =>
    {
        var first = Path.Combine(_directory, "a", "Meeting.wav");
        var second = Path.Combine(_directory, "b", "Meeting.wav");
        // Everything belongs to one thread in the app. Here the first one waits until the second one is added.
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously), added = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var texts = Texts(async (path, service, _, _) => { started.TrySetResult(); await added.Task; return Output(path + service); });
        texts.Add(first, "cloud");
        await started.Task;
        texts.Add(second, null);
        added.SetResult();
        await Until(() => texts.Of(second)?.Status == RecordingTextStatus.Ready);
        await texts.ShutdownAsync();
        var next = Texts((_, _, _, _) => throw new InvalidOperationException());
        await next.ResumeAsync(Found(first, second));
        Assert.Equal(first + "cloud", next.Of(first.ToUpperInvariant())?.Text);
        Assert.Equal(second, next.Of(second)?.Text);
        Assert.Equal("cloud", next.Of(first)?.AllowedService);
        Assert.Null(next.Of(second)?.AllowedService);
        await next.ForgetAsync(first);
        Assert.Null(next.Of(first));
        Assert.Equal(second, next.Of(second)?.Text);
        Assert.Equal(second, Assert.Single(await new RecordingTextStore(_directory).ReadAllAsync()).Value.Text);
    });

    [Fact]
    public Task LegacyTextMovesOnlyForAUniqueNameAcrossAllFolders() => OneAtATime(async () =>
    {
        Directory.CreateDirectory(_directory);
        var first = Path.Combine(_directory, "a", "Meeting.wav");
        var second = Path.Combine(_directory, "b", "Meeting.wav");
        var unique = Path.Combine(_directory, "a", "Notes.wav");
        var own = $"recording-20260701-{Guid.NewGuid():N}.wav";
        var store = new RecordingTextStore(_directory);
        store.Write(own, new() { Status = RecordingTextStatus.Ready, Text = "own" });
        foreach (var name in new[] { "Meeting", "Notes" })
            File.WriteAllText(Path.Combine(_directory, name + ".json"), """{"Status":"Ready","Text":"old"}""");
        async IAsyncEnumerable<IReadOnlyList<string>> Folders()
        {
            yield return [first, unique];
            await Task.Yield();
            yield return [first, second, unique, Path.Combine("moved", own)];
        }
        var texts = Texts((_, _, _, _) => throw new InvalidOperationException());
        await texts.ResumeAsync(Folders());
        Assert.Null(texts.Of(first));
        Assert.Null(texts.Of(second));
        await texts.ForgetAsync(first);
        Assert.True(File.Exists(Path.Combine(_directory, "Meeting.json")));
        Assert.Equal("old", texts.Of(unique)?.Text);
        Assert.False(File.Exists(Path.Combine(_directory, "Notes.json")));
        Assert.Equal("own", texts.Of(Path.Combine("moved", own))?.Text);
        var again = Texts((_, _, _, _) => throw new InvalidOperationException());
        await again.ResumeAsync(Found(unique));
        Assert.Equal("old", again.Of(unique)?.Text);
        Assert.Null(again.Of(Path.Combine("other", "Notes.wav")));
    });

    private RecordingTexts Texts(Func<string, string?, IProgress<double>, CancellationToken, Task<FileTranscriptionOutput>> transcribe)
    {
        var texts = new RecordingTexts(new(_directory), (path, text, progress, ct) => transcribe(path, text.AllowedService, progress, ct), (_, _) => null);
        _started.Add(texts);
        return texts;
    }
    private static FileTranscriptionOutput Output(string text) => new(text, "engine", "model", 1, [new("a", 0, 1)]);
    private static async Task Until(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500 && !condition(); attempt++) await Task.Delay(10);
        Assert.True(condition());
    }

    // Two seconds of sound, then a pause of a fifth of a second.
    private static float[] Speech(int seconds)
    {
        var samples = new float[seconds * Rate];
        for (var index = 0; index < samples.Length; index++)
            if (index % (Rate * 22 / 10) is var at && at > Rate / 10 && at < Rate * 21 / 10) samples[index] = 0.3f * MathF.Sin(index * 0.2f);
        return samples;
    }
    private sealed class Collect(List<double> values) : IProgress<double> { public void Report(double value) => values.Add(value); }
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan time) => _ticks += time.Ticks;
    }
}
