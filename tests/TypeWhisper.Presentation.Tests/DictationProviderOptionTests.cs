using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class DictationProviderOptionTests
{
    [Theory]
    [InlineData(false, true, true, "Disabled")]
    [InlineData(true, false, true, "Setup required")]
    [InlineData(true, true, false, "Download required")]
    public void UnreadyProvidersCannotSupplyAnActiveModel(bool enabled, bool configured, bool downloaded, string status)
    {
        var provider = new DictationProviderOption("provider", "plugin", "Provider", enabled, configured, false,
            "model", [new("model", "Model", downloaded)]);
        Assert.False(provider.Ready);
        Assert.Null(provider.PreferredModelId);
        Assert.Equal(status, provider.Status);
    }

    [Fact]
    public void ProviderSwitchRestoresItsOwnReadyModel()
    {
        var provider = new DictationProviderOption("provider", "plugin", "Provider", true, true, false,
            "previous", [new("first", "First", true), new("previous", "Previous", true)]);
        Assert.Equal("previous", provider.PreferredModelId);
    }

    [Fact]
    public void MissingPreviousModelUsesReadyModelFromThatProvider()
    {
        var provider = new DictationProviderOption("provider", "plugin", "Provider", true, true, false,
            "missing", [new("missing", "Missing", false), new("downloaded", "Downloaded", true)]);
        Assert.Equal("downloaded", provider.PreferredModelId);
    }

    [Fact]
    public void EmptyCatalogNeedsSetupWithoutSelectingAnInventedModel()
    {
        var provider = new DictationProviderOption("future", "plugin", "Future", true, true, false, null, []);
        Assert.False(provider.Ready);
        Assert.Null(provider.PreferredModelId);
    }

    private static DictationProviderOption Provider(string id, bool configured, string? selected, params string[] downloaded) =>
        new(id, id, id, true, configured, false, selected, [new("missing", "Missing", false), .. downloaded.Select(model => new DictationModelOption(model, model, true))]);

    [Fact]
    public void ADownloadedModelOnThisPcIsUsableBeforeItWasEverChosen()
    {
        var voxtral = Provider("voxtral", false, null, "mini");
        Assert.Equal(["mini"], voxtral.Usable(local: true).Select(model => model.Id));
        // A service without its key is not.
        Assert.Empty(voxtral.Usable(local: false));
        Assert.Empty((voxtral with { Enabled = false }).Usable(local: true));
        Assert.Empty((voxtral with { Refusal = "Your organization does not allow this." }).Usable(local: true));
        Assert.Equal(["turbo"], Provider("groq", true, null, "turbo").Usable(local: false).Select(model => model.Id));
    }

    [Fact]
    public void ChoosingOnlyThePlaceTakesTheModelThatWasUsedThere()
    {
        var never = Provider("voxtral", false, null, "mini");
        var ready = Provider("local", true, null, "parakeet");
        var used = Provider("whisper", true, "large", "base", "large");
        Assert.Equal(("whisper", "large"), DictationProviderOption.First([never, ready, used], local: true));
        Assert.Equal(("local", "parakeet"), DictationProviderOption.First([never, ready], local: true));
        Assert.Equal(("voxtral", "mini"), DictationProviderOption.First([never], local: true));
        Assert.Null(DictationProviderOption.First([never], local: false));
        Assert.Null(DictationProviderOption.First([used with { Refusal = "No." }], local: true));
    }
}
