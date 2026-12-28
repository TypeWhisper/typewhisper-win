using NAudio.Wave;
using TypeWhisper.WinUI.Platform;
using Xunit;

// NAudio raises one callback per WASAPI packet and drains every packet of a wake-up back to back,
// so the timeline must place such a burst as a whole rather than end each packet at its receipt.
public sealed class SystemAudioTimelineTests
{
    private const int Packet = 160; // 10 ms at 16 kHz

    [Fact]
    public void PacketsDrainedInOneWakeUpEndWhenTheFirstArrived()
    {
        var (service, capture, clock, published) = Start();
        clock.Burst(capture, seconds: 1.0, packets: 5);

        var samples = service.StopCapture(TimeSpan.FromSeconds(1.0));

        Assert.Equal(samples, published);

        Assert.Equal(16000, samples.Length);
        Assert.Equal(16000 - 5 * Packet, Array.FindIndex(samples, sample => sample > 0));
    }

    [Fact]
    public void SchedulingJitterBetweenWakeUpsStaysContiguous()
    {
        var (service, capture, clock, published) = Start();
        clock.Burst(capture, seconds: 1.0, packets: 5);
        clock.Burst(capture, seconds: 1.062, packets: 5);

        var samples = service.StopCapture(TimeSpan.FromSeconds(1.062));

        Assert.Equal(samples, published);

        var sound = samples.AsSpan(16000 - 5 * Packet, 10 * Packet).ToArray();
        Assert.All(sound, sample => Assert.NotEqual(0f, sample));
        Assert.Equal(16000 + 5 * Packet, Array.FindLastIndex(samples, sample => sample > 0) + 1);
    }

    [Fact]
    public void SilenceBetweenWakeUpsIsKept()
    {
        var (service, capture, clock, published) = Start();
        clock.Burst(capture, seconds: 1.0, packets: 5);
        clock.Burst(capture, seconds: 1.5, packets: 5);

        var samples = service.StopCapture(TimeSpan.FromSeconds(1.5));

        Assert.Equal(samples, published);

        Assert.Equal(24000, samples.Length);
        Assert.All(samples.AsSpan(16000, 24000 - 5 * Packet - 16000).ToArray(), sample => Assert.Equal(0f, sample));
        Assert.All(samples.AsSpan(24000 - 5 * Packet).ToArray(), sample => Assert.NotEqual(0f, sample));
    }

    // The recorder drains a capture while it runs (issue #859); what it takes plus the stop's remainder must be the
    // timeline an undrained capture returns.
    [Fact]
    public void DrainedSamplesAndTheStopRemainderMatchAnUndrainedCapture()
    {
        var (whole, wholeCapture, wholeClock, _) = Start();
        var (drained, drainedCapture, drainedClock, published) = Start();
        var taken = new List<float>();
        foreach (var (capture, clock, service, drain) in new[] { (wholeCapture, wholeClock, whole, false), (drainedCapture, drainedClock, drained, true) })
        {
            foreach (var seconds in new[] { 1.0, 1.062, 1.5 })
            {
                clock.Burst(capture, seconds, packets: 5);
                if (drain) taken.AddRange(service.TakeFinalSamples());
            }
        }
        var expected = whole.StopCapture(TimeSpan.FromSeconds(1.5));
        Assert.NotEmpty(taken);
        taken.AddRange(drained.StopCapture(TimeSpan.FromSeconds(1.5)));
        Assert.Equal(expected, taken);
        Assert.Equal(expected, published);
    }

    // Loopback sends nothing while nothing plays; that silence is taken as it passes, not padded all at once later.
    [Fact]
    public void LongSilenceIsTakenWhileItPassesAndTheTimelineStaysTheSame()
    {
        var (whole, wholeCapture, wholeClock, _) = Start();
        wholeClock.Burst(wholeCapture, seconds: 1.0, packets: 5);
        wholeClock.Burst(wholeCapture, seconds: 10.0, packets: 5);
        var expected = whole.StopCapture(TimeSpan.FromSeconds(10.0));

        var (drained, capture, clock, published) = Start();
        clock.Burst(capture, seconds: 1.0, packets: 5);
        clock.Advance(seconds: 10.0);
        var taken = drained.TakeFinalSamples().ToList();
        Assert.Equal(16000 * 8, taken.Count);
        clock.Burst(capture, seconds: 10.0, packets: 5);
        taken.AddRange(drained.StopCapture(TimeSpan.FromSeconds(10.0)));

        Assert.Equal(expected, taken);
        Assert.Equal(expected, published);
    }

