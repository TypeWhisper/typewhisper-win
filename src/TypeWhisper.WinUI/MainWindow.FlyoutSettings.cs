using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The settings whose value the small window shows. Each change goes the same way as in the large one, with its checks.
public sealed partial class MainWindow
{
    // What Windows and the policy last said about the start with Windows.
    private StartupPolicyOutcome? _flyoutStartup;
    // Asked once for every time the window opens.
    private Task? _flyoutStartupRead;

    private static IReadOnlyList<SettingSearchEntry> FindFlyoutSettings(string query) => SettingsSearchIndex.Find(SettingsWindow.SearchEntries.Select(entry =>
        FlyoutSettings.Words(FlyoutSettings.KindOf(entry.Category, entry.Key)) is { Length: > 0 } words ? entry with { Keywords = entry.Keywords + " " + words } : entry), query);

    private FlyoutSetting? FlyoutSettingOf(SettingSearchEntry entry) => FlyoutSettings.KindOf(entry.Category, entry.Key) switch
    {
        FlyoutSettingKind.Model => new()
        {
            Read = ReadFlyoutModel, Choose = ChooseFlyoutModelAsync, Working = Loc.T("Getting ready…"),
            More = (Loc.T("More models"), () => OpenSettingsPage("Models"))
        },
        FlyoutSettingKind.TextModel => new() { Read = ReadFlyoutTextModel },
        FlyoutSettingKind.DictationView => new() { Read = () => FlyoutSettings.DictationView(_overlayMode), Choose = choice => Task.FromResult(ChooseFlyoutDictationView(choice.Id)) },
        FlyoutSettingKind.Autostart => new() { Read = () => FlyoutSettings.Autostart(_flyoutStartup, StartupPolicy.Store.Error is not null), Load = () => _flyoutStartupRead ??= ReadFlyoutStartupAsync(), Choose = ChooseFlyoutStartupAsync },
        FlyoutSettingKind.Shortcut when SettingsCatalog.ShortcutBindings([]).Any(binding => binding.Key == entry.Key) => FlyoutShortcut(entry.Key),
        _ => null
    };

    private FlyoutSettingView ReadFlyoutModel()
    {
        var (provider, model) = ModelsView.SpeechInUse(_dictation);
        var value = model ?? (_dictation.OverlayState.Phase == DictationPhase.LoadingModel ? Loc.T("Getting ready…") : Loc.T("No model is ready."));
        var view = new FlyoutSettingView(value, FlyoutSettings.Models(_dictation.DictationProviders, option => SpeechModels.LocalityOf(option, SpeechModels.Registered(_dictation, option)),
            (option, item) => SpeechModels.Name(_dictation, option, item.Id, item.Name), provider is not null && _dictation.ActiveModelId is { } active ? (provider.Id, active) : null));
        return LocalDictationSession.TranscriptionSelectionLocked ? view.Locked(_dictation.SelectionLockReason() ?? Loc.T("Managed by your organization")) : view;
    }

    private FlyoutSettingView ReadFlyoutTextModel() => FlyoutSettings.TextModel(TextModels.Writer(_dictation) is { } writer ? TextModels.FullName(writer, null) : null,
        _dictation.LocalLlmLoad is { Loading: true }, TextModels.Issue(_dictation));

    private async Task<string?> ChooseFlyoutModelAsync(FlyoutChoice choice)
    {
        if (!ModelsView.CanChange(_dictation)) return ModelsView.Busy(ModelState.Ready);
        var (provider, model) = FlyoutSettings.ModelOf(choice.Id);
        string? error;
        try { error = await SpeechModels.UseAsync(_dictation, provider, model); }
        catch (OperationCanceledException) { error = ModelTexts.Stopped(ModelState.Loading, choice.Title); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("flyout.model.failed", ex); error = ModelTexts.Reason(ex); }
        return ModelTexts.Note(error, false, ModelState.Loading);
    }

    private string? ChooseFlyoutDictationView(string id)
    {
        if (!Enum.TryParse<OverlayMode>(id, out var mode)) return null;
        if (ApplyOverlayPreferences(OverlayPreferences with { Mode = mode }) is { } error) return error;
        // The view of a running dictation changes with it.
        if (_dictation.IsRecording) { HideDictationDisplay(); UpdateLiveDictation(); }
        return null;
    }

    private async Task ReadFlyoutStartupAsync()
    {
        _flyoutStartup = await ApplyStartupPolicyAsync()
            ?? new(new(false, false, Loc.T("The startup policy state could not be loaded."), Unknown: true), false, null);
        if (!_closing) _flyout?.RefreshSettings();
    }

    private async Task<string?> ChooseFlyoutStartupAsync(FlyoutChoice choice)
    {
        if (await ChangeStartupFromUserAsync(choice.Id == FlyoutSettings.On) is not { } outcome) return Loc.T("Startup could not be changed.");
        _flyoutStartup = outcome;
        _settingsWindow?.RefreshAfterStartup();
        return FlyoutSettings.AutostartNote(outcome);
    }

    private FlyoutSetting FlyoutShortcut(string key)
    {
        var (_, label, standard) = SettingsCatalog.ShortcutBindings([]).First(binding => binding.Key == key);
        return new()
        {
            Read = () => FlyoutSettings.Shortcut(_settingsValues.GetValueOrDefault(key, standard), ShortcutKeys.LayoutCharacter),
            Recorder = () => new ShortcutRecorder(key, label, standard, _settingsValues, () => SettingsCatalog.ShortcutBindings(_settingsValues), value =>
            {
                var error = ChangeGlobalShortcut(key, value);
                QueueNavigationStatus();
                // The field still records at this moment, and the large window waits for that to end.
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { if (!_closing) _settingsWindow?.RefreshAfterStartup(); });
                return error;
            }, compact: true)
        };
    }
}
