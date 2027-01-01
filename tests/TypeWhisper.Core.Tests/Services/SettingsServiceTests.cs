using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Core.Tests.Services;

public class SettingsServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _filePath;

    public SettingsServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tw_settings_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _filePath = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Load_NoFile_ReturnsDefaults()
    {
        var sut = new SettingsService(_filePath);

        Assert.Equal(AppSettings.Default.Language, sut.Current.Language);
        Assert.False(sut.Current.HasCompletedOnboarding);
    }

    [Fact]
    public void UpdatingSettingsPreservesRetiredAndUnknownValuesWithoutActivatingThem()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "de",
          "fileTranscriptionEngineOverride": "old-provider",
          "fileTranscriptionModelOverride": "old-model",
          "internalParakeetTailDiagnosticsEnabled": true,
          "watchFolderPath": "C:\\Legacy",
          "selectedMicrophoneDevice": 7,
          "futureSetting": { "enabled": true, "items": [1, 2] }
        }
        """);
        var settings = new SettingsService(_filePath);
        settings.Save(settings.Current with { Language = "en", LanguageHints = ["en"] });
        using var saved = JsonDocument.Parse(File.ReadAllText(_filePath));
        Assert.Equal("en", saved.RootElement.GetProperty("language").GetString());
        Assert.Equal("old-provider", saved.RootElement.GetProperty("fileTranscriptionEngineOverride").GetString());
        Assert.Equal("old-model", saved.RootElement.GetProperty("fileTranscriptionModelOverride").GetString());
        Assert.True(saved.RootElement.GetProperty("internalParakeetTailDiagnosticsEnabled").GetBoolean());
        Assert.Equal("C:\\Legacy", saved.RootElement.GetProperty("watchFolderPath").GetString());
        Assert.Equal(7, saved.RootElement.GetProperty("selectedMicrophoneDevice").GetInt32());
        Assert.Equal(2, saved.RootElement.GetProperty("futureSetting").GetProperty("items").GetArrayLength());
        Assert.Equal(4, new SettingsService(_filePath).Current.UnmappedSettings!.Count);
    }

    [Fact]
    public void FailedSaveKeepsPreviousInMemorySettingsAndDoesNotPublish()
    {
        var settings = new SettingsService(_filePath);
        settings.Save(settings.Current with { Language = "de" });
        var changes = 0;
        settings.SettingsChanged += _ => changes++;
        // A colliding directory prevents atomic replacement on every supported platform.
        File.Delete(_filePath);
        Directory.CreateDirectory(_filePath);
        var error = Record.Exception(() => settings.Save(settings.Current with { HasCompletedOnboarding = true }));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal("de", settings.Current.Language);
        Assert.False(settings.Current.HasCompletedOnboarding);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Load_LegacySettingsWithoutSpokenFormattingProfiles_UsesEmptyProfiles()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "de",
          "selectedModelId": "plugin:engine:model"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Empty(sut.Current.SpokenFormattingProfiles);
        Assert.True(sut.Current.ShortUtterancePunctuationEnabled);
    }

    [Fact]
    public void SaveAndLoad_RoundTrips()
    {
        var sut = new SettingsService(_filePath);
        var settings = AppSettings.Default with
        {
            Language = "de",
            HasCompletedOnboarding = true,
            VocabularyBoostingEnabled = true,
            LocalModelAcceleration = AppSettings.LocalModelAccelerationAmdRocm,
            LocalModelStoragePath = @"D:\TypeWhisperModels",
            WatchFolderPath = @"C:\Watch",
            WatchFolderOutputPath = @"C:\Output",
            WatchFolderOutputFormat = "srt",
            WatchFolderDeleteSource = true,
            WatchFolderLanguage = "en",
            RecentTranscriptionsHotkey = "Ctrl+Alt+H",
            CopyLastTranscriptionHotkey = "Ctrl+Alt+C",
            WorkflowPaletteHotkey = "Ctrl+Alt+W",
            TranscribeShortQuietClipsAggressively = true,
            TranscriptionNumberNormalizationEnabled = false,
            TranscriptionNumberNormalizationMinimumValue = 100,
            ShortUtterancePunctuationEnabled = false,
            EnglishOutputVariant = EnglishOutputVariant.UnitedStates,
            GermanOutputVariant = GermanOutputVariant.Switzerland,
            LastTranslationTargetLanguage = "fr",
            IndicatorStyle = IndicatorStyle.EdgeDock,
            LiveTranscriptionEnabled = false,
            OnlineAsrBatchLiveTranscriptionEnabled = true,
            LiveTranscriptionFontSize = 15.5,
            PreviewBubbleAutoHideMilliseconds = 3750,
            SelectedIndustryPresetId = "architecture",
            CloudFolderSyncFolderPath = @"C:\Sync\TypeWhisper",
            CloudFolderSyncState = new CloudFolderSyncState
            {
                DeviceId = "win-a",
                KnownLocalItemIds = ["dictionary:term:dHlwZXdoaXNwZXI"],
                ExportedItemVersions = new Dictionary<string, string>
                {
                    ["dictionary:term:dHlwZXdoaXNwZXI"] = "2026-06-03T08:00:00.000Z"
                },
                AppliedOperationIds = ["op-1"],
                LastSyncAt = new DateTime(2026, 6, 3, 8, 30, 0, DateTimeKind.Utc)
            },
            DictationRecoveryRetentionDays = 90,
            DictationRecoveryEngineId = "groq",
            DictationRecoveryModelId = "whisper-large-v3",
            DictationRecoveryLanguage = "ja",
            DictationRecoveryTask = "translate",
            DictationRecoveryAutomaticFallbackEnabled = true,
            WorkflowRequestRecoveryEnabled = false
        };

        sut.Save(settings);

        var sut2 = new SettingsService(_filePath);
        Assert.Equal("de", sut2.Current.Language);
        Assert.True(sut2.Current.HasCompletedOnboarding);
        Assert.True(sut2.Current.VocabularyBoostingEnabled);
        Assert.Equal(AppSettings.LocalModelAccelerationAmdRocm, sut2.Current.LocalModelAcceleration);
        Assert.Equal(@"D:\TypeWhisperModels", sut2.Current.LocalModelStoragePath);
        Assert.Equal(@"C:\Watch", sut2.Current.WatchFolderPath);
        Assert.Equal(@"C:\Output", sut2.Current.WatchFolderOutputPath);
        Assert.Equal("srt", sut2.Current.WatchFolderOutputFormat);
        Assert.True(sut2.Current.WatchFolderDeleteSource);
        Assert.Equal("en", sut2.Current.WatchFolderLanguage);
        Assert.Equal("Ctrl+Alt+H", sut2.Current.RecentTranscriptionsHotkey);
        Assert.Equal("Ctrl+Alt+C", sut2.Current.CopyLastTranscriptionHotkey);
        Assert.Equal("Ctrl+Alt+W", sut2.Current.WorkflowPaletteHotkey);
        Assert.True(sut2.Current.TranscribeShortQuietClipsAggressively);
        Assert.False(sut2.Current.TranscriptionNumberNormalizationEnabled);
        Assert.Equal(100, sut2.Current.TranscriptionNumberNormalizationMinimumValue);
        Assert.False(sut2.Current.ShortUtterancePunctuationEnabled);
        Assert.Equal(EnglishOutputVariant.UnitedStates, sut2.Current.EnglishOutputVariant);
        Assert.Equal(GermanOutputVariant.Switzerland, sut2.Current.GermanOutputVariant);
        Assert.Equal("fr", sut2.Current.LastTranslationTargetLanguage);
        Assert.Equal(IndicatorStyle.EdgeDock, sut2.Current.IndicatorStyle);
        Assert.False(sut2.Current.LiveTranscriptionEnabled);
        Assert.True(sut2.Current.OnlineAsrBatchLiveTranscriptionEnabled);
        Assert.Equal(15.5, sut2.Current.LiveTranscriptionFontSize);
        Assert.Equal(3750, sut2.Current.PreviewBubbleAutoHideMilliseconds);
        Assert.Equal("architecture", sut2.Current.SelectedIndustryPresetId);
        Assert.Equal(@"C:\Sync\TypeWhisper", sut2.Current.CloudFolderSyncFolderPath);
        Assert.NotNull(sut2.Current.CloudFolderSyncState);
        Assert.Equal("win-a", sut2.Current.CloudFolderSyncState.DeviceId);
        Assert.Contains("dictionary:term:dHlwZXdoaXNwZXI", sut2.Current.CloudFolderSyncState.KnownLocalItemIds);
        Assert.Equal("2026-06-03T08:00:00.000Z", sut2.Current.CloudFolderSyncState.ExportedItemVersions["dictionary:term:dHlwZXdoaXNwZXI"]);
        Assert.Contains("op-1", sut2.Current.CloudFolderSyncState.AppliedOperationIds);
        Assert.Equal(new DateTime(2026, 6, 3, 8, 30, 0, DateTimeKind.Utc), sut2.Current.CloudFolderSyncState.LastSyncAt);
        Assert.Equal(90, sut2.Current.DictationRecoveryRetentionDays);
        Assert.Equal("groq", sut2.Current.DictationRecoveryEngineId);
        Assert.Equal("whisper-large-v3", sut2.Current.DictationRecoveryModelId);
        Assert.Equal("ja", sut2.Current.DictationRecoveryLanguage);
        Assert.Equal("translate", sut2.Current.DictationRecoveryTask);
        Assert.True(sut2.Current.DictationRecoveryAutomaticFallbackEnabled);
        Assert.False(sut2.Current.WorkflowRequestRecoveryEnabled);
    }

    [Fact]
    public void Save_InvalidEnglishOutputVariant_UsesDefault()
    {
        var sut = new SettingsService(_filePath);

        sut.Save(AppSettings.Default with
        {
            EnglishOutputVariant = (EnglishOutputVariant)999
        });

        Assert.Equal(EnglishOutputVariant.AsTranscribed, sut.Current.EnglishOutputVariant);
    }

    [Fact]
    public void Save_InvalidGermanOutputVariant_UsesDefault()
    {
        var sut = new SettingsService(_filePath);

        sut.Save(AppSettings.Default with
        {
            GermanOutputVariant = (GermanOutputVariant)999
        });

        Assert.Equal(GermanOutputVariant.AsTranscribed, sut.Current.GermanOutputVariant);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsMultipleAppHotkeys()
    {
        var sut = new SettingsService(_filePath);
        var settings = AppSettings.Default with
        {
            MainDictationHotkeys = ["Ctrl+Alt+D", "Ctrl+Shift+D"],
            ToggleOnlyHotkeys = ["Ctrl+Alt+T"],
            HoldOnlyHotkeys = ["Ctrl+Alt+H"],
            RecentTranscriptionsHotkeys = ["Ctrl+Alt+R"],
            CopyLastTranscriptionHotkeys = ["Ctrl+Alt+C"],
            WorkflowPaletteHotkeys = ["Ctrl+Alt+W", "Ctrl+Shift+W"]
        };

        sut.Save(settings);

        var loaded = new SettingsService(_filePath).Current;
        Assert.Equal(["Ctrl+Alt+D", "Ctrl+Shift+D"], loaded.GetMainDictationHotkeys());
        Assert.Equal(["Ctrl+Alt+T"], loaded.GetToggleOnlyHotkeys());
        Assert.Equal(["Ctrl+Alt+H"], loaded.GetHoldOnlyHotkeys());
        Assert.Equal(["Ctrl+Alt+R"], loaded.GetRecentTranscriptionsHotkeys());
        Assert.Equal(["Ctrl+Alt+C"], loaded.GetCopyLastTranscriptionHotkeys());
        Assert.Equal(["Ctrl+Alt+W", "Ctrl+Shift+W"], loaded.GetWorkflowPaletteHotkeys());
        Assert.Equal("Ctrl+Alt+D", loaded.PushToTalkHotkey);
        Assert.Equal("Ctrl+Alt+D", loaded.ToggleHotkey);
        Assert.Equal("Ctrl+Alt+W", loaded.WorkflowPaletteHotkey);
    }

    [Fact]
    public void Load_LegacySingleHotkeys_ExposesHotkeyLists()
    {
        File.WriteAllText(_filePath, """
        {
          "pushToTalkHotkey": "Ctrl+Alt+D",
          "toggleOnlyHotkey": "Ctrl+Alt+T",
          "workflowPaletteHotkey": "Ctrl+Alt+W"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(["Ctrl+Alt+D"], sut.Current.GetMainDictationHotkeys());
        Assert.Equal(["Ctrl+Alt+T"], sut.Current.GetToggleOnlyHotkeys());
        Assert.Equal(["Ctrl+Alt+W"], sut.Current.GetWorkflowPaletteHotkeys());
    }

    [Fact]
    public void Load_UnknownLocalModelAcceleration_FallsBackToAuto()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en",
          "localModelAcceleration": "directml"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(AppSettings.LocalModelAccelerationAuto, sut.Current.LocalModelAcceleration);
    }

    [Fact]
    public void Load_BlankLocalModelStoragePath_FallsBackToDefaultNull()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en",
          "localModelStoragePath": "   "
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Null(sut.Current.LocalModelStoragePath);
    }

    [Fact]
    public void Load_LegacySettings_UsesEmptyRecentTranscriptionHotkeyDefaults()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal("", sut.Current.RecentTranscriptionsHotkey);
        Assert.Equal("", sut.Current.CopyLastTranscriptionHotkey);
        Assert.Equal("", sut.Current.WorkflowPaletteHotkey);
    }

    [Fact]
    public void Load_LegacySettings_UsesStatusIslandIndicatorDefault()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(IndicatorStyle.StatusIsland, sut.Current.IndicatorStyle);
    }

    [Fact]
    public void Load_LegacySettings_UsesDefaultLiveTranscriptionFontSize()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(AppSettings.Default.LiveTranscriptionFontSize, sut.Current.LiveTranscriptionFontSize);
    }

    [Fact]
    public void Load_LegacySettings_DisablesOnlineAsrBatchLiveTranscriptionByDefault()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.False(sut.Current.OnlineAsrBatchLiveTranscriptionEnabled);
    }

    [Fact]
    public void Load_LegacySettings_DisablesTargetAppCorrectionLearningByDefault()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en"
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.False(sut.Current.TargetAppCorrectionLearningEnabled);
    }

    [Fact]
    public void Load_SettingsWithTargetAppCorrectionLearningEnabled_PreservesOptIn()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en",
          "targetAppCorrectionLearningEnabled": true
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.True(sut.Current.TargetAppCorrectionLearningEnabled);
    }

    [Theory]
    [InlineData(2.0, 10.0)]
    [InlineData(44.0, 18.0)]
    public void Load_OutOfRangeLiveTranscriptionFontSize_ClampsToSupportedRange(double value, double expected)
    {
        File.WriteAllText(_filePath, $$"""
        {
          "language": "en",
          "liveTranscriptionFontSize": {{value.ToString(System.Globalization.CultureInfo.InvariantCulture)}}
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(expected, sut.Current.LiveTranscriptionFontSize);
    }

    [Fact]
    public void Load_UnknownIndicatorStyle_FallsBackToStatusIsland()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en",
          "indicatorStyle": 999
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(IndicatorStyle.StatusIsland, sut.Current.IndicatorStyle);
    }

    [Fact]
    public void Save_CreatesBackupFile()
    {
        var sut = new SettingsService(_filePath);
        var first = AppSettings.Default with { Language = "en" };
        sut.Save(first);

        var second = AppSettings.Default with { Language = "fr" };
        sut.Save(second);

        var bakPath = _filePath + ".bak";
        Assert.True(File.Exists(bakPath));

        var bakJson = File.ReadAllText(bakPath);
        Assert.Contains("en", bakJson);
    }

    [Fact]
    public void Save_DoesNotLeaveTemp()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with { Language = "de" });

        Assert.False(File.Exists(_filePath + ".tmp"));
    }

    [Fact]
    public void Load_CorruptPrimary_FallsBackToBackup()
    {
        // Write valid backup
        var backup = AppSettings.Default with { Language = "de", HasCompletedOnboarding = true };
        var json = JsonSerializer.Serialize(backup, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        File.WriteAllText(_filePath + ".bak", json);

        // Write corrupt primary
        File.WriteAllText(_filePath, "{{not valid json!!");

        var sut = new SettingsService(_filePath);

        Assert.Equal("de", sut.Current.Language);
        Assert.True(sut.Current.HasCompletedOnboarding);
    }

    [Fact]
    public void Load_CorruptPrimaryAndBackup_ReturnsDefaults()
    {
        File.WriteAllText(_filePath, "{{corrupt}}");
        File.WriteAllText(_filePath + ".bak", "{{also corrupt}}");

        var sut = new SettingsService(_filePath);

        Assert.Equal(AppSettings.Default.Language, sut.Current.Language);
    }

    [Fact]
    public void Load_CorruptPrimary_RestoresPrimaryFromBackup()
    {
        var backup = AppSettings.Default with { Language = "de" };
        var json = JsonSerializer.Serialize(backup, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        File.WriteAllText(_filePath + ".bak", json);
        File.WriteAllText(_filePath, "{{corrupt}}");

        _ = new SettingsService(_filePath);

        // Primary should now be restored from backup
        var primaryJson = File.ReadAllText(_filePath);
        Assert.Contains("de", primaryJson);
    }

    [Fact]
    public void Save_FiresSettingsChangedEvent()
    {
        var sut = new SettingsService(_filePath);
        AppSettings? received = null;
        sut.SettingsChanged += s => received = s;

        var settings = AppSettings.Default with { Language = "es" };
        sut.Save(settings);

        Assert.NotNull(received);
        Assert.Equal("es", received!.Language);
    }

    [Fact]
    public void Load_LegacyHistoryRetentionDays_MigratesToMinutes()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en",
          "historyRetentionDays": 7
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.Duration, sut.Current.HistoryRetentionMode);
        Assert.Equal(7 * 24 * 60, sut.Current.HistoryRetentionMinutes);
    }

    [Fact]
    public void Load_LegacyForeverRetention_MigratesToExplicitMode()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "en",
          "historyRetentionDays": 9999
        }
        """);

        var sut = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.Forever, sut.Current.HistoryRetentionMode);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsMinuteBasedRetention()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with
        {
            HistoryRetentionMode = HistoryRetentionMode.Duration,
            HistoryRetentionMinutes = 60
        });

        var loaded = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.Duration, loaded.Current.HistoryRetentionMode);
        Assert.Equal(60, loaded.Current.HistoryRetentionMinutes);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsUntilAppClosesMode()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with
        {
            HistoryRetentionMode = HistoryRetentionMode.UntilAppCloses
        });

        var loaded = new SettingsService(_filePath);

        Assert.Equal(HistoryRetentionMode.UntilAppCloses, loaded.Current.HistoryRetentionMode);
    }

    [Fact]
    public void Load_LegacyLanguage_MigratesToSingleHint()
    {
        File.WriteAllText(_filePath, """
        {
          "language": "de"
        }
        """);

        var loaded = new SettingsService(_filePath).Current;

        Assert.Equal(["de"], loaded.LanguageHints);
        Assert.Equal("de", loaded.Language);
    }

    [Fact]
    public void SaveAndLoad_NormalizesOrderedLanguageHints()
    {
        var sut = new SettingsService(_filePath);
        sut.Save(AppSettings.Default with
        {
            LanguageHints = [" de ", "en", "DE", "", "auto"]
        });

        var loaded = new SettingsService(_filePath).Current;

        Assert.Equal(["de", "en"], loaded.LanguageHints);
        Assert.Equal("de", loaded.Language);
    }

    [Fact]
    public void WorkflowLanguageHints_UseGlobalExactAndAutoModes()
    {
        Assert.Equal(
            ["de", "en"],
            new WorkflowBehavior().GetLanguageHints(["de", "en"]));
        Assert.Equal(
            ["fr"],
            new WorkflowBehavior { InputLanguage = "fr" }.GetLanguageHints(["de", "en"]));
        Assert.Empty(
            new WorkflowBehavior { InputLanguage = "auto" }.GetLanguageHints(["de", "en"]));
    }
}
