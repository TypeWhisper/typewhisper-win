using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using global::Windows.Devices.Enumeration;

namespace TypeWhisper.WinUI;

public sealed partial class SetupWizard
{
    private readonly ScrollViewer _welcome = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly WelcomeStage _welcomePage = new();
    private readonly LogoBars _logo = new(150, Look.Color("OnStageBrush"));
    private readonly TextBlock _microphone = Look.Text("", 14, "OnStageBrush");
    private readonly TextBlock _welcomeMessage = Look.Text("", 14, "OnStageBrush");
    private HandCursorButton _start = null!, _startAnyway = null!;
    private DispatcherQueueTimer? _microphoneCheck;
    private Action? _startAction;

    // The logo stands in the middle of the window; the words and the button share the lower half.
    private void BuildWelcome()
    {
        _logo.HorizontalAlignment = HorizontalAlignment.Center;
        _welcomePage.Children.Add(_logo);

        var lower = new Grid { Padding = new Thickness(24, 26, 24, 26) };
        lower.RowDefinitions.Add(new()); lower.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var words = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520 };
        var title = Look.Title(Loc.T("Welcome to TypeWhisper"), 30, "OnStageBrush"); title.TextAlignment = TextAlignment.Center;
        var subtitle = Look.Text(Loc.T("Speak instead of typing, in every app."), 16, "OnStageBrush"); subtitle.TextAlignment = TextAlignment.Center;
        _microphone.TextAlignment = TextAlignment.Center; _microphone.Margin = new Thickness(0, 10, 0, 0);
        AutomationProperties.SetLiveSetting(_microphone, AutomationLiveSetting.Polite);
        _welcomeMessage.TextAlignment = TextAlignment.Center; _welcomeMessage.Margin = new Thickness(0, 10, 0, 0);
        AutomationProperties.SetLiveSetting(_welcomeMessage, AutomationLiveSetting.Polite);
        words.Children.Add(title); words.Children.Add(subtitle); words.Children.Add(_microphone); words.Children.Add(_welcomeMessage);
        lower.Children.Add(words);

