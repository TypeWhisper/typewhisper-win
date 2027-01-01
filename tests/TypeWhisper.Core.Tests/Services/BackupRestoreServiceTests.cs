using System.Text.Json.Nodes;
using Moq;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Models.Backup;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

[Collection(TypeWhisperEnvironmentCollection.Name)]
public sealed class BackupRestoreServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"typewhisper-backup-tests-{Guid.NewGuid():N}");

    // A date from the backup could be older than a deletion in the sync folder, which would remove the entry again.
    [Fact]
    public async Task RestoredDictionaryEntriesAndSnippetsGetTheCurrentDate()
    {
        var old = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var source = CreateProfile("source-dates");
        source.Dictionary.AddEntry(new DictionaryEntry { Id = "word", EntryType = DictionaryEntryType.Term, Original = "word", CreatedAt = old, UpdatedAt = old });
        source.Snippets.AddSnippet(new Snippet { Id = "snippet", Trigger = "trigger", Replacement = "text", CreatedAt = old, UpdatedAt = old });
        var json = await source.Backup.ExportAsync();
        var destination = CreateProfile("destination-dates"); var before = DateTime.UtcNow;

        Assert.True((await destination.Backup.ImportAsync(json)).Success);

        Assert.InRange(Assert.Single(destination.Dictionary.Entries).UpdatedAt, before, DateTime.UtcNow);
        Assert.InRange(Assert.Single(destination.Snippets.Snippets).UpdatedAt, before, DateTime.UtcNow);
    }

    [Fact]
    public async Task BackupRejectsRegexPatternsWithLiteralLineBreaksBeforeChangingCatalogs()
    {
        var source = CreateProfile("multiline-source");
        source.Dictionary.AddEntry(new DictionaryEntry { Id = "regex", EntryType = DictionaryEntryType.Correction,
            Original = "word", Replacement = "#", IsRegex = true });
        var json = JsonNode.Parse(await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Dictionary }))!;
        var destination = CreateProfile("multiline-target");
        destination.Dictionary.AddEntry(new DictionaryEntry { Id = "existing", EntryType = DictionaryEntryType.Term, Original = "existing" });
        foreach (var pattern in new[] { "\nword", "word\r", "wo\nrd", "\r\n" })
        {
            json["data"]!["dictionary"]!["entries"]![0]!["original"] = pattern;
            Assert.False(destination.Backup.PreviewImport(json.ToJsonString()).IsValid);
            Assert.False((await destination.Backup.ImportAsync(json.ToJsonString())).Success);
            Assert.Equal("existing", Assert.Single(destination.Dictionary.Entries).Original);
        }
        json["data"]!["dictionary"]!["entries"]![0]!["original"] = @"\n";
        Assert.True(destination.Backup.PreviewImport(json.ToJsonString()).IsValid);
        Assert.True((await destination.Backup.ImportAsync(json.ToJsonString())).Success);
        Assert.Contains(destination.Dictionary.Entries, entry => entry.IsRegex && entry.Original == @"\n");
    }

    [Fact]
    public async Task BackupAcceptsOnlyTargetAppNamesThatDictationCanUse()
    {
        var source = CreateProfile("target-app-source");
        source.Workflows.AddWorkflow(new Workflow
        {
            Id = "chat", Name = "Chat", Template = WorkflowTemplate.Dictation, Trigger = WorkflowTrigger.App("bg3"),
            Output = new WorkflowOutput { TargetAppProcessName = "discord" }
        });
        var json = JsonNode.Parse(await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Workflows }))!;
        var output = json["data"]!["workflows"]![0]!.AsObject()
            .First(property => property.Key.Equals("output", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();
        var key = output.First(property => property.Key.Equals(nameof(WorkflowOutput.TargetAppProcessName), StringComparison.OrdinalIgnoreCase)).Key;
        var destination = CreateProfile("target-app-target");
        foreach (var invalid in new[] { "discord.exe", @"C:\Apps\discord", "discord, slack", new string('a', WorkflowTargetAppName.MaxLength + 1) })
        {
            output[key] = invalid;
            Assert.False(destination.Backup.PreviewImport(json.ToJsonString()).IsValid, invalid);
        }
        output[key] = "discord";
        var imported = await destination.Backup.ImportAsync(json.ToJsonString());
        Assert.True(imported.Success, imported.Error);
        Assert.Equal("discord", Assert.Single(destination.Workflows.Workflows).Output.TargetAppProcessName);
    }

    [Fact]
    public async Task RegexPatternCaseSurvivesBackupMerge()
    {
        var source = CreateProfile("regex-source");
        foreach (var pattern in new[] { @"\d", @"\D", " word ", " " })
            source.Dictionary.AddEntry(new DictionaryEntry {
                Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Correction,
                Original = pattern, Replacement = "#", IsRegex = true
            });
        var json = await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Dictionary });
        var destination = CreateProfile("regex-destination");
        Assert.True((await destination.Backup.ImportAsync(json)).Success);
        Assert.Equal(4, destination.Dictionary.Entries.Count);
        Assert.Contains(destination.Dictionary.Entries, entry => entry.Original == " word ");
        Assert.Contains(destination.Dictionary.Entries, entry => entry.Original == " ");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackupRegexCaseSensitivityIsAConflictNotANewIdentity(bool localCaseSensitive)
    {
        var source = CreateProfile("case-source");
        source.Dictionary.AddEntry(new DictionaryEntry { Id = "incoming", EntryType = DictionaryEntryType.Correction,
            Original = "teh", Replacement = "the", IsRegex = true, CaseSensitive = !localCaseSensitive });
        var json = await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Dictionary });
        var destination = CreateProfile("case-target");
        destination.Dictionary.AddEntry(new DictionaryEntry { Id = "local", EntryType = DictionaryEntryType.Correction,
            Original = "teh", Replacement = "the", IsRegex = true, CaseSensitive = localCaseSensitive });
        var result = await destination.Backup.ImportAsync(json);
        Assert.True(result.Success);
        Assert.Equal(0, result.Categories[BackupCategory.Dictionary].Imported);
        Assert.Equal(1, result.Categories[BackupCategory.Dictionary].Conflicts);
        var retained = Assert.Single(destination.Dictionary.Entries);
        Assert.Equal("local", retained.Id);
        Assert.Equal(localCaseSensitive, retained.CaseSensitive);
    }

    [Fact]
    public async Task RegexFlagDoesNotAllowWhitespaceOnlyBackupTerms()
    {
        var source = CreateProfile("invalid-regex-term");
        source.Dictionary.AddEntry(new DictionaryEntry
        { Id = "term", EntryType = DictionaryEntryType.Term, Original = "healthy" });
        var json = JsonNode.Parse(await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Dictionary }))!;
        var entry = json["data"]!["dictionary"]!["entries"]![0]!;
        entry["original"] = " ";
        entry["isRegex"] = true;
        var destination = CreateProfile("invalid-regex-term-target");
        destination.Dictionary.AddEntry(new DictionaryEntry
        { Id = "existing", EntryType = DictionaryEntryType.Term, Original = "existing" });
        Assert.False(destination.Backup.PreviewImport(json.ToJsonString()).IsValid);
        Assert.False((await destination.Backup.ImportAsync(json.ToJsonString())).Success);
        Assert.Equal("existing", Assert.Single(destination.Dictionary.Entries).Original);
    }

    [Theory]
    [InlineData(" word ")]
    [InlineData(" [ ")]
    public async Task BackupTermsIgnoreRegexModeAndTrimWhitespace(string original)
    {
        var source = CreateProfile("regex-flag-term-source");
        source.Dictionary.AddEntry(new DictionaryEntry { Id = "term", EntryType = DictionaryEntryType.Term, Original = "healthy" });
        var json = JsonNode.Parse(await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Dictionary }))!;
        var entry = json["data"]!["dictionary"]!["entries"]![0]!;
        entry["original"] = original;
        entry["isRegex"] = true;
        var destination = CreateProfile("regex-flag-term-target");
        Assert.True((await destination.Backup.ImportAsync(json.ToJsonString())).Success);
        var restored = Assert.Single(destination.Dictionary.Entries);
        Assert.Equal(original.Trim(), restored.Original);
        Assert.False(restored.IsRegex);
        entry["isRegex"] = false;
        Assert.True((await destination.Backup.ImportAsync(json.ToJsonString())).Success);
        Assert.Single(destination.Dictionary.Entries);
    }

    [Fact]
    public async Task Export_UsesAllowlistAndNeverIncludesSecretsPathsOrAudio()
    {
        var services = CreateProfile("source");
        services.Settings.Save(services.Settings.Current with
        {
            GroqApiKey = "secret-groq-value",
            OpenAiApiKey = "secret-openai-value",
            SelectedModelId = "private-model-id",
            LocalModelStoragePath = @"X:\private-models",
            WatchFolderPath = @"X:\private-watch",
            WatchFolderOutputPath = @"X:\private-output",
            CloudFolderSyncFolderPath = @"X:\private-cloud",
            RecorderSystemAudioDeviceId = "private-device",
            ApiServerEnabled = true,
            ApiServerPort = 12345,
            PluginEnabledState = new Dictionary<string, bool> { ["secret-plugin-state"] = true },
            HasCompletedOnboarding = true,
            Language = "de",
            LanguageHints = ["de"],
            AutoPaste = false
        });
        services.History.AddRecord(new TranscriptionRecord
        {
            Id = "history-1",
            Timestamp = DateTime.UtcNow,
            RawText = "portable raw text",
            FinalText = "portable final text",
            AudioFileName = "private-audio.wav",
            RecoveryAudioFileName = "private-recovery.wav"
        });

        var json = await services.Backup.ExportAsync();

        Assert.Contains("portable final text", json);
        Assert.Contains("\"language\": \"de\"", json);
        Assert.DoesNotContain("secret-groq-value", json);
        Assert.DoesNotContain("secret-openai-value", json);
        Assert.DoesNotContain("private-model-id", json);
        Assert.DoesNotContain("private-models", json);
        Assert.DoesNotContain("private-watch", json);
        Assert.DoesNotContain("private-output", json);
        Assert.DoesNotContain("private-cloud", json);
        Assert.DoesNotContain("private-device", json);
        Assert.DoesNotContain("private-audio.wav", json);
        Assert.DoesNotContain("private-recovery.wav", json);
        Assert.DoesNotContain("apiServer", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hasCompletedOnboarding", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pluginEnabledState", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RoundTrip_MergesEveryLocalCategoryAndIsIdempotent()
    {
        var source = CreateProfile("source-roundtrip");
        var now = DateTime.UtcNow;
        source.Settings.Save(source.Settings.Current with
        {
            MainDictationHotkeys = ["Ctrl+Alt+F8"],
            ToggleHotkey = "Ctrl+Alt+F8",
            PushToTalkHotkey = "Ctrl+Alt+F8",
            EnabledPackIds = ["medical"],
            Language = "de",
            LanguageHints = ["de", "en"],
            AutoPaste = false,
            LockPasteToFocusedField = true,
            UpdateChannel = "daily"
        });
        source.Workflows.AddWorkflow(new Workflow
        {
            Id = "source-workflow",
            Name = "Portable cleanup",
            Template = WorkflowTemplate.CleanedText,
            Trigger = WorkflowTrigger.Manual(),
            Behavior = new WorkflowBehavior { FineTuning = "Keep product names." },
            Output = new WorkflowOutput().WithAutoEnterMode(WorkflowAutoEnterMode.DuringDictation)
        });
        source.Dictionary.AddEntry(new DictionaryEntry
        {
            Id = "manual-entry",
            EntryType = DictionaryEntryType.Correction,
            Original = "Type whisper",
            Replacement = "TypeWhisper",
            CreatedAt = now,
            UpdatedAt = now
        });
        source.Dictionary.AddEntry(new DictionaryEntry
        {
            Id = "pack:medical:excluded term",
            EntryType = DictionaryEntryType.Term,
            Original = "excluded term",
            CreatedAt = now,
            UpdatedAt = now
        });
        source.Snippets.AddSnippet(new Snippet
        {
            Id = "source-snippet",
            Trigger = "my address",
            Replacement = "Example Street 1",
            Tags = "personal"
        });
        source.History.AddRecord(new TranscriptionRecord
        {
            Id = "source-history",
            Timestamp = now,
            RawText = "raw round trip",
            FinalText = "final round trip",
            WorkflowId = "source-workflow",
            AudioFileName = "must-not-return.wav",
            RecoveryAudioFileName = "must-not-return-recovery.wav",
            DurationSeconds = 1.5,
            Language = "de"
        });

        var json = await source.Backup.ExportAsync();
        var destination = CreateProfile("destination-roundtrip");
        destination.Settings.Save(destination.Settings.Current with
        {
            MainDictationHotkeys = [],
            ToggleHotkey = "",
            PushToTalkHotkey = ""
        });

        var preview = destination.Backup.PreviewImport(json);
        var first = await destination.Backup.ImportAsync(json);
        var second = await destination.Backup.ImportAsync(json);

        Assert.True(preview.IsValid, preview.Error);
        Assert.Equal(1, preview.Counts[BackupCategory.Workflows]);
        Assert.True(first.Success, first.Error);
        Assert.Single(destination.Workflows.Workflows);
        Assert.Single(destination.Dictionary.Entries, entry =>
            !entry.Id.StartsWith("pack:", StringComparison.Ordinal));
        Assert.Single(destination.Snippets.Snippets);
        Assert.Single(destination.History.Records);
        Assert.Equal("Portable cleanup", destination.Workflows.Workflows[0].Name);
        Assert.Equal(WorkflowAutoEnterMode.DuringDictation, destination.Workflows.Workflows[0].Output.AutoEnterMode);
        Assert.Equal("TypeWhisper", destination.Dictionary.Entries.Single(entry =>
            !entry.Id.StartsWith("pack:", StringComparison.Ordinal)).Replacement);
        Assert.Equal("Example Street 1", destination.Snippets.Snippets[0].Replacement);
        Assert.Null(destination.History.Records[0].AudioFileName);
        Assert.Null(destination.History.Records[0].RecoveryAudioFileName);
        Assert.Equal(destination.Workflows.Workflows[0].Id, destination.History.Records[0].WorkflowId);
        Assert.Equal(["medical"], destination.Settings.Current.EnabledPackIds);
        Assert.Equal(["Ctrl+Alt+F8"], destination.Settings.Current.GetMainDictationHotkeys());
        Assert.Equal("de", destination.Settings.Current.Language);
        Assert.False(destination.Settings.Current.AutoPaste);
        Assert.True(destination.Settings.Current.LockPasteToFocusedField);
        Assert.True(second.Success, second.Error);
        Assert.Equal(0, second.Categories[BackupCategory.Workflows].Imported);
        Assert.Equal(0, second.Categories[BackupCategory.Dictionary].Imported);
        Assert.Equal(0, second.Categories[BackupCategory.Snippets].Imported);
        Assert.Equal(0, second.Categories[BackupCategory.History].Imported);
        Assert.Equal(0, second.Categories[BackupCategory.Preferences].Imported);
        Assert.Equal(1, second.Categories[BackupCategory.Preferences].Skipped);
        Assert.Single(destination.Workflows.Workflows);
        Assert.Single(destination.Dictionary.Entries, entry =>
            !entry.Id.StartsWith("pack:", StringComparison.Ordinal));
        Assert.Single(destination.Snippets.Snippets);
        Assert.Single(destination.History.Records);
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(0, 0)]
    [InlineData(null, 10)]
    [InlineData(7, 10)]
    public async Task Import_ReadsTheNumberThresholdAndFallsBackToTen(int? stored, int expected)
    {
        var source = CreateProfile("source-number-threshold");
        var json = JsonNode.Parse(await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Preferences }))!;
        var preferences = PreferencesWithNumberThreshold(json)!;
        if (stored is null) preferences.Remove("transcriptionNumberNormalizationMinimumValue");
        else preferences["transcriptionNumberNormalizationMinimumValue"] = stored;
        var destination = CreateProfile("destination-number-threshold");
        destination.Settings.Save(destination.Settings.Current with { TranscriptionNumberNormalizationMinimumValue = 100 });

        var result = await destination.Backup.ImportAsync(json.ToJsonString());

        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, destination.Settings.Current.TranscriptionNumberNormalizationMinimumValue);
    }

    private static JsonObject? PreferencesWithNumberThreshold(JsonNode? node) => node switch
    {
        JsonObject item when item.ContainsKey("transcriptionNumberNormalizationMinimumValue") => item,
        JsonObject item => item.Select(property => PreferencesWithNumberThreshold(property.Value)).FirstOrDefault(found => found is not null),
        _ => null
    };

    [Fact]
    public async Task Import_PreservesMachineLocalDestinationSettings()
    {
        var source = CreateProfile("source-machine-local");
        source.Settings.Save(source.Settings.Current with
        {
            Language = "de",
            GroqApiKey = "source-secret",
            SelectedMicrophoneDevice = 42,
            LocalModelStoragePath = @"X:\source-models"
        });
        var json = await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.Preferences });
        var destination = CreateProfile("destination-machine-local");
        destination.Settings.Save(destination.Settings.Current with
        {
            GroqApiKey = "destination-secret",
            SelectedMicrophoneDevice = 7,
            LocalModelStoragePath = @"D:\destination-models",
            WatchFolderPath = @"D:\destination-watch"
        });

        var result = await destination.Backup.ImportAsync(json);

        Assert.True(result.Success, result.Error);
        Assert.Equal("de", destination.Settings.Current.Language);
        Assert.Equal("destination-secret", destination.Settings.Current.GroqApiKey);
        Assert.Equal(7, destination.Settings.Current.SelectedMicrophoneDevice);
        Assert.Equal(@"D:\destination-models", destination.Settings.Current.LocalModelStoragePath);
        Assert.Equal(@"D:\destination-watch", destination.Settings.Current.WatchFolderPath);
    }

    [Fact]
    public async Task Preview_RejectsUnknownSchemaBeforeImport()
    {
        var profile = CreateProfile("invalid-schema");
        var json = await profile.Backup.ExportAsync();
        var root = JsonNode.Parse(json)!.AsObject();
        root["schemaVersion"] = 999;

        var preview = profile.Backup.PreviewImport(root.ToJsonString());
        var result = await profile.Backup.ImportAsync(root.ToJsonString());

        Assert.False(preview.IsValid);
        Assert.Contains("newer", preview.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Import_RespectsDestinationHistoryRetention()
    {
        var source = CreateProfile("source-retention");
        source.History.AddRecord(new TranscriptionRecord
        {
            Id = "old",
            Timestamp = DateTime.UtcNow.AddDays(-3),
            RawText = "old",
            FinalText = "old"
        });
        source.History.AddRecord(new TranscriptionRecord
        {
            Id = "recent",
            Timestamp = DateTime.UtcNow,
            RawText = "recent",
            FinalText = "recent"
        });
        var json = await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.History });
        var destination = CreateProfile("destination-retention");
        destination.Settings.Save(destination.Settings.Current with
        {
            HistoryRetentionMode = HistoryRetentionMode.Duration,
            HistoryRetentionMinutes = 24 * 60
        });

        var result = await destination.Backup.ImportAsync(json);

        Assert.True(result.Success, result.Error);
        Assert.Single(destination.History.Records);
        Assert.Equal("recent", destination.History.Records[0].FinalText);
        Assert.Equal(1, result.Categories[BackupCategory.History].Imported);
        Assert.Equal(1, result.Categories[BackupCategory.History].Skipped);
    }

    [Fact]
    public async Task Import_RecordsOnlyNewSuccessfulHistoryInUsageStatistics()
    {
        var source = CreateProfile("source-statistics");
        source.History.AddRecord(new TranscriptionRecord
        {
            Id = "succeeded",
            Timestamp = DateTime.UtcNow,
            RawText = "one two three",
            FinalText = "one two three",
            DurationSeconds = 2,
            Status = TranscriptionRecordStatus.Succeeded
        });
        source.History.AddRecord(new TranscriptionRecord
        {
            Id = "failed",
            Timestamp = DateTime.UtcNow.AddSeconds(-1),
            RawText = "not counted",
            FinalText = "not counted",
            DurationSeconds = 1,
            Status = TranscriptionRecordStatus.WorkflowPostProcessingFailed
        });
        var json = await source.Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.History });

        var destination = CreateProfile("destination-statistics");
        var statistics = new UsageStatisticsService(Path.Combine(_directory, "destination-statistics", "usage.json"));
        var backup = new BackupRestoreService(
            destination.Settings,
            destination.Workflows,
            destination.Dictionary,
            destination.Snippets,
            destination.History,
            usageStatisticsService: statistics);

        var first = await backup.ImportAsync(json);
        var second = await backup.ImportAsync(json);

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.Single(statistics.Days);
        Assert.Equal(1, statistics.Days[0].TranscriptionCount);
        Assert.Equal(3, statistics.Days[0].TotalWords);
    }

    [Fact]
    public async Task NullContainingJson_IsRejectedWithoutThrowing()
    {
        var source = CreateProfile("source-null-json");
        source.Workflows.AddWorkflow(new Workflow
        {
            Id = "workflow",
            Name = "Workflow",
            Template = WorkflowTemplate.Custom,
            Trigger = WorkflowTrigger.Manual()
        });
        source.Snippets.AddSnippet(new Snippet { Id = "snippet", Trigger = "trigger", Replacement = "replacement" });
        source.History.AddRecord(new TranscriptionRecord
        {
            Id = "history",
            Timestamp = DateTime.UtcNow,
            RawText = "raw",
            FinalText = "final"
        });
        var json = await source.Backup.ExportAsync();
        var baseline = JsonNode.Parse(json)!.AsObject();
        var variants = new List<JsonObject>();

        var nullWorkflows = baseline.DeepClone().AsObject();
        nullWorkflows["data"]!["workflows"] = null;
        variants.Add(nullWorkflows);
        var nullDictionary = baseline.DeepClone().AsObject();
        nullDictionary["data"]!["dictionary"] = null;
        variants.Add(nullDictionary);
        var nullTrigger = baseline.DeepClone().AsObject();
        nullTrigger["data"]!["workflows"]![0]!["trigger"] = null;
        variants.Add(nullTrigger);
        var nullReplacement = baseline.DeepClone().AsObject();
        nullReplacement["data"]!["snippets"]![0]!["replacement"] = null;
        variants.Add(nullReplacement);
        var nullHistoryText = baseline.DeepClone().AsObject();
        nullHistoryText["data"]!["history"]![0]!["rawText"] = null;
        variants.Add(nullHistoryText);
        var nullHotkeyBindings = baseline.DeepClone().AsObject();
        nullHotkeyBindings["data"]!["hotkeys"]!["bindings"] = null;
        variants.Add(nullHotkeyBindings);

        var destination = CreateProfile("destination-null-json");
        foreach (var variant in variants)
        {
            var malformed = variant.ToJsonString();
            var preview = destination.Backup.PreviewImport(malformed);
            var result = await destination.Backup.ImportAsync(malformed);
            Assert.False(preview.IsValid);
            Assert.False(result.Success);
            Assert.NotNull(preview.Error);
            Assert.NotNull(result.Error);
        }
    }

    [Fact]
    public async Task Import_RollsBackEarlierCategoriesWhenALaterLocalWriteFails()
    {
        var source = CreateProfile("source-rollback");
        source.Workflows.AddWorkflow(new Workflow
        {
            Id = "workflow",
            Name = "Rollback workflow",
            Template = WorkflowTemplate.Summary,
            Trigger = WorkflowTrigger.Manual()
        });
        source.History.AddRecord(new TranscriptionRecord
        {
            Id = "history",
            Timestamp = DateTime.UtcNow,
            RawText = "rollback history",
            FinalText = "rollback history"
        });
        var json = await source.Backup.ExportAsync();
        var destination = CreateProfile("destination-rollback");
        var failingHistory = new Mock<IHistoryService>();
        failingHistory.SetupGet(service => service.Records).Returns([]);
        failingHistory.Setup(service => service.EnsureLoadedAsync()).Returns(Task.CompletedTask);
        failingHistory.Setup(service => service.TryReplaceAll(It.IsAny<IReadOnlyList<TranscriptionRecord>>()))
            .Returns(false);
        var backup = new BackupRestoreService(
            destination.Settings,
            destination.Workflows,
            destination.Dictionary,
            destination.Snippets,
            failingHistory.Object);

        var result = await backup.ImportAsync(json);

        Assert.False(result.Success);
        Assert.Empty(destination.Workflows.Workflows);
        Assert.Contains("rollback was incomplete", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(result.Warnings, warning => warning.Contains("history", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Import_MaterializesEnabledBuiltInPackBeforeAnySettingsViewModelExists()
    {
        var source = CreateProfile("source-pack");
        source.Settings.Save(source.Settings.Current with { EnabledPackIds = ["web-dev"] });
        var json = await source.Backup.ExportAsync(
            new BackupExportOptions { Categories = BackupCategory.Dictionary });
        var destination = CreateProfile("destination-pack");

        var result = await destination.Backup.ImportAsync(json);

        Assert.True(result.Success, result.Error);
        Assert.Contains(destination.Dictionary.Entries, entry =>
            entry.Id.StartsWith("pack:web-dev:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Import_AcceptsCaseInsensitiveHotkeyActionNames()
    {
        var source = CreateProfile("source-hotkey-casing");
        source.Settings.Save(source.Settings.Current with { MainDictationHotkeys = ["Ctrl+Alt+F7"] });
        var json = await source.Backup.ExportAsync(
            new BackupExportOptions { Categories = BackupCategory.Hotkeys });
        json = json.Replace("mainDictation", "maindictation", StringComparison.Ordinal);
        var destination = CreateProfile("destination-hotkey-casing");
        destination.Settings.Save(destination.Settings.Current with
        {
            MainDictationHotkeys = [],
            ToggleHotkey = "",
            PushToTalkHotkey = ""
        });

        var result = await destination.Backup.ImportAsync(json);

        Assert.True(result.Success, result.Error);
        Assert.Equal(["Ctrl+Alt+F7"], destination.Settings.Current.GetMainDictationHotkeys());
    }

    [Fact]
    public async Task Import_SerializesConcurrentCollectionWritesWithoutLosingThem()
    {
        var source = CreateProfile("source-concurrent-write");
        source.Workflows.AddWorkflow(new Workflow
        {
            Id = "workflow",
            Name = "Concurrent restore",
            Template = WorkflowTemplate.Summary,
            Trigger = WorkflowTrigger.Manual()
        });
        source.Dictionary.AddEntry(new DictionaryEntry
        {
            Id = "restored-entry",
            EntryType = DictionaryEntryType.Term,
            Original = "restored"
        });
        var json = await source.Backup.ExportAsync();
        var destination = CreateProfile("destination-concurrent-write");
        await destination.History.EnsureLoadedAsync();
        var workflowWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWorkflowWrite = new ManualResetEventSlim();
        var workflows = new Mock<IWorkflowService>();
        workflows.SetupGet(service => service.Workflows).Returns([]);
        workflows.Setup(service => service.TryReplaceAll(It.IsAny<IReadOnlyList<Workflow>>()))
            .Returns(() =>
            {
                workflowWriteStarted.TrySetResult();
                if (!releaseWorkflowWrite.Wait(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The test did not release the workflow write.");
                return true;
            });
        var backup = new BackupRestoreService(
            destination.Settings,
            workflows.Object,
            destination.Dictionary,
            destination.Snippets,
            destination.History);

        // This collection runs without parallel tests, so a queued writer belongs to this test.
        // Inspect the existing gate without adding a test callback to production locking code.
        var coordinator = typeof(BackupRestoreService).Assembly
            .GetType("TypeWhisper.Core.Services.ProfileMutationCoordinator", throwOnError: true)!;
        var mutationGate = Assert.IsType<ReaderWriterLockSlim>(coordinator
            .GetField("Gate", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(null));
        // The import holds the process-wide mutation gate while the dictionary write waits.
        // Dedicated threads keep these blocking operations independent of thread-pool scheduling.
        var import = Task.Factory.StartNew(() => backup.ImportAsync(json), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        Task concurrentWrite = Task.CompletedTask;
        try
        {
            await workflowWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            concurrentWrite = Task.Factory.StartNew(() =>
            {
                destination.Dictionary.AddEntry(new DictionaryEntry
                {
                    Id = "concurrent-entry",
                    EntryType = DictionaryEntryType.Term,
                    Original = "concurrent"
                });
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            using var waitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (mutationGate.WaitingWriteCount == 0 && !concurrentWrite.IsCompleted)
                await Task.Delay(10, waitTimeout.Token);
            Assert.Equal(1, mutationGate.WaitingWriteCount);
            Assert.False(concurrentWrite.IsCompleted);
        }
        finally
        {
            releaseWorkflowWrite.Set();
            await Task.WhenAll(import, concurrentWrite).WaitAsync(TimeSpan.FromSeconds(30));
        }
        var result = await import;

        Assert.True(result.Success, result.Error);
        Assert.Contains(destination.Dictionary.Entries, entry => entry.Original == "restored");
        Assert.Contains(destination.Dictionary.Entries, entry => entry.Original == "concurrent");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("file")]
    [InlineData("future-source-kind")]
    public async Task OptionalAcousticThresholdAndActualSourceKindSurviveRoundTrip(string? sourceKind)
    {
        var source = CreateProfile("metadata-source");
        source.Dictionary.AddEntry(new DictionaryEntry
        { Id = "term", Original = "TypeWhisper", EntryType = DictionaryEntryType.Term, CtcMinSimilarity = 0.67f });
        source.History.AddRecord(new TranscriptionRecord
        { Id = "record", Timestamp = DateTime.UtcNow, RawText = "raw", FinalText = "final", SourceKind = sourceKind });
        var json = await source.Backup.ExportAsync();
        var destination = CreateProfile("metadata-target");
        var imported = await destination.Backup.ImportAsync(json);
        Assert.True(imported.Success, imported.Error);
        Assert.Equal(0.67f, Assert.Single(destination.Dictionary.Entries).CtcMinSimilarity);
        Assert.Equal(sourceKind, Assert.Single(destination.History.Records).SourceKind);
        var repeated = await destination.Backup.ImportAsync(json);
        Assert.True(repeated.Success, repeated.Error);
        Assert.Single(destination.History.Records);
        Assert.Single(destination.Dictionary.Entries);
    }

    [Fact]
    public async Task DifferentAcousticThresholdIsReportedAsConflictWithoutOverwritingLocalChoice()
    {
        var source = CreateProfile("threshold-source");
        source.Dictionary.AddEntry(new DictionaryEntry
        { Id = "term", Original = "TypeWhisper", EntryType = DictionaryEntryType.Term, CtcMinSimilarity = 0.67f });
        var destination = CreateProfile("threshold-target");
        destination.Dictionary.AddEntry(new DictionaryEntry
        { Id = "local", Original = "TypeWhisper", EntryType = DictionaryEntryType.Term, CtcMinSimilarity = 0.8f });
        var result = await destination.Backup.ImportAsync(await source.Backup.ExportAsync());
        Assert.True(result.Success, result.Error);
        Assert.Equal(1, result.Categories[TypeWhisper.Core.Models.Backup.BackupCategory.Dictionary].Conflicts);
        Assert.Equal(0.8f, Assert.Single(destination.Dictionary.Entries).CtcMinSimilarity);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    public async Task InvalidAcousticThresholdFailsBeforeImport(double threshold)
    {
        var source = CreateProfile("invalid-threshold");
        source.Dictionary.AddEntry(new DictionaryEntry
        { Id = "term", Original = "TypeWhisper", EntryType = DictionaryEntryType.Term });
        var json = JsonNode.Parse(await source.Backup.ExportAsync())!;
        json["data"]!["dictionary"]!["entries"]![0]!["ctcMinSimilarity"] = threshold;
        Assert.False(source.Backup.PreviewImport(json.ToJsonString()).IsValid);
        var result = await source.Backup.ImportAsync(json.ToJsonString());
        Assert.False(result.Success);
        Assert.Null(Assert.Single(source.Dictionary.Entries).CtcMinSimilarity);
    }

    [Fact]
    public async Task OversizedMemorySourceFailsBeforeImportWithoutChangingWorkflows()
    {
        var source = CreateProfile("memory-source");
        source.Workflows.AddWorkflow(new Workflow
        {
            Id = "memory-workflow", Name = "Remember context", Template = WorkflowTemplate.CleanedText,
            Trigger = WorkflowTrigger.Manual(),
            Behavior = new WorkflowBehavior { MemoryPluginId = "com.typewhisper.file-memory" }
        });
        var backup = await source.Backup.ExportAsync();
        var destination = CreateProfile("memory-target");
        var validImport = await destination.Backup.ImportAsync(backup);
        Assert.True(validImport.Success, validImport.Error);
        Assert.Equal("com.typewhisper.file-memory", Assert.Single(destination.Workflows.Workflows).Behavior.MemoryPluginId);

        var json = JsonNode.Parse(backup)!;
        json["data"]!["workflows"]![0]!["behavior"]!["memoryPluginId"] = new string('x', 16_385);
        Assert.False(destination.Backup.PreviewImport(json.ToJsonString()).IsValid);
        Assert.False((await destination.Backup.ImportAsync(json.ToJsonString())).Success);
        Assert.Equal("com.typewhisper.file-memory", Assert.Single(destination.Workflows.Workflows).Behavior.MemoryPluginId);
    }

    private Profile CreateProfile(string name)
    {
        var root = Path.Combine(_directory, name);
        Directory.CreateDirectory(root);
        var settings = new SettingsService(Path.Combine(root, "settings.json"));
        var workflows = new WorkflowService(Path.Combine(root, "workflows.json"));
        var dictionary = new DictionaryService(Path.Combine(root, "dictionary.json"));
        var snippets = new SnippetService(Path.Combine(root, "snippets.json"));
        var history = new HistoryService(Path.Combine(root, "history.json"));
        var backup = new BackupRestoreService(settings, workflows, dictionary, snippets, history);
        return new Profile(settings, workflows, dictionary, snippets, history, backup);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }

    private sealed record Profile(
        SettingsService Settings,
        WorkflowService Workflows,
        DictionaryService Dictionary,
        SnippetService Snippets,
        HistoryService History,
        BackupRestoreService Backup);
}
