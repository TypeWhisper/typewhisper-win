using TypeWhisper.Core.Models.Backup;
using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class BackupCategoryNamesTests : IDisposable
{
    private readonly string _language = Loc.Language;
    public void Dispose() => Loc.Use(_language);

    [Fact]
    public void The_preview_names_every_part_in_the_language_of_the_app()
    {
        Loc.Use("de");
        Assert.Equal(["Wörterbuch", "Snippets", "Workflows", "Verlauf (nur Text)"], BackupCategoryNames.All.Select(BackupCategoryNames.For));
        Loc.Use("en");
        Assert.Equal("Dictionary", BackupCategoryNames.For(BackupCategory.Dictionary));
    }

    // Users look for one thing under one name.
    [Fact]
    public void GermanSaysSicherungEverywhere()
    {
        Loc.Use("de");
        Assert.Equal("Sync & Sicherung", Loc.T("Sync & backup"));
        var german = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(typeof(Loc).Assembly.GetManifestResourceStream(
            "Localization/de.json")!)!;
        Assert.DoesNotContain(german.Values, text => text.Contains("backup", StringComparison.OrdinalIgnoreCase));
    }
}
