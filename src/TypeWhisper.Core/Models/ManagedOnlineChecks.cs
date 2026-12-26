namespace TypeWhisper.Core.Models;

/// <summary>
/// Whether the app may contact a server on its own to check or load information: app updates, the plugin catalog,
/// automatic plugin updates and model lists. What a user starts and what a user or the organization turned on is not
/// covered.
/// </summary>
public static class ManagedOnlineChecks
{
    /// <summary>False when the enforced value is 0, invalid or unreadable. A recommendation has no effect.</summary>
    public static bool Allowed(ManagedPolicySnapshot snapshot) =>
        !snapshot.IsBlocked(ManagedPolicyKeys.AllowAutomaticOnlineChecks)
        && snapshot.Enforced(ManagedPolicyKeys.AllowAutomaticOnlineChecks)?.IsTrue != false;
}
