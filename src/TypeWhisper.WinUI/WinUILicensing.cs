using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// One service and one operation for the whole profile, independent of settings view lifetime.
internal static class WinUILicensing
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15) };
    internal static LicenseService Service { get; } = new(Http, Path.GetDirectoryName(WinUIProfile.DataPath("licenses.dat"))!, reportFailure: AppDiagnostics.Write,
        automaticChecksAllowed: () => WinUIManagedPolicy.AutomaticOnlineChecksAllowed);
    internal static PremiumAccess Current => new(Commercial: Service.HasCommercialLicense, Supporter: Service.HasSupporterLicense,
        SignedIn: WinUIPremiumAccount.SignedIn, PremiumAccount: WinUIPremiumAccount.Premium);
    // A managed key from machine policy hides manual commercial controls and purchase links.
    internal static bool Managed => Service.IsLicenseManaged;
    internal static event Action? Changed;
    internal static string? Notice { get; private set; }
    internal static bool Busy { get; private set; }
    private static bool _closing;
    private static string? _appliedManagedKey;
    private static bool _policyChangeQueued;
    private static Task _operation = Task.CompletedTask;
    static WinUILicensing() => Service.StatusChanged += () => Changed?.Invoke();

    // The managed key is applied before the regular checks so a replaced key is active before validation.
    internal static Task ValidateAsync() => RunAsync(async () =>
    {
        await ReconcileManagedAsync();
        await Service.ValidateAllIfNeededAsync();
    });
    // Retry from the License page reports the outcome where the automatic pass stays silent. While automatic online
    // checks are turned off, this is the only way a managed license is checked, so a failed check is reported too.
    internal static Task RetryManagedAsync() => RunAsync(async () =>
    {
        var onlyOnRequest = !WinUIManagedPolicy.AutomaticOnlineChecksAllowed;
        if (onlyOnRequest && ManagedKeyBlocked) await Service.RefreshCommercialLicenseAsync();
        else await ReconcileManagedAsync(requested: true);
        await Service.ValidateAllIfNeededAsync();
        Notice = Service.ManagedLicenseFailed ? null
            : (onlyOnRequest ? Service.CommercialRefreshError : null) ?? Loc.T("License status updated.");
    });
    // Called after a policy change; only a different managed key starts a new pass. A change that arrives while
    // another license operation runs is applied once that operation completes, so no key is skipped. Allowing automatic
    // online checks again starts no check either: the next one runs with the next start.
    internal static void ApplyPolicyChange()
    {
        Service.TrackAutomaticChecks();
        if (ManagedKeyBlocked || string.Equals(ManagedKey(), _appliedManagedKey, StringComparison.Ordinal)) return;
        if (Busy) { _policyChangeQueued = true; return; }
        _ = ValidateAsync();
    }
    private static string? ManagedKey() => WinUIManagedPolicy.Current.Enforced(ManagedPolicyKeys.ManagedLicenseKey)?.Text;
    // An unreadable policy or an invalid key value is not a removal: the current managed state stays as it is until a
    // readable snapshot arrives, so manual controls never appear because the policy could not be read.
    private static bool ManagedKeyBlocked => WinUIManagedPolicy.Current.IsBlocked(ManagedPolicyKeys.ManagedLicenseKey);
    private static async Task ReconcileManagedAsync(bool requested = false)
    {
        if (ManagedKeyBlocked) return;
        var key = ManagedKey();
        _appliedManagedKey = key;
        await Service.ReconcileManagedLicenseAsync(key, requested: requested);
    }
    internal static Task ActivateAsync(string key) => RunAsync(async () =>
    {
        var entitlement = await Service.ActivateAnyLicenseKeyAsync(key);
        Notice = Service.LicenseActivationError ?? (entitlement is null ? Loc.T("Enter your license key.") : Loc.T("License activated on this device."));
    });
    internal static Task RefreshAsync(bool commercial) => RunAsync(async () =>
    {
        if (commercial) await Service.RefreshCommercialLicenseAsync();
        else await Service.RefreshSupporterLicenseAsync();
        Notice = (commercial ? Service.CommercialRefreshError : Service.SupporterRefreshError) ?? Loc.T("License status updated.");
    });
    internal static Task DeactivateAsync(bool commercial) => RunAsync(async () =>
    {
        if (commercial) await Service.DeactivateCommercialLicenseAsync();
        else await Service.DeactivateSupporterLicenseAsync();
        Notice = (commercial ? Service.CommercialDeactivationError : Service.SupporterDeactivationError) ?? Loc.T("This device was deactivated.");
    });
    private static Task RunAsync(Func<Task> action)
    {
        if (_closing || Busy) return _operation;
        Busy = true; Notice = null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operation = completion.Task;
        Changed?.Invoke();
        _ = CompleteAsync(action, completion);
        return completion.Task;
    }
    private static async Task CompleteAsync(Func<Task> action, TaskCompletionSource completion)
    {
        try { await action(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notice = Loc.T("The license operation could not be completed. Please try again."); }
        finally { Busy = false; Changed?.Invoke(); completion.TrySetResult(); }
        if (_policyChangeQueued && !_closing)
        {
            _policyChangeQueued = false;
            ApplyPolicyChange();
        }
    }
    internal static Task ShutdownAsync() { _closing = true; return _operation; }
}