    // Unplugging headphones ends the capture; the recording goes on with the next device and keeps its timeline.
    [Fact]
    public void AnOutputIsRecordedOnlyWhileItsCaptureRuns()
    {
        var service = new SystemAudioCaptureService(new FakeFactory(new FakeCapture { DeviceId = "cue-output", DeviceName = "Speakers" }));
        Assert.False(SystemAudioCaptureService.Records("cue-output"));
        service.StartCapture(null);
        Assert.True(SystemAudioCaptureService.Records("cue-output"));
        Assert.False(SystemAudioCaptureService.Records("another-output"));
        service.StopCapture();
        Assert.False(SystemAudioCaptureService.Records("cue-output"));
    }

    [Fact]
    public void ALostDeviceLeavesSilenceUntilTheCaptureIsReconnected()
    {
        var (service, first, clock, published, factory) = StartWithFactory();
        clock.Burst(first, seconds: 1.0, packets: 5);
        first.End();
        Assert.True(service.IsInterrupted);
        Assert.False(service.IsRecording);
        clock.Advance(seconds: 6.0);
        var taken = service.TakeFinalSamples().ToList();
        Assert.Equal(16000 * 4, taken.Count);

        var second = new FakeCapture { DeviceId = "speakers", DeviceName = "Speakers" };
        factory.Next = second;
        service.Reconnect();
        Assert.True(first.Disposed);
        Assert.Equal("Speakers", service.DeviceName);
        Assert.False(service.IsInterrupted);
        clock.Burst(first, seconds: 7.0, packets: 5);
        clock.Burst(second, seconds: 8.0, packets: 5);
        taken.AddRange(service.StopCapture(TimeSpan.FromSeconds(8.0)));

        Assert.Equal(16000 * 8, taken.Count);
        Assert.Equal(taken, published);
        Assert.Equal(16000 - 5 * Packet, taken.FindIndex(sample => sample > 0));
        Assert.All(taken.GetRange(16000, 16000 * 7 - 5 * Packet), sample => Assert.Equal(0f, sample));
        Assert.All(taken.GetRange(16000 * 8 - 5 * Packet, 5 * Packet), sample => Assert.NotEqual(0f, sample));
    }

    [Fact]
    public void WhatTheNewDeviceDeliversWhileItOpensIsKeptAlsoAfterTheOldOneWentAway()
    {
        var (service, first, clock, _, factory) = StartWithFactory();
        clock.Burst(first, seconds: 1.0, packets: 5);
        first.End();
        var second = factory.Next = new FakeCapture();
        second.Starting = () => clock.Burst(second, seconds: 2.0, packets: 5);
        service.Reconnect();
        var samples = service.StopCapture(TimeSpan.FromSeconds(2.0));
        Assert.Equal(16000 * 2, samples.Length);
        Assert.Equal(10 * Packet, samples.Count(sample => sample > 0));
        Assert.All(samples[^(5 * Packet)..], sample => Assert.NotEqual(0f, sample));
    }

    [Fact]
    public void ACaptureThatCouldNotBeReleasedIsReleasedBeforeTheNextOneStarts()
    {
        var (service, first, _, _, factory) = StartWithFactory();
        first.FailsToDispose = true;
        factory.Next = new FakeCapture();
        service.Reconnect();
        service.StopCapture(TimeSpan.FromSeconds(1.0));
        Assert.False(first.Disposed);
        first.FailsToDispose = false;
        factory.Next = new FakeCapture { FailsToStart = true };
        Assert.Throws<IOException>(() => service.StartCapture());
        Assert.True(first.Disposed);
    }

    [Fact]
    public void AFailedReconnectKeepsWhatWasCapturedAndCanBeRepeated()
    {
        var (service, first, clock, _, factory) = StartWithFactory();
        clock.Burst(first, seconds: 1.0, packets: 5);
        first.End();
        factory.Next = null;
        Assert.Throws<InvalidOperationException>(service.Reconnect);
        factory.Next = new FakeCapture { FailsToStart = true };
        Assert.Throws<IOException>(service.Reconnect);
        Assert.True(service.IsInterrupted);
        var second = factory.Next = new FakeCapture();
        service.Reconnect();
        clock.Burst(second, seconds: 2.0, packets: 5);
        var samples = service.StopCapture(TimeSpan.FromSeconds(2.0));
        Assert.Equal(16000 * 2, samples.Length);
        Assert.Equal(10 * Packet, samples.Count(sample => sample > 0));
    }

