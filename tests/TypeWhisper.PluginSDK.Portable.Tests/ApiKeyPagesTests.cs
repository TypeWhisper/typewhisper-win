using System.Text.Json;
using System.Text.RegularExpressions;
using TypeWhisper.Presentation;

public sealed class ApiKeyPagesTests
{
    // Plugins with the host's key field that get no button, because the key does not come from one known provider.
    private static readonly string[] WithoutPage = ["com.typewhisper.openai-compatible"];

    [Fact]
    public void EveryPluginWithTheHostKeyFieldHasAPageOrIsListedWithoutOne()
    {
        var plugins = PluginsWithKeyField();

        Assert.Contains("com.typewhisper.openai", plugins);
        Assert.Equal(WithoutPage, plugins.Where(id => ApiKeyPages.For(id) is null));
    }

    [Fact]
    public void EveryPluginThatRequiresAKeyHasAPage() =>
        Assert.All(Manifests().Where(item => item.RequiresKey), item => Assert.NotNull(ApiKeyPages.For(item.Id)));

    [Theory]
    [InlineData("com.typewhisper.gemini", "gemini")]
    [InlineData("com.typewhisper.fish-audio", "fish-audio")]
    // The add-on slug differs from the plugin ID.
    [InlineData("com.typewhisper.voxtral", "mistral")]
    [InlineData("com.typewhisper.xai", "xai-grok")]
    [InlineData("com.typewhisper.smallest-ai", "smallest-pulse")]
    public void PageIsTheRedirectOfTheAddOnSlug(string id, string slug) =>
        Assert.Equal("https://app.typewhisper.com/go/api-key/" + slug, ApiKeyPages.For(id)?.AbsoluteUri);

    [Fact]
    public void NoTwoPluginsShareAPage()
    {
        var pages = PluginsWithKeyField().Select(ApiKeyPages.For).OfType<Uri>().ToArray();

        Assert.Equal(pages.Length, pages.Distinct().Count());
    }

    [Theory]
    [InlineData("com.typewhisper.openai-compatible")]
    [InlineData("com.typewhisper.webhook")]
    [InlineData("com.example.third-party")]
    public void OtherPluginsHaveNoPage(string id) => Assert.Null(ApiKeyPages.For(id));

    private static string[] PluginsWithKeyField() => Manifests()
        .Where(item => Directory.EnumerateFiles(item.Folder, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Regex.IsMatch(Path.GetRelativePath(item.Folder, file), @"^(Tests|obj|bin)[\\/]"))
            .Any(file => Regex.IsMatch(File.ReadAllText(file), @"\bIApiKeyPlugin\b")))
        .Select(item => item.Id).ToArray();

    private static IEnumerable<(string Folder, string Id, bool RequiresKey)> Manifests()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TypeWhisper.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var plugins = Path.Combine(root.FullName, "plugins");
        foreach (var path in Directory.EnumerateDirectories(plugins).Select(folder => Path.Combine(folder, "manifest.json")).Where(File.Exists))
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(path));
            yield return (Path.GetDirectoryName(path)!, manifest.RootElement.GetProperty("id").GetString()!,
                manifest.RootElement.TryGetProperty("requiresApiKey", out var required) && required.GetBoolean());
        }
    }
}
