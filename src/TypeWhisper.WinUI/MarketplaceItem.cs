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
    /// <summary>The installed plugins could not be loaded, so nothing can be installed.</summary>
    public bool StorageFailed { get; init; }
    /// <summary>Only Premium can use it: a module's engine, or a plugin only Premium can download.</summary>
    public bool Premium { get; init; }
    /// <summary>A module's engine that only Premium is missing for; it installs nothing and leads to the Premium page.</summary>
    public bool ModuleEngine { get; init; }
    /// <summary>This PC lacks the Premium the item needs, so it leads to the Premium page instead of installing.</summary>
    public bool PremiumLocked { get; init; }
    public string Title => Plugin.Title;
    public string Description => Plugin.Description;
    public string IconKind => Plugin.IconKind;
    public string Categories => Plugin.Categories;
    public string Status => PremiumLocked ? Loc.T("Premium") : PendingRestart ? Loc.T("Restart required") : !Supported ? Loc.T("Not compatible") : Refusal is not null && !Installed ? Loc.T("Not allowed") : UpdateAvailable ? Loc.T("Update available") : Installed ? Loc.T("Installed") : StorageFailed ? Loc.T("Unavailable") : Loc.T("Available");
}
