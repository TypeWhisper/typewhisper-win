using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecorderPreferencesStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "recorder-preferences-" + Guid.NewGuid());
    private string SettingsPath => Path.Combine(_directory, "recorder.json");

    [Fact]
    public void OnlyAppRecordingsUseAutomaticTranscriptionAndServicePrompts()
    {
        foreach (var enabled in new[] { true, false })
        foreach (var allowed in new[] { true, false })
        {
            var settings = new RecorderPreferences { TranscribeAfterStopping = enabled, AskedService = "cloud", ServiceAllowed = allowed };
            Assert.Equal(enabled && allowed ? RecordingTextPlan.Transcribe : RecordingTextPlan.Nothing, settings.PlanFor("cloud"));
            Assert.Equal(enabled ? RecordingTextPlan.Ask : RecordingTextPlan.Nothing, settings.PlanFor("other"));
            Assert.Equal(enabled ? RecordingTextPlan.Transcribe : RecordingTextPlan.Nothing, settings.PlanFor(null));
            foreach (var service in new[] { "cloud", "other", null })
                Assert.Equal(RecordingTextPlan.Nothing, settings.PlanFor(service, startedByApi: true));
        }
    }

    [Fact]
    public void MissingFileRecordsTheComputerWithoutWriting()
    {
        var store = new RecorderPreferencesStore(SettingsPath);
        Assert.False(store.Current.MicrophoneEnabled);
        Assert.True(store.Current.SystemAudioEnabled);
        Assert.Null(store.Current.OutputDeviceId);
        Assert.Null(store.Error);
        Assert.False(Directory.Exists(_directory));
    }

    // Versions up to 1.3 recorded the microphone and wrote no file until a source was changed.
    [Fact]
    public async Task AMicrophoneRecordingOfAnEarlierVersionKeepsTheMicrophoneOn()
    {
        var recordings = Path.Combine(_directory, "recordings");
        Directory.CreateDirectory(recordings);
        var earlier = Path.Combine(recordings, $"recording-Interview-20260901-080000-{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(earlier, TypeWhisper.Core.Audio.WavEncoder.Encode(new float[1600], 16000, 1));
        await SaveRecordingAsync(recordings);

        var store = new RecorderPreferencesStore(SettingsPath, recordings);
        Assert.Equal((true, false), (store.Current.MicrophoneEnabled, store.Current.SystemAudioEnabled));
        Assert.Null(store.Error);
        // Also once that recording is gone.
        File.Delete(earlier);
        Assert.True(new RecorderPreferencesStore(SettingsPath, recordings).Current.MicrophoneEnabled);
    }

    [Fact]
    public async Task ARecordingOfThisVersionDoesNotTurnTheMicrophoneOn()
    {
        var recordings = Path.Combine(_directory, "recordings");
        await SaveRecordingAsync(recordings);
        File.WriteAllText(Path.Combine(recordings, $"recording-20260901-080000-{Guid.NewGuid():N}.wav"), "damaged");
        File.WriteAllBytes(Path.Combine(recordings, "copied by the user.wav"), TypeWhisper.Core.Audio.WavEncoder.Encode(new float[1600], 16000, 1));
        var store = new RecorderPreferencesStore(SettingsPath, recordings);
        Assert.Equal((false, true), (store.Current.MicrophoneEnabled, store.Current.SystemAudioEnabled));
        Assert.False(File.Exists(SettingsPath));
    }

    private static async Task SaveRecordingAsync(string folder)
    {
        using var spool = new RecorderSpool(Path.Combine(folder, "unsaved"));
        spool.Append(RecorderTrack.System, new float[1600]);
        spool.EndSegment(TimeSpan.FromSeconds(0.1));
        await RecorderWavStore.SaveAsync(folder, spool);
        spool.Delete();
    }

    [Fact]
    public void SourcesAndUnavailableDeviceSurviveReloadWithoutChangingEarlierSnapshot()
    {
        var store = new RecorderPreferencesStore(SettingsPath);
        var snapshot = store.Current;
        var changed = 0;
        store.Changed += () => changed++;
        Assert.Null(store.Save(new() { MicrophoneEnabled = false, SystemAudioEnabled = true, OutputDeviceId = "capture:unavailable-device" }));
        var reloaded = new RecorderPreferencesStore(SettingsPath);
        Assert.Equivalent(store.Current, reloaded.Current);
        Assert.Equal("capture:unavailable-device", reloaded.Current.OutputDeviceId);
        Assert.Equivalent(new RecorderPreferences(), snapshot);
        Assert.Equal(1, changed);
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void ChosenDevicesKeepTheirNamesAndABadNameCostsOnlyItself()
    {
        var store = new RecorderPreferencesStore(SettingsPath);
        Assert.Null(store.Current.MicrophoneId);
        store.Save(new() { OutputDeviceId = "out", OutputDeviceName = "Speakers", MicrophoneId = "in", MicrophoneName = "Headset" });
        var reloaded = new RecorderPreferencesStore(SettingsPath).Current;
        Assert.Equal(("out", "Speakers", "in", "Headset"), (reloaded.OutputDeviceId, reloaded.OutputDeviceName, reloaded.MicrophoneId, reloaded.MicrophoneName));
        store.Save(store.Current with { OutputDeviceId = null, MicrophoneId = RecorderPreferences.WindowsMicrophone });
        Assert.Equal((null, RecorderPreferences.WindowsMicrophone, null), (store.Current.OutputDeviceName, store.Current.MicrophoneId, store.Current.MicrophoneName));
        File.WriteAllText(SettingsPath, "{\"OutputDeviceId\":\"out\",\"OutputDeviceName\":\"bad\\nname\",\"MicrophoneId\":\"bad\\nid\",\"MicrophoneName\":\"Headset\"}");
        var repaired = new RecorderPreferencesStore(SettingsPath);
        Assert.Null(repaired.Error);
        Assert.Equal(("out", null, null, null), (repaired.Current.OutputDeviceId, repaired.Current.OutputDeviceName, repaired.Current.MicrophoneId, repaired.Current.MicrophoneName));
    }

    [Fact]
    public void TheModelForRecordingsIsKeptAndABadOneCostsOnlyItself()
    {
        var store = new RecorderPreferencesStore(SettingsPath);
        Assert.Null(store.Current.TextModel);
        store.Save(store.Current.WithTextModel(new("sherpa", "large"), "Large", null));
        var reloaded = new RecorderPreferencesStore(SettingsPath).Current;
        Assert.Equal((new RecordingModel("sherpa", "large"), "Large"), (reloaded.TextModel, reloaded.TextModelName));
        store.Save(store.Current.WithTextModel(null, "As for dictation", null));
        Assert.Equal((null, null), (store.Current.TextModel, store.Current.TextModelName));
        File.WriteAllText(SettingsPath, "{\"MicrophoneEnabled\":true,\"TextModel\":{\"Provider\":\"x\"},\"TextModelName\":\"Gone\"}");
        var repaired = new RecorderPreferencesStore(SettingsPath);
        Assert.Null(repaired.Error);
        Assert.Equal((true, null, null), (repaired.Current.MicrophoneEnabled, repaired.Current.TextModel, repaired.Current.TextModelName));
    }

    // The model for dictation belongs to a service that was allowed once. A model on this PC was chosen for recordings since,
    // so the service gets no recording when that model is gone, before the user has said so again.
    [Fact]
    public void AnEarlierYesDoesNotOutliveTheChoiceOfAModelOnThisPc()
    {
        var before = new RecorderPreferences().WithAnswer("cloud", true);
        Assert.Equal(RecordingTextPlan.Transcribe, before.PlanFor("cloud"));
        var own = before.WithTextModel(new("sherpa", "large"), "Large", null);
        Assert.Equal(RecordingTextPlan.Transcribe, own.PlanFor(null));
        Assert.Equal(RecordingTextPlan.Ask, own.PlanFor("cloud"));
        // Another model of the same service needs no second answer.
        Assert.Equal(RecordingTextPlan.Transcribe, before.WithTextModel(new("cloud", "other"), "Other", "cloud").PlanFor("cloud"));
        Assert.Equal(RecordingTextPlan.Ask, before.WithTextModel(new("cloud2", "other"), "Other", "cloud2").PlanFor("cloud2"));
    }

    [Fact]
    public void FilesAndTheTextWhileRecordingAskForTheServiceOfDictationThemselves()
    {
        var own = (new RecorderPreferences { ShowTextWhileRecording = true }).WithTextModel(new("sherpa", "large"), "Large", null);
        Assert.True(own.ShowsTextWhileRecording(null, null));
        Assert.False(own.ShowsTextWhileRecording(null, "cloud"));
        var allowed = own with { DictationService = "cloud" };
        Assert.True(allowed.ShowsTextWhileRecording(null, "cloud"));
        Assert.True(allowed.AllowsDictationService("cloud"));
        Assert.False(allowed.AllowsDictationService("other"));
        // It says nothing about the finished text, and no text comes meanwhile while that is not settled.
        Assert.Equal(RecordingTextPlan.Ask, allowed.PlanFor("cloud"));
        Assert.False(allowed.ShowsTextWhileRecording("cloud", "cloud"));
        // A no is a no to everything.
        Assert.False(allowed.WithAnswer("cloud", false).AllowsDictationService("cloud"));
        Assert.False((allowed with { TranscribeAfterStopping = false }).ShowsTextWhileRecording(null, null));
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("null")]
    [InlineData("{\"MicrophoneEnabled\":\"yes\"}")]
    [InlineData("{\"OutputDeviceId\":\"bad\\nendpoint\"}")]
    public void InvalidFileUsesDefaultsAndPreservesOriginalBytes(string contents)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(SettingsPath, contents);
        var before = File.ReadAllBytes(SettingsPath);
        var store = new RecorderPreferencesStore(SettingsPath);
        Assert.Equal(new RecorderPreferences(), store.Current);
        Assert.NotNull(store.Error);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));
    }

    [Fact]
    public void FailedAtomicWriteRetainsCurrentReferenceAndCleansTemporaryFile()
    {
        var store = new RecorderPreferencesStore(SettingsPath);
        Assert.Null(store.Save(new() { SystemAudioEnabled = true }));
        var snapshot = store.Current;
        File.Delete(SettingsPath);
        Directory.CreateDirectory(SettingsPath);
        Assert.NotNull(store.Save(new() { MicrophoneEnabled = false }));
        Assert.Same(snapshot, store.Current);
        Assert.True(Directory.Exists(SettingsPath));
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void InvalidSelectionPreservesSavedBytesAndDefaultOutputNormalizesToNull()
    {
        var store = new RecorderPreferencesStore(SettingsPath);
        Assert.Null(store.Save(new() { OutputDeviceId = "" }));
        Assert.Null(store.Current.OutputDeviceId);
        var before = File.ReadAllBytes(SettingsPath);
        Assert.NotNull(store.Save(new() { OutputDeviceId = "invalid\nendpoint" }));
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));
        Assert.Null(store.Current.OutputDeviceId);
        Assert.Null(store.Save(new() { MicrophoneEnabled = false, SystemAudioEnabled = false }));
        Assert.False(new RecorderPreferencesStore(SettingsPath).Current.MicrophoneEnabled);
    }

    [Fact]
    public void ObserverFailureDoesNotTurnSuccessfulPersistenceIntoFailure()
    {
        var store = new RecorderPreferencesStore(SettingsPath);
        var notified = false;
        store.Changed += () => throw new InvalidOperationException("observer failed");
        store.Changed += () => notified = true;
        Assert.Null(store.Save(new() { SystemAudioEnabled = true }));
        Assert.True(notified);
        Assert.True(new RecorderPreferencesStore(SettingsPath).Current.SystemAudioEnabled);
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
