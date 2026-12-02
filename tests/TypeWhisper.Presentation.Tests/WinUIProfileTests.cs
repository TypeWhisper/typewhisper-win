using TypeWhisper.WinUI;
using Xunit;

public sealed class WinUIProfileTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NormalProfileKeepsExistingLocation(string? name)
    {
        Assert.Equal(Path.Combine("local", "TypeWhisper-WinUI-DevUserData"), WinUIProfile.ResolveRoot(name, "local", "temp"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("smoke-1_a")]
    [InlineData("../profile")]
    public void ProductionIgnoresSmokeOverridesAndNeverUsesDevelopmentProfile(string? name)
    {
        var path = WinUIProfile.ResolveRoot(name, "local", "temp", development: false);
        Assert.Equal(Path.Combine("local", "TypeWhisper-WinUI"), path);
        Assert.NotEqual(WinUIProfile.ResolveRoot(null, "local", "temp", development: true), path);
        Assert.NotEqual(Path.Combine("local", "TypeWhisper"), path);
    }

    [Fact]
    public void PublicStoreBetaHasItsOwnProfileAndIgnoresSmokeOverrides()
    {
        var beta = WinUIProfile.ResolveRoot("../profile", "local", "temp", development: false, storeBeta: true);
        Assert.Equal(Path.Combine("local", "TypeWhisper-WinUI-StoreBeta"), beta);
        Assert.NotEqual(WinUIProfile.ResolveRoot(null, "local", "temp", development: false), beta);
        Assert.Equal(WinUIProfile.ResolveRoot(null, "local", "temp"),
            WinUIProfile.ResolveRoot(null, "local", "temp", development: true, storeBeta: true));
    }

    [Fact]
    public void NamedSmokeProfileLivesOnlyInTemporaryDirectory()
    {
        Assert.Equal(Path.Combine("temp", "TypeWhisper-WinUI-TestProfiles", "smoke-1_a"),
            WinUIProfile.ResolveRoot("smoke-1_a", "local", "temp"));
    }

    [Fact]
    public void PortableCopyUsesItsDataFolder()
    {
        using var folder = new PortableFolder(marker: true, data: true);
        Assert.Equal(Path.Join(folder.Path, "Data"), WinUIProfile.ResolvePortableDataRoot(folder.Executable));
    }

    [Fact]
    public void PortableCopyWithoutDataFolderKeepsTheLocalProfile()
    {
        using var folder = new PortableFolder(marker: true, data: false);
        Assert.Null(WinUIProfile.ResolvePortableDataRoot(folder.Executable));
        File.WriteAllText(Path.Join(folder.Path, "Data"), "");
        Assert.Null(WinUIProfile.ResolvePortableDataRoot(folder.Executable));
    }

    [Fact]
    public void InstalledCopyIgnoresTheDataFolderOfVersion10()
    {
        // 1.0 kept a Data folder in its install folder (LocalAppData\TypeWhisper), which the installed app still runs from.
        using var folder = new PortableFolder(marker: false, data: true);
        Assert.Null(WinUIProfile.ResolvePortableDataRoot(folder.Executable));
    }

    [Fact]
    public void OnlyTheVelopackLayoutCounts()
    {
        using var folder = new PortableFolder(marker: true, data: true);
        Assert.Null(WinUIProfile.ResolvePortableDataRoot(Path.Join(folder.Path, "TypeWhisper.exe")));
        Assert.Null(WinUIProfile.ResolvePortableDataRoot(Path.Join(folder.Path, "Data", "TypeWhisper.exe")));
        Assert.Null(WinUIProfile.ResolvePortableDataRoot(null));
        Assert.Null(WinUIProfile.ResolvePortableDataRoot(""));
    }

    [Theory]
    [InlineData("../profile")]
    [InlineData("..\\profile")]
    [InlineData("C:\\profile")]
    [InlineData("/profile")]
    [InlineData(" ")]
    [InlineData("ä")]
    public void ProfileNamesCannotRedirectToExistingUserData(string name)
    {
        Assert.Throws<ArgumentException>(() => WinUIProfile.ResolveRoot(name, "local", "temp"));
    }

    private sealed class PortableFolder : IDisposable
    {
        public PortableFolder(bool marker, bool data)
        {
            Path = System.IO.Path.Join(System.IO.Path.GetTempPath(), "TypeWhisper-PortableProfile-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(System.IO.Path.Join(Path, "current"));
            if (marker) File.WriteAllText(System.IO.Path.Join(Path, ".portable"), "");
            if (data) Directory.CreateDirectory(System.IO.Path.Join(Path, "Data"));
        }

        public string Path { get; }
        public string Executable => System.IO.Path.Join(Path, "current", "TypeWhisper.exe");
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
