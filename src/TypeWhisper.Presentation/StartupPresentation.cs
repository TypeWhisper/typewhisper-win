namespace TypeWhisper.Presentation;

/// <summary>Chooses the initial surface without changing later hotkey/tray activations.</summary>
public enum StartupPresentation
{
    /// <summary>Keep windows hidden and expose the tray/hotkeys.</summary>
    Tray,
    /// <summary>Open the small window beside the tray icon.</summary>
    SmallWindow,
    /// <summary>Open the unfinished setup wizard.</summary>
    Setup,
    /// <summary>Dispatch an explicit navigation or error request.</summary>
    RequestedDestination
}

/// <summary>A start by hand opens the small window. Windows and app updates start TypeWhisper quietly.</summary>
public static class StartupPresentationPolicy
{
    /// <summary>Explicit navigation, files and account callbacks retain their requested behavior.</summary>
    /// <param name="request">What this start asks for. A start with Windows does not ask for a window.</param>
    /// <param name="setupCompleted">Whether the user has finished setup.</param>
    /// <param name="afterUpdate">The updater started the app again, not the user.</param>
    public static StartupPresentation Resolve(ApplicationActivationRequest request, bool setupCompleted, bool afterUpdate = false)
    {
        if (request.Route is not null || request.Files.Count > 0 || request.AccountCallback is not null || request.Error is not null)
            return StartupPresentation.RequestedDestination;
        if (!setupCompleted) return StartupPresentation.Setup;
        return request.ShowWindow && !afterUpdate ? StartupPresentation.SmallWindow : StartupPresentation.Tray;
    }
}
