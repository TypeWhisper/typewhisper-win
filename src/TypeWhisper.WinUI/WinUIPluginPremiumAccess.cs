using Microsoft.UI.Dispatching;
using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

// Premium access as plugins read it, from their own threads: a copy of what the Premium page shows, including
// development access in Debug builds, taken on the UI thread whenever the access changes.
internal sealed class WinUIPluginPremiumAccess : IPluginPremiumAccess
{
    private sealed record Snapshot(bool HasPremiumAccess, bool HasCommercialLicense, string? SignedAccountEntitlement);

    internal static WinUIPluginPremiumAccess Shared { get; } = new();
    private Snapshot _current = new(false, false, null);
    private DispatcherQueue? _dispatcher;

    public event Action? Changed;

    /// <summary>Opens the Premium page; set by the main window.</summary>
    internal Action? ShowPremium { get; set; }

    public bool HasPremiumAccess => Volatile.Read(ref _current).HasPremiumAccess;
    public bool HasCommercialLicense => Volatile.Read(ref _current).HasCommercialLicense;
    public string? SignedAccountEntitlement => Volatile.Read(ref _current).SignedAccountEntitlement;

    // Plugins may ask from any thread; the page opens on the UI thread.
    public void ShowPremiumAccess()
    {
        if (_dispatcher is not { } dispatcher || !dispatcher.TryEnqueue(() => ShowPremium?.Invoke()))
            AppDiagnostics.Write("plugins.premium.show-unavailable");
    }

    // Called once on the UI thread before plugins activate, so they read the current access while they do.
    internal void Start(DispatcherQueue dispatcher)
    {
        if (_dispatcher is not null) return;
        _dispatcher = dispatcher;
        PremiumView.Access.Changed += Refresh;
        Refresh();
    }

    private void Refresh()
    {
        var access = PremiumView.Access.Current;
        var next = new Snapshot(access.Any, access.Commercial, WinUIPremiumAccount.SignedEntitlement);
        if (Volatile.Read(ref _current) == next) return;
        Volatile.Write(ref _current, next);
        try { Changed?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("plugins.premium.changed-failed", ex); }
    }
}