    [Fact]
    public void AReplacedCaptureThatCannotBeReleasedIsReleasedLater()
    {
        var (service, first, _, _, factory) = StartWithFactory();
        first.FailsToDispose = true;
        first.End();
        factory.Next = new FakeCapture();
        service.Reconnect();
        Assert.False(first.Disposed);
        first.FailsToDispose = false;
        service.StopCapture(TimeSpan.FromSeconds(1.0));
        Assert.True(first.Disposed);
    }

    [Fact]
    public void ACaptureOfTheDefaultOutputNoticesANewDefault()
    {
        var (service, _, _, _, factory) = StartWithFactory();
        Assert.False(service.DeviceMoved);
        factory.DefaultDeviceId = "speakers";
        Assert.True(service.DeviceMoved);
        factory.DefaultDeviceId = null;
        Assert.False(service.DeviceMoved);
        service.StopCapture();

        // A chosen device is never replaced by another one.
        service.StartCapture("headphones");
        factory.DefaultDeviceId = "speakers";
        Assert.False(service.DeviceMoved);
    }

    // The old device delivers until the new one runs, so moving on purpose leaves nothing out.
    [Fact]
    public void AnotherDeviceChosenWhileCapturingFollowsWithoutAGap()
    {
        var (service, first, clock, _, factory) = StartWithFactory();
        clock.Burst(first, seconds: 1.0, packets: 100);
        var second = new FakeCapture { DeviceId = "speakers", DeviceName = "Speakers" };
        factory.Next = second;
        // The old device delivers its last packets while the new one opens, which is heard a little later.
        second.Starting = () => { Assert.False(first.Disposed); clock.Burst(first, seconds: 2.0, packets: 100); clock.Burst(second, seconds: 2.04, packets: 10); };
        service.Choose("speakers");
        Assert.True(service.DeviceMoved);
        service.Reconnect();
        Assert.False(service.DeviceMoved);
        Assert.Equal("speakers", factory.Requested);
        Assert.True(first.Disposed);
        clock.Burst(second, seconds: 3.0, packets: 96);
        var samples = service.StopCapture(TimeSpan.FromSeconds(3.0));
        Assert.Equal(16000 * 3, samples.Length);
        Assert.All(samples, sample => Assert.NotEqual(0f, sample));
    }

    // An output on which nothing plays delivers nothing, so its track lags behind when the new one is heard at once.
    [Fact]
    public void TheFirstSoundOfAnotherDeviceIsKeptAfterASilentOne()
    {
        var (service, first, clock, _, factory) = StartWithFactory();
        clock.Burst(first, seconds: 1.0, packets: 100);
        var second = factory.Next = new FakeCapture { DeviceId = "speakers", DeviceName = "Speakers" };
        second.Starting = () => clock.Burst(second, seconds: 5.0, packets: 10);
        service.Choose("speakers");
        service.Reconnect();
        clock.Burst(second, seconds: 6.0, packets: 100);
        var samples = service.StopCapture(TimeSpan.FromSeconds(6.0));
        Assert.Equal(16000 * 6, samples.Length);
        Assert.All(samples.AsSpan(16000, 16000 * 4 - 10 * Packet).ToArray(), sample => Assert.Equal(0f, sample));
        Assert.All(samples.AsSpan(16000 * 5 - 10 * Packet).ToArray(), sample => Assert.NotEqual(0f, sample));
    }

    [Fact]
    public void TheDefaultOutputTakesThePlaceOfAMissingDeviceUntilItIsBack()
    {
        var factory = new FakeFactory(new FakeCapture { DeviceId = "speakers", DeviceName = "Speakers" }) { DefaultDeviceId = "speakers" };
        var service = new SystemAudioCaptureService(factory) { FallsBack = true };
        service.StartCapture("headphones");
        Assert.Null(factory.Requested);
        Assert.True(service.UsesFallback);
        Assert.False(service.DeviceMoved);
        factory.Devices = [new("headphones", "Headphones")];
        Assert.True(service.DeviceMoved);
        factory.Next = new FakeCapture { DeviceId = "headphones", DeviceName = "Headphones" };
        service.Reconnect();
        Assert.Equal("headphones", factory.Requested);
        Assert.False(service.UsesFallback);
        Assert.False(service.DeviceMoved);
    }

