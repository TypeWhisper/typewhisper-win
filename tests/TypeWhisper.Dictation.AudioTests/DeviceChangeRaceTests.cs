using NAudio.Wave;
using TypeWhisper.Core.Services;
using TypeWhisper.WinUI.Platform;
using Xunit;

public sealed class DeviceChangeRaceTests
{
    private static readonly AudioInputDeviceInfo QuadCast = new(0, "quadcast", "Microphone (QuadCast)", true);
    private static readonly AudioInputDeviceInfo Headset = new(1, "headset", "Microphone (Headset)", false);

    [Fact]
    public async Task DeviceCheckDoesNotStopARecordingThatMovedToTheFallbackMeanwhile()
    {
        var devices = new Devices { List = [QuadCast, Headset] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        audio.SetMicrophonePriorityList([new(QuadCast.Id, QuadCast.Name), new(Headset.Id, Headset.Name)]);
        Assert.True(audio.WarmUp());
        var lost = false;
        audio.DeviceLost += (_, _) => lost = true;

        // The QuadCast is switched off. Starting a recording finds its prepared capture stale and
        // releases it while a device notification is checked on another thread.
        devices.List = [Headset with { DeviceNumber = 0 }];
        Task? check = null;
        captures.Created[0].Capture.OnStop = () =>
        {
            using var enumerated = new ManualResetEventSlim();
            devices.OnEnumerate = enumerated.Set;
            check = Task.Run(audio.CheckForDeviceChanges);
            Assert.True(enumerated.Wait(TimeSpan.FromSeconds(5)));
            // Give the check time to reach its decision while the recording start holds the capture.
            Thread.Sleep(200);
        };

        audio.StartRecording(enableRecovery: false);
        await check!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Headset.Id, captures.Created[^1].DeviceId);
        Assert.True(audio.IsRecording);
        Assert.True(captures.Created[^1].Capture.Running);
        Assert.False(lost);
    }

