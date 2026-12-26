using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal static class LiveStartupSettings
{
    // The reconciler applies LaunchAtLogin and remembers the user's own choice; the row follows its outcome. Policy
    // passes run through the window's serialized entry point so the row never races the policy-change handler.
    // The result asks Windows and the policy again: the choice can also be made elsewhere.
    internal static Action Configure(SettingsRow row, Func<bool, Task<StartupPolicyOutcome?>> change, Func<Task<StartupPolicyOutcome?>> apply)
    {
        var toggle = AppToggleSwitch.Create(false);
        toggle.IsEnabled = false;
        AutomationProperties.SetName(toggle, Loc.T("Start TypeWhisper with Windows"));
        row.Set(Loc.T("Start with Windows"), "",
            Loc.T("Starts in the tray when you sign in. Windows can also disable it in Startup apps."), toggle);
        var updating = false;
        void Show(StartupPolicyOutcome outcome)
        {
            updating = true;
            toggle.IsOn = outcome.State.IsEnabled;
            toggle.IsEnabled = outcome.State.CanChange && !outcome.Locked;
            row.State(outcome.State.Error ?? outcome.LockReason ?? outcome.Notice ?? "", problem: outcome.State.Error is not null);
            updating = false;
        }
        async void ApplyPolicy() { if (await apply() is { } outcome) Show(outcome); }
        toggle.Toggled += async (_, _) =>
        {
            if (updating) return;
            toggle.IsEnabled = false;
            if (await change(toggle.IsOn) is { } outcome) Show(outcome);
            else toggle.IsEnabled = true;
        };
        void OnPolicyChanged(ManagedPolicySnapshot _) => row.DispatcherQueue.TryEnqueue(ApplyPolicy);
        ViewSubscriptions.Attach(row, () => WinUIManagedPolicy.Changed += OnPolicyChanged, () => WinUIManagedPolicy.Changed -= OnPolicyChanged);
        return ApplyPolicy;
    }
}
