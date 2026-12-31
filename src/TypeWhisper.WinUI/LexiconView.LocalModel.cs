using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Suggestions need a language model on this PC. Whoever has none gets the plugin right here, and then chooses a model.
public sealed partial class LexiconView
{
    /// <summary>Raised to show the settings of a plugin.</summary>
    internal event Action<string>? PluginRequested;

    // Returns whether a model is ready now. Otherwise the settings of the plugin are open, or the user stopped.
    private async Task<bool> SetUpLocalModelAsync()
    {
        var session = _trainingSession!;
        var setup = session.LocalLlmSetup;
        setup.Dismiss();
        var name = PluginTexts.Name(LocalDictationSession.LocalLlmPluginId, "Local LLM");
        var words = Text("", 14); words.TextWrapping = TextWrapping.Wrap;
        var progress = new ProgressBar { Maximum = 1, Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(progress, Loc.T("Downloading model…"));
        var status = Text("", 12, true);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var (done, closed) = (false, false);
        var dialog = _aliasDialog = new ContentDialog
        {
            Title = Loc.T("Suggest misheard variants"), CloseButtonText = Loc.T("Cancel"), DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, MinWidth = 360, MaxWidth = 500, Children = { words, progress, status } }
        };
        dialog.Resources["ContentDialogBackground"] = Brush("InkBrush");
        dialog.Resources["ContentDialogTopOverlay"] = Brush("InkBrush");
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            if (setup.Need == FeaturePluginNeed.Nothing) { done = true; return; }
            args.Cancel = true;
            if (!setup.State.IsRunning) _ = RunAsync();
        };
        // Leaving stops the download. What is there stays for the next time.
        dialog.Closed += (_, _) => { closed = true; if (setup.State.IsRunning) setup.Cancel(); };
        setup.Changed += Queue;
        Show();
        try { await Dialogs.ShowAsync(this, dialog); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("lexicon.local-model.failed", ex); }
        finally { closed = true; setup.Changed -= Queue; _aliasDialog = null; }
        if (!done || _closing) return false;
        if (LocalModels().Length > 0) return true;
        PluginRequested?.Invoke(LocalDictationSession.LocalLlmPluginId);
        return false;

        void Queue() => DispatcherQueue.Enqueue(() => { if (!closed && !_closing) Show(); });

        async Task RunAsync()
        {
            if (!await setup.RunAsync() || closed || _closing) return;
            // The dialog has nothing more to say, so it leads on by itself.
            done = true;
            dialog.Hide();
        }

        void Show()
        {
            var (state, need, refusal) = (setup.State, setup.Need, session.LocalLlmSetupRefusal);
            words.Text = refusal ?? need switch
            {
                FeaturePluginNeed.Plugin => Loc.T("The suggestions come from a language model on this PC. Get the plugin “{0}” for it, then choose a model.", name),
                FeaturePluginNeed.TurnedOn => Loc.T("The suggestions come from a language model on this PC. The plugin “{0}” is installed and turned off.", name),
                _ => Loc.T("The suggestions come from a language model on this PC. Choose and download one for the plugin “{0}”.", name)
            };
            dialog.PrimaryButtonText = refusal is not null ? "" : state.Stage == FeaturePluginStage.Failed ? Loc.T("Try again") : need switch
            {
                FeaturePluginNeed.Plugin => Loc.T("Get the plugin"), FeaturePluginNeed.TurnedOn => Loc.T("Turn on the plugin"), _ => Loc.T("Choose a model")
            };
            dialog.IsPrimaryButtonEnabled = !state.IsRunning;
            progress.Visibility = state.IsRunning ? Visibility.Visible : Visibility.Collapsed;
            progress.IsIndeterminate = state.Progress is null or 0;
            progress.Value = state.Progress ?? 0;
            var percent = (int)((state.Progress ?? 0) * 100);
            status.Text = state.Stage switch
            {
                FeaturePluginStage.Installing => percent == 0 ? Loc.T("Getting the plugin…") : Loc.T("Getting the plugin, {0}%", percent),
                FeaturePluginStage.TurningOn => Loc.T("Turning on the plugin…"),
                FeaturePluginStage.Failed => state.Error ?? "",
                _ => ""
            };
            AutomationProperties.SetName(progress, status.Text);
        }
    }
}