    [Fact]
    public void ReconnectingPreferredMicrophoneDoesNotStopARecordingOnTheFallback()
    {
        var devices = new Devices { List = [Headset with { DeviceNumber = 0 }] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        audio.SetMicrophonePriorityList([new(QuadCast.Id, QuadCast.Name), new(Headset.Id, Headset.Name)]);
        audio.StartRecording(enableRecovery: false);
        Assert.True(audio.IsRecording);
        var lost = false;
        audio.DeviceLost += (_, _) => lost = true;

        // The QuadCast returns in front of the headset, which moves from index 0 to 1.
        devices.List = [QuadCast, Headset];
        audio.CheckForDeviceChanges();

        Assert.True(audio.IsRecording);
        Assert.False(lost);
        Assert.Equal(Headset.Id, captures.Created[^1].DeviceId);
        audio.StopRecording();

        // The deferred move to the preferred microphone happens with the next recording.
        audio.StartRecording(enableRecovery: false);
        Assert.Equal(QuadCast.Id, captures.Created[^1].DeviceId);
    }

    // The recorder takes the samples about once a second and opens a new capture itself; the part it had not taken yet when
    // the microphone went away belongs to the recording as well.
    [Fact]
    public void ARecordingThatLosesItsMicrophoneKeepsWhatWasNotTakenYetAndCanGoOnWithAnother()
    {
        var devices = new Devices { List = [QuadCast, Headset] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        audio.SetMicrophonePriorityList([new(QuadCast.Id, QuadCast.Name), new(Headset.Id, Headset.Name)]);
        audio.StartRecording(enableRecovery: false, normalize: false);
        captures.Created[^1].Capture.Deliver(160);
        Assert.Equal(160, audio.TakeRecordedSamples().Length);
        captures.Created[^1].Capture.Deliver(80);

        devices.List = [Headset with { DeviceNumber = 0 }];
        audio.CheckForDeviceChanges();
        Assert.False(audio.IsRecording);
        Assert.Equal(80, audio.TakeRecordedSamples().Length);
        Assert.Empty(audio.TakeRecordedSamples());

        audio.StartRecording(enableRecovery: false, normalize: false);
        Assert.True(audio.IsRecording);
        Assert.Equal(Headset.Name, audio.ActiveDeviceName);
        captures.Created[^1].Capture.Deliver(40);
        Assert.Equal(40, audio.TakeRecordedSamples().Length);
    }

    // Windows ends a capture when a headset changes its profile, when the format of the microphone changes and after sleep.
    // The microphone is still listed then, but nothing records any more.
    [Fact]
    public void ARecordingThatWindowsEndsIsReportedAlthoughItsMicrophoneIsStillThere()
    {
        var devices = new Devices { List = [QuadCast] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        var lost = 0;
        audio.DeviceLost += (_, _) => lost++;
        audio.StartRecording(enableRecovery: false);
        captures.Created[^1].Capture.Deliver(160);

        captures.Created[^1].Capture.Fail();

        Assert.False(audio.IsRecording);
        Assert.Equal(1, lost);

        audio.StartRecording(enableRecovery: false);
        Assert.True(audio.IsRecording);
        Assert.Equal(1, lost);
    }

    // A dictation asks to keep what was said until its microphone went away, either because Windows ended the capture or
    // because the microphone is no longer listed. The recording then stays active until the stop has taken the samples.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADictationThatLosesItsMicrophoneReturnsItsSamplesOnceWithTheStop(bool unplugged)
    {
        var devices = new Devices { List = [QuadCast] };
        var captures = new Captures();
        // Nothing arrives any more, so a stop that waited for the end of the last word would never finish.
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan) { StopDrainLimit = Timeout.InfiniteTimeSpan };
        var lost = 0;
        audio.DeviceLost += (_, _) => { lost++; Assert.True(audio.HasKeptRecording); };
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        captures.Created[^1].Capture.Deliver(160, 8192);

        Lose(devices, captures, audio, unplugged);

        Assert.Equal(1, lost);
        Assert.True(audio.IsRecording);
        var stopped = await audio.StopRecordingWithRecoveryAsync().WaitAsync(Limit);
        Assert.True(stopped.MicrophoneLost);
        Assert.Equal(160, stopped.Samples!.Length);
        // Raised to the normalization peak like every stopped dictation; a quarter of full scale came in.
        Assert.All(stopped.Samples, sample => Assert.True(sample > 0.5f));
        Assert.True(audio.HasSpeechEnergy);
        Assert.False(audio.IsRecording);
        Assert.False(audio.HasKeptRecording);
        Assert.Equal(new AudioRecordingResult(null, null), await audio.StopRecordingWithRecoveryAsync());

        devices.List = [QuadCast];
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        captures.Created[^1].Capture.Deliver(40);
        var next = audio.StopRecording()!;
        Assert.Equal(40, next.Length);
    }

    [Fact]
    public async Task TheNextMicrophoneNeitherAddsToAKeptDictationNorIsClosedByItsStop()
    {
        var devices = new Devices { List = [QuadCast, Headset] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        audio.SetMicrophonePriorityList([new(QuadCast.Id, QuadCast.Name), new(Headset.Id, Headset.Name)]);
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        captures.Created[^1].Capture.Deliver(160);

        Lose(devices, captures, audio, unplugged: true, Headset with { DeviceNumber = 0 });
        var next = captures.Created[^1];
        Assert.Equal(Headset.Id, next.DeviceId);
        next.Capture.Deliver(80);
        var stopped = await audio.StopRecordingWithRecoveryAsync().WaitAsync(Limit);

        Assert.Equal(160, stopped.Samples!.Length);
        Assert.False(next.Capture.Disposed);
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        Assert.Same(next.Capture, captures.Created[^1].Capture);
        next.Capture.Deliver(40);
        Assert.Equal(40, audio.StopRecording()!.Length);
    }

    [Fact]
    public async Task LosingTheNextMicrophoneAsWellKeepsTheFirstSamples()
    {
        var devices = new Devices { List = [QuadCast, Headset] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        audio.SetMicrophonePriorityList([new(QuadCast.Id, QuadCast.Name), new(Headset.Id, Headset.Name)]);
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        captures.Created[^1].Capture.Deliver(160);

        Lose(devices, captures, audio, unplugged: true, Headset with { DeviceNumber = 0 });
        Lose(devices, captures, audio, unplugged: true);
        var stopped = await audio.StopRecordingWithRecoveryAsync().WaitAsync(Limit);

        Assert.True(stopped.MicrophoneLost);
        Assert.Equal(160, stopped.Samples!.Length);
    }

    [Fact]
    public async Task AMicrophoneThatGoesAwayDuringTheStopEndsTheWaitAndKeepsTheSamples()
    {
        var devices = new Devices { List = [QuadCast] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan) { StopDrainLimit = Timeout.InfiniteTimeSpan };
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        captures.Created[^1].Capture.Deliver(160);

        var stop = audio.StopRecordingWithRecoveryAsync();
        Assert.False(stop.IsCompleted);
        Lose(devices, captures, audio, unplugged: true);

        Assert.Equal(160, (await stop.WaitAsync(Limit)).Samples!.Length);
    }

    [Fact]
    public async Task ADictationThatLosesItsMicrophoneBeforeAnySoundEndsWithoutSamplesButSaysWhy()
    {
        var devices = new Devices { List = [QuadCast] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);

        Lose(devices, captures, audio, unplugged: false);

        Assert.Equal(new AudioRecordingResult(null, null, MicrophoneLost: true), await audio.StopRecordingWithRecoveryAsync().WaitAsync(Limit));
        Assert.False(audio.IsRecording);
    }

    [Fact]
    public async Task CancelingAfterTheLossDiscardsTheSamples()
    {
        var devices = new Devices { List = [QuadCast] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan);
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        captures.Created[^1].Capture.Deliver(160);
        Lose(devices, captures, audio, unplugged: false);

        // The session cancels with a stop that waits for nothing and ignores what it returns.
        await audio.StopRecordingAsync(new CancellationToken(canceled: true)).WaitAsync(Limit);

        Assert.False(audio.IsRecording);
        Assert.Null(await audio.StopRecordingAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePrerollListensAgainOnceTheKeptSamplesAreTaken(bool unplugged)
    {
        var devices = new Devices { List = [QuadCast, Headset] };
        var captures = new Captures();
        using var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan) { MicrophonePrerollEnabled = true };
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        captures.Created[^1].Capture.Deliver(160);

        Lose(devices, captures, audio, unplugged, Headset with { DeviceNumber = 0 });
        Assert.Equal(160, (await audio.StopRecordingWithRecoveryAsync().WaitAsync(Limit)).Samples!.Length);

        Assert.True(SpinWait.SpinUntil(() => captures.Latest is { Running: true }, Limit));
        captures.Latest!.Deliver(80);
        audio.StartRecording(enableRecovery: false, keepAfterLoss: true);
        Assert.Equal(80, audio.StopRecording()!.Length);
    }

    [Fact]
    public async Task TheRecoveryAudioOfAKeptDictationComesWithTheStopAndIsSavedOnlyWhenNobodyStops()
    {
        var folder = Directory.CreateTempSubdirectory("tw-lost-microphone").FullName;
        try
        {
            await using var store = new DictationRecoveryAudioStore(folder);
            var devices = new Devices { List = [QuadCast] };
            var captures = new Captures();
            using (var audio = new AudioRecordingService(devices, captures, Timeout.InfiniteTimeSpan, deviceChangeNotifier: null, store))
            {
                audio.StartRecording(enableRecovery: true, keepAfterLoss: true);
                captures.Created[^1].Capture.Deliver(1600, 8192);
                Lose(devices, captures, audio, unplugged: false);
                var stopped = await audio.StopRecordingWithRecoveryAsync().WaitAsync(Limit);
                Assert.NotNull(stopped.RecoveryLease);
                Assert.Empty(store.Recordings);
                await stopped.RecoveryLease.DiscardAsync();
                Assert.Empty(store.Recordings);

                audio.StartRecording(enableRecovery: true, keepAfterLoss: true);
                captures.Created[^1].Capture.Deliver(1600, 8192);
                Lose(devices, captures, audio, unplugged: false);
            }
            Assert.True(SpinWait.SpinUntil(() => store.Recordings.Count == 1, Limit));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>Takes the microphone in use away: out of the device list, or with a capture that Windows ends.</summary>
    private static void Lose(Devices devices, Captures captures, AudioRecordingService audio, bool unplugged, params AudioInputDeviceInfo[] left)
    {
        if (!unplugged) { captures.Created[^1].Capture.Fail(); return; }
        devices.List = left;
        audio.CheckForDeviceChanges();
    }

    private sealed class Devices : IAudioInputDeviceProvider
    {
        public volatile AudioInputDeviceInfo[] List = [];
        public Action? OnEnumerate;
        public int DeviceCount => List.Length;
        public string GetDeviceName(int index) => List[index].Name;
        public string? GetDefaultCaptureDeviceName() => List.FirstOrDefault(device => device.IsDefault)?.Name;
        public AudioInputDeviceInfo GetDeviceInfo(int index) => List[index];
        public IReadOnlyList<AudioInputDeviceInfo> GetDeviceInfos()
        {
            Interlocked.Exchange(ref OnEnumerate, null)?.Invoke();
            return List;
        }
    }

    private sealed class Captures : IAudioInputCaptureFactory
    {
        public readonly List<(string DeviceId, Input Capture)> Created = [];

        public IAudioInputCapture Create(AudioInputDeviceSelection device, WaveFormat format, int bufferMilliseconds)
        {
            var capture = new Input();
            Created.Add((device.Id, capture));
            Latest = capture;
            return capture;
        }

        /// <summary>The newest capture, for tests that wait for one opened on another thread.</summary>
        public volatile Input? Latest;
    }

    private sealed class Input : IAudioInputCapture
    {
        public Action? OnStop;
        public volatile bool Running;
        public bool CanRestartAfterStop => true;
        public WaveFormat WaveFormat { get; } = new(16000, 16, 1);
        public event EventHandler<AudioInputDataAvailableEventArgs>? DataAvailable;
        public event EventHandler<AudioInputRecordingStoppedEventArgs>? RecordingStopped;
        public volatile bool Disposed;
        public void Deliver(int samples, short level = 0)
        {
            var bytes = new byte[samples * 2];
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(bytes).Fill(level);
            DataAvailable?.Invoke(this, new(bytes, bytes.Length));
        }
        public void Fail()
        {
            Running = false;
            RecordingStopped?.Invoke(this, new(new InvalidOperationException("AUDCLNT_E_RESOURCES_INVALIDATED")));
        }
        public void Prepare() { }
        public void StartRecording() => Running = true;

        public void StopRecording()
        {
            Interlocked.Exchange(ref OnStop, null)?.Invoke();
            Running = false;
            RecordingStopped?.Invoke(this, new());
        }

        public void Dispose() { Running = false; Disposed = true; }
    }
}