    [Fact]
    public void ASourceThatJoinsLateStartsAtItsPlaceWithoutThePastOrAnEarlierCapture()
    {
        var (service, first, clock, _, factory) = StartWithFactory();
        clock.Burst(first, seconds: 1.0, packets: 5);
        service.StopCapture(TimeSpan.FromSeconds(1.0));
        factory.Next = null;
        Assert.Throws<InvalidOperationException>(() => service.StartCapture());
        Assert.Empty(service.TakeFinalSamples());

        var second = factory.Next = new FakeCapture();
        clock.Advance(seconds: 20.0);
        service.StartCapture(timelineOffset: TimeSpan.FromHours(4), offsetIsTaken: true);
        clock.Burst(second, seconds: 21.0, packets: 5);
        var samples = service.StopCapture(TimeSpan.FromHours(4) + TimeSpan.FromSeconds(1));
        Assert.Equal(16000, samples.Length);
        Assert.Equal(16000 - 5 * Packet, Array.FindIndex(samples, sample => sample > 0));
    }

    private static (SystemAudioCaptureService Service, FakeCapture Capture, FakeClock Clock, List<float> Published, FakeFactory Factory) StartWithFactory()
    {
        var capture = new FakeCapture { DeviceId = "headphones", DeviceName = "Headphones" };
        var factory = new FakeFactory(capture) { DefaultDeviceId = "headphones" };
        var clock = new FakeClock();
        var published = new List<float>();
        var service = new SystemAudioCaptureService(factory, () => clock.Now);
        service.SamplesAvailable += (_, e) => published.AddRange(e.Samples);
        service.StartCapture();
        return (service, capture, clock, published, factory);
    }

    // The published chunks must add up to the stopped capture, so streaming consumers see the
    // same timeline even though a burst moves earlier while its packets arrive.
    private static (SystemAudioCaptureService Service, FakeCapture Capture, FakeClock Clock, List<float> Published) Start()
    {
        var capture = new FakeCapture();
        var clock = new FakeClock();
        var published = new List<float>();
        var service = new SystemAudioCaptureService(new FakeFactory(capture), () => clock.Now);
        service.SamplesAvailable += (_, e) => published.AddRange(e.Samples);
        service.StartCapture();
        return (service, capture, clock, published);
    }

    private sealed class FakeClock
    {
        internal TimeSpan Now { get; private set; }

        internal void Advance(double seconds) => Now = TimeSpan.FromSeconds(seconds);

        internal void Burst(FakeCapture capture, double seconds, int packets)
        {
            for (var packet = 0; packet < packets; packet++)
            {
                Now = TimeSpan.FromSeconds(seconds) + TimeSpan.FromTicks(packet * 1000);
                capture.Raise(Packet);
            }
        }
    }

    private sealed class FakeFactory(FakeCapture capture) : ISystemAudioLoopbackCaptureFactory
    {
        public IReadOnlyList<SystemAudioOutputDevice> GetAvailableDevices() => Devices;
        internal IReadOnlyList<SystemAudioOutputDevice> Devices { get; set; } = [];
        internal string? Requested { get; private set; }
        internal FakeCapture? Next { get; set; } = capture;
        internal string? DefaultDeviceId { get; set; }
        public string? GetDefaultDeviceId() => DefaultDeviceId;
        public ISystemAudioLoopbackCapture Create(string? deviceId) => (Requested = deviceId, Next).Next ?? throw new InvalidOperationException("no device");
    }

    private sealed class FakeCapture : ISystemAudioLoopbackCapture
    {
        public event EventHandler<AudioInputDataAvailableEventArgs>? DataAvailable;
        public event EventHandler<AudioInputRecordingStoppedEventArgs>? RecordingStopped;
        public string? DeviceId { get; init; }
        public string? DeviceName { get; init; }
        internal bool FailsToStart { get; init; }
        internal bool Disposed { get; private set; }
        public WaveFormat WaveFormat { get; } = new(16000, 16, 1);
        internal Action? Starting { get; set; }
        public void StartRecording() { Starting?.Invoke(); if (FailsToStart) throw new IOException("busy"); }
        public void StopRecording() { }
        internal bool FailsToDispose { get; set; }
        public void Dispose() { if (FailsToDispose) throw new IOException("in use"); Disposed = true; }
        // The device went away.
        internal void End() => RecordingStopped?.Invoke(this, new AudioInputRecordingStoppedEventArgs(new IOException("device invalidated")));

        internal void Raise(int samples)
        {
            var buffer = new byte[samples * sizeof(short)];
            for (var offset = 0; offset < buffer.Length; offset += sizeof(short))
                BitConverter.TryWriteBytes(buffer.AsSpan(offset), (short)16384);
            DataAvailable?.Invoke(this, new AudioInputDataAvailableEventArgs(buffer, buffer.Length));
        }
    }
}
