namespace TypeWhisper.WinUI;

public sealed record MarketplaceItem(Plugin Plugin, string Publisher)
{
    public IReadOnlyList<string> CategoriesIds { get; init; } = [];
    public bool Installed { get; init; }
    public bool Supported { get; init; } = true;
    public bool UpdateAvailable { get; init; }
    public bool PendingRestart { get; init; }
    /// <summary>Why machine policy refuses installing this entry, or null.</summary>
    public string? Refusal { get; init; }
    /// <summary>A module's engine that only Premium is missing for; it leads to the Premium page instead of installing.</summary>
    public bool Premium { get; init; }
    public string Title => Plugin.Title;
    public string Description => Plugin.Description;
    public string IconKind => Plugin.IconKind;
    public string Categories => Plugin.Categories;
    public string Status => Premium ? Loc.T("Premium") : PendingRestart ? Loc.T("Restart required") : !Supported ? Loc.T("Not compatible") : Refusal is not null && !Installed ? Loc.T("Not allowed") : UpdateAvailable ? Loc.T("Update available") : Installed ? Loc.T("Installed") : Loc.T("Available");
}
