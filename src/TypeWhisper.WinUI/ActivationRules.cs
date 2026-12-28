using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What starting TypeWhisper again opens while it runs.</summary>
internal static class ActivationRules
{
    /// <summary>Only a start that names no destination opens the small window. Unfinished setup comes first, and a
    /// named destination such as --settings opens the large window.</summary>
    internal static bool OpensSmallWindow(ApplicationActivationRequest request, bool setupCompleted) =>
        setupCompleted && request.OnlyNavigates && request.Route is null && request.SettingsCategory is null;
}
