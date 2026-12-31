using TypeWhisper.Core.Models.Backup;

namespace TypeWhisper.Presentation;

/// <summary>What the parts of a backup are called, where the user chooses them and where the preview lists them.</summary>
public static class BackupCategoryNames
{
    /// <summary>The parts in the order they are offered.</summary>
    public static IReadOnlyList<BackupCategory> All { get; } =
        [BackupCategory.Dictionary, BackupCategory.Snippets, BackupCategory.Workflows, BackupCategory.History];

    /// <summary>The name of a part in the language of the app.</summary>
    public static string For(BackupCategory category) => category switch
    {
        BackupCategory.Dictionary => Loc.T("Dictionary"),
        BackupCategory.Snippets => Loc.T("Snippets"),
        BackupCategory.Workflows => Loc.T("Workflows"),
        BackupCategory.History => Loc.T("History (text only)"),
        _ => category.ToString()
    };
}