        var actions = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0) };
        _start = Look.Button(Loc.T("Get started"), "StageButtonStyle", () => { if (!_closing) _startAction?.Invoke(); });
        AutomationProperties.SetAutomationId(_start, "SetupStart");
        _start.MinWidth = 260; _start.HorizontalAlignment = HorizontalAlignment.Center;
        _startAnyway = Look.Button(Loc.T("Continue without a microphone"), "StageQuietButtonStyle", () => Move(SetupState.Engine));
        _startAnyway.HorizontalAlignment = HorizontalAlignment.Center;
        actions.Children.Add(_start); actions.Children.Add(_startAnyway);
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        links.Children.Add(Look.Button(Loc.T("Import from Wispr Flow or Handy…"), "StageQuietButtonStyle", StartAppImport));
        links.Children.Add(Look.Button(Loc.T("Later"), "StageQuietButtonStyle", Later));
        actions.Children.Add(links);
        _appImportStatus = Look.Text("", 13, "OnStageBrush"); _appImportStatus.TextAlignment = TextAlignment.Center; _appImportStatus.MaxWidth = 520;
        _appImportStatus.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_appImportStatus, AutomationLiveSetting.Polite);
        actions.Children.Add(_appImportStatus);
        if (TypeWhisper.Core.Services.LegacyDailyProfileMigration.WasImported(WinUIProfile.Root))
        {
            var copied = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
            var text = Look.Text(Loc.T("Your data from the previous version was copied."), 13, "OnStageBrush"); text.VerticalAlignment = VerticalAlignment.Center;
            var help = SettingsHelp.Button(text.Text, Loc.T("Dictionary, snippets, workflows, history text, supported settings, plugin settings, API keys, compatible plugins and local models were copied. Your previous installation is unchanged. Recordings, audio, account sign-ins and settings without an equivalent in this version remain there; plugins that could not be installed are listed after setup. Close the previous app before testing shortcuts."));
            if (help.Content is TypeWhisperGlyph info) info.Foreground = Look.Brush("OnStageBrush");
            copied.Children.Add(text); copied.Children.Add(help);
            words.Children.Add(copied);
        }
        Grid.SetRow(actions, 1); lower.Children.Add(actions);
        _welcomePage.Children.Add(lower);
        _welcome.Content = _welcomePage;
        Grid.SetColumnSpan(_welcome, 2); Grid.SetRowSpan(_welcome, 2);
        _shell.Children.Add(_welcome);
    }

    private void ArrangeWelcome(global::Windows.Foundation.Size size)
    {
        // A window too low for the logo, the words and the button scrolls.
        _welcomePage.MinHeight = size.Height;
    }

    // The logo in the middle and everything else below it. A notice that needs more room than the lower half has moves
    // the logo up, because in a low window it would otherwise be cut off.
    private sealed partial class WelcomeStage : Microsoft.UI.Xaml.Controls.Panel
    {
        protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size availableSize)
        {
            double width = 0, height = 0;
            foreach (var child in Children)
            {
                child.Measure(new(availableSize.Width, double.PositiveInfinity));
                width = Math.Max(width, child.DesiredSize.Width); height += child.DesiredSize.Height;
            }
            return new(width, height);
        }

        protected override global::Windows.Foundation.Size ArrangeOverride(global::Windows.Foundation.Size finalSize)
        {
            var (logo, words) = (Children[0], Children[1]);
            var top = Math.Max(0, Math.Min((finalSize.Height - logo.DesiredSize.Height) / 2, finalSize.Height - logo.DesiredSize.Height - words.DesiredSize.Height));
            logo.Arrange(new(0, top, finalSize.Width, logo.DesiredSize.Height));
            var below = top + logo.DesiredSize.Height;
            words.Arrange(new(0, below, finalSize.Width, Math.Max(0, finalSize.Height - below)));
            return finalSize;
        }
    }

    private static string AccessBlockedText => Loc.T("Windows does not let TypeWhisper use the microphone. Turn on microphone access for desktop apps.");

    private void RefreshWelcome()
    {
        var blocked = MicrophoneAccessBlocked;
        var connected = blocked || MicrophoneConnected;
        var missing = blocked || !connected;
        var text = blocked ? AccessBlockedText
            : !connected ? Loc.T("No microphone is connected.") : "";
        var changed = _microphone.Text != text;
        _microphone.Text = text;
        _microphone.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (changed && text.Length > 0) Look.Announce(_microphone);
        _start.Content = blocked ? Loc.T("Allow microphone") : !connected ? Loc.T("Choose a microphone") : Loc.T("Get started");
        _startAction = blocked ? () => Open("ms-settings:privacy-microphone") : !connected ? () => Open("ms-settings:sound") : () => Move(SetupState.Engine);
        _startAnyway.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        // Windows does not report a changed privacy switch, so look again until the microphone is there.
        if (!missing) { _microphoneCheck?.Stop(); return; }
        if (_microphoneCheck is null)
        {
            _microphoneCheck = DispatcherQueue.CreateTimer();
            _microphoneCheck.Interval = TimeSpan.FromSeconds(1.5);
            _microphoneCheck.IsRepeating = false;
            _microphoneCheck.OnTick(() => { if (!_closing && _state.Step == SetupState.Welcome) RefreshWelcome(); });
        }
        _microphoneCheck.Start();
    }

    private static async void Open(string settings) => await global::Windows.System.Launcher.LaunchUriAsync(new Uri(settings));

    private bool MicrophoneConnected
    {
        get
        {
            try { return _session.GetMicrophones().Count > 0; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        }
    }

    /// <summary>Whether Windows denies this app the microphone, regardless of connected devices.</summary>
    internal static bool MicrophoneAccessBlocked => MicrophoneAccess is DeviceAccessStatus.DeniedBySystem or DeviceAccessStatus.DeniedByUser;

    /// <summary>Whether Windows confirmed microphone access; an unknown status is not confirmation.</summary>
    internal static bool MicrophoneAccessAllowed => MicrophoneAccess == DeviceAccessStatus.Allowed;

    private static DeviceAccessStatus MicrophoneAccess
    {
        get
        {
            try { return DeviceAccessInformation.CreateFromDeviceClass(DeviceClass.AudioCapture).CurrentStatus; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return DeviceAccessStatus.Unspecified; }
        }
    }
}
