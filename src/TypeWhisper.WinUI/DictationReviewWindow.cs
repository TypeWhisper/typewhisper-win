using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.WinUI.Platform;
using global::Windows.Graphics;

namespace TypeWhisper.WinUI;

internal sealed class DictationReviewWindow : Window
{
    private readonly ManualPluginActionController _actionController = new();
    private readonly TextBlock _actionStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _actionPicker = new() { MinWidth = 180, MaxWidth = 300, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly HandCursorButton _runAction = new();
    private Task? _shutdownTask;
    private bool _closing;
    private bool _allowClose;

    /// <param name="chooseModel">Opens the choice of a language model, or null when that is no help.</param>
    /// <param name="insert">Inserts the text where the dictation started, or null when it has no such place.</param>
    internal DictationReviewWindow(DictationOutputResult result, PortablePluginRuntimeRegistry? registry = null, Action? chooseModel = null, Func<Task<LastDictationPasteResult>>? insert = null)
    {
        this.Track();
        NativeWindowAppearance.ApplyAppTitleBar(this);
        // Stay above the paste target only until the user leaves this review, so it never covers that field afterwards.
        // Closing an active review deactivates it once more, when its window no longer takes presenter changes.
        this.WhenActivated((_, e) =>
        {
            if (!_allowClose && e.WindowActivationState == WindowActivationState.Deactivated && AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                presenter.IsAlwaysOnTop = false;
        });
        Title = result.ReviewTitle + " · TypeWhisper";
        NativeWindowAppearance.Resize(this, 680, 520);
        var body = new Grid { Padding = new Thickness(24), RowSpacing = 16,
            Background = (Brush)Application.Current.Resources["InkBrush"] };
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        body.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var heading = new StackPanel { Spacing = 6 };
        heading.Children.Add(new TextBlock { Text = result.ReviewTitle, FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextBrush"] });
        var status = new TextBlock { Text = result.Message,
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["MutedBrush"] };
        heading.Children.Add(status);
        body.Children.Add(heading);
        var transcript = new TextBox { AcceptsReturn = true, IsReadOnly = true, Text = result.Record.FinalText.ReplaceLineEndings("\r"),
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top, Padding = new Thickness(12),
            Foreground = (Brush)Application.Current.Resources["TextBrush"],
            Background = (Brush)Application.Current.Resources["SurfaceBrush"],
            FontFamily = (FontFamily)Application.Current.Resources["InterfaceFont"] };
        AutomationProperties.SetName(transcript, Loc.T("Dictation result"));
        ScrollViewer.SetVerticalScrollBarVisibility(transcript, ScrollBarVisibility.Auto);
        Grid.SetRow(transcript, 1); body.Children.Add(transcript);
        // The buttons wrap when translated labels do not fit beside each other.
        var actions = new ShortcutWrapPanel { Spacing = 12, AlignRight = true };
        var copy = new HandCursorButton { Content = Loc.T("Copy text"), Style = (Style)Application.Current.Resources["PrimaryButtonStyle"] };
        var copyStatus = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["TextBrush"] };
        AutomationProperties.SetLiveSetting(copyStatus, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        copy.Click += (_, _) => copyStatus.Text = ClipboardText.TrySet(result.Record.FinalText)
            ? Loc.T("Copied. Switch to the field you want to use and paste the text.")
            : Loc.T("Clipboard unavailable. Your text is still here; try copying again.");
        // The session already left a blocked paste on the clipboard; only confirm a copy that succeeded.
        if (result.CopiedToClipboard)
            copyStatus.Text = Loc.T("The text is on the clipboard. Switch to the field you want to use and paste it.");
        var close = new HandCursorButton { Content = Loc.T("Close"), Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        close.Click += async (_, _) =>
        {
            try { await ShutdownAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { _actionStatus.Text = Loc.T("This review could not finish closing. Wait for the action to finish and try closing TypeWhisper again."); }
        };
        actions.Children.Add(close);
        if (chooseModel is not null)
            actions.Children.Add(Look.Button(Loc.T("Choose model"), "SecondaryButtonStyle", () => { if (!_closing) chooseModel(); }));
        if (insert is not null)
        {
            var insertText = new HandCursorButton { Content = Loc.T("Insert what I said"), Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
            insertText.Click += async (_, _) =>
            {
                if (_closing) return;
                insertText.IsEnabled = false;
                copyStatus.Text = "";
                LastDictationPasteResult pasted;
                try { pasted = await insert(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("review.insert.failed", ex); pasted = LastDictationPasteResult.NotPasted; }
                if (_closing) return;
                if (pasted == LastDictationPasteResult.Pasted) { close.Focus(FocusState.Programmatic); await ShutdownAsync(); return; }
                insertText.IsEnabled = true;
                copyStatus.Text = pasted is LastDictationPasteResult.Unconfirmed or LastDictationPasteResult.UnconfirmedClipboardChanged
                    ? Loc.T("Check whether the text arrived. Otherwise copy it here.")
                    : Loc.T("The text could not be inserted there. Copy it, then paste it where you want it.");
                ShowInFront();
            };
            actions.Children.Add(insertText);
        }
        actions.Children.Add(copy);
        var footer = new StackPanel { Spacing = 10 };
        if (!string.IsNullOrWhiteSpace(result.StorageWarning))
            footer.Children.Add(new TextBlock { Text = result.StorageWarning, TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Application.Current.Resources["TextBrush"] });
        footer.Children.Add(new TextBlock
        {
            Text = result.Saved ? Loc.T("Saved to History. You can find this text there after closing.")
                : Loc.T("Not saved to History. Copy the text before closing this window."),
            TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["MutedBrush"]
        });
        var available = registry?.Actions.ToArray() ?? [];
        var pluginActions = new StackPanel { Spacing = 8 };
        pluginActions.Children.Add(new TextBlock { Text = Loc.T("Send this text to a plugin. If an earlier action was not confirmed, check its destination before trying again."),
            TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["MutedBrush"] });
        AutomationProperties.SetName(_actionPicker, Loc.T("Manual plugin action"));
        foreach (var action in available) _actionPicker.Items.Add(new ComboBoxItem { Content = action.Name, Tag = action });
        _runAction.Style = (Style)Application.Current.Resources["SecondaryButtonStyle"];
        _runAction.Content = Loc.T("Run action");
        _actionPicker.SelectionChanged += (_, _) =>
        {
            if (_actionPicker.SelectedItem is ComboBoxItem { Tag: PortablePluginAction selected })
                _runAction.Content = selected.Name;
        };
        if (available.Length > 0) _actionPicker.SelectedIndex = 0;
        var pluginButtons = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Left };
        pluginButtons.Children.Add(_actionPicker); pluginButtons.Children.Add(_runAction);
        pluginActions.Children.Add(pluginButtons);
        var moreActions = new Expander { Style = Look.Style("FoldOutStyle"), Header = Loc.T("More actions"), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Visibility = available.Length == 0 ? Visibility.Collapsed : Visibility.Visible,
            Content = new ScrollViewer { Content = pluginActions, MaxHeight = 150,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        footer.Children.Add(moreActions);
        _actionStatus.Foreground = (Brush)Application.Current.Resources["MutedBrush"];
        AutomationProperties.SetLiveSetting(_actionStatus, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        footer.Children.Add(_actionStatus);
        footer.Children.Add(copyStatus);
        footer.Children.Add(actions);
        _runAction.Click += async (_, _) =>
        {
            if (_closing || _actionController.IsRunning || registry is null ||
                _actionPicker.SelectedItem is not ComboBoxItem { Tag: PortablePluginAction selected }) return;
            _runAction.IsEnabled = _actionPicker.IsEnabled = false;
            _actionStatus.Text = Loc.T("Running {0}…", selected.Name);
            try
            {
                if (!registry.Actions.Contains(selected))
                {
                    _actionStatus.Text = Loc.T("This action is no longer available. Your review text is unchanged.");
                    return;
                }
                var context = new ActionContext(result.Record.AppName, result.Record.AppProcessName,
                    null, result.Record.Language, null);
                var outcome = await _actionController.ExecuteAsync(result.Record.FinalText, async (text, ct) =>
                {
                    var response = await registry.ExecuteActionAsync(selected, text, context, ct);
                    return new ManualPluginActionOutcome(response.Status switch
                    {
                        PortableActionStatus.Succeeded => ManualPluginActionStatus.Succeeded,
                        PortableActionStatus.Failed => ManualPluginActionStatus.Failed,
                        _ => ManualPluginActionStatus.CompletionUnknown
                    }, response.Message);
                });
                if (!_closing) _actionStatus.Text = outcome.Status switch
                {
                    ManualPluginActionStatus.Succeeded => Loc.T("Completed: {0}", outcome.Message),
                    ManualPluginActionStatus.Failed => Loc.T("Action failed: {0}", outcome.Message),
                    ManualPluginActionStatus.Canceled => outcome.Message,
                    _ => Loc.T("Completion unknown. {0}", outcome.Message)
                };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { if (!_closing) _actionStatus.Text = Loc.T("The action could not finish. Check its destination before running it again. Your review text is unchanged."); }
            finally
            {
                if (!_closing) _runAction.IsEnabled = _actionPicker.IsEnabled = true;
            }
        };
        Grid.SetRow(footer, 2); body.Children.Add(footer);
        Content = body;
        if (available.Length > 0) NativeWindowAppearance.Resize(this, 680, 600);
        body.Loaded += (_, _) => copy.Focus(FocusState.Programmatic);
        AppWindow.Closing += async (_, args) =>
        {
            if (_allowClose) return;
            args.Cancel = true;
            try { await ShutdownAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { _actionStatus.Text = Loc.T("The action has not finished closing. Your review remains open."); }
        };
    }

    // Called on the window's UI thread. Closing is deferred beyond input callbacks and waits for the action lease.
    // The paste target keeps the foreground, so Windows may refuse activation; topmost keeps the review visible anyway.
    internal void ShowInFront()
    {
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.IsAlwaysOnTop = true;
        Activate();
        NativeMethods.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    internal Task ShutdownAsync()
    {
        if (_shutdownTask is not null) return _shutdownTask;
        _closing = true;
        _runAction.IsEnabled = _actionPicker.IsEnabled = false;
        _actionStatus.Text = _actionController.IsRunning
            ? Loc.T("Closing: cancellation requested. Waiting for the action to finish; any saved output will remain at its destination.")
            : Loc.T("Closing review…");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _shutdownTask = completion.Task;
        _ = DrainAndCloseAsync(completion);
        return _shutdownTask;
    }

    private async Task DrainAndCloseAsync(TaskCompletionSource completion)
    {
        try
        {
            await _actionController.ShutdownAsync();
            if (!DispatcherQueue.Enqueue(() =>
            {
                try { _allowClose = true; Close(); completion.TrySetResult(); }
                catch (Exception ex) { completion.TrySetException(ex); }
            })) completion.TrySetException(new InvalidOperationException("The review dispatcher is unavailable."));
        }
        catch (Exception ex) { completion.TrySetException(ex); }
    }
}
