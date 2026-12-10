namespace TypeWhisper.PluginHost;

/// <summary>The host's Premium access as plugins read it through <see cref="PluginSDK.IPluginHostServices"/>.</summary>
/// <remarks>The values are read on any thread; <see cref="Changed"/> is raised on the host's UI thread.</remarks>
public interface IPluginPremiumAccess
{
    /// <summary>True with a commercial license or a Premium account.</summary>
    bool HasPremiumAccess { get; }

    /// <summary>True with a commercial license the host verified itself.</summary>
    bool HasCommercialLicense { get; }

    /// <summary>The Premium account entitlement as the server signed it, or null.</summary>
    string? SignedAccountEntitlement { get; }

    /// <summary>Opens the settings where the user gets or manages Premium.</summary>
    void ShowPremiumAccess();

    /// <summary>Raised after any of the values changed.</summary>
    event Action? Changed;
}
