using System.Xml.Linq;

namespace TypeWhisper.Core.Tests;

// sherpa-onnx and llama.cpp get file paths in the process code page and read them as UTF-8.
// Without these entries, models below a folder such as C:\Users\Jürgen do not load.
public sealed class ActiveCodePageTests
{
    [Fact]
    public void AppManifestSelectsUtf8() =>
        Assert.Equal("UTF-8", Read("src/TypeWhisper.WinUI/app.manifest",
            "{http://schemas.microsoft.com/SMI/2019/WindowsSettings}activeCodePage",
            "{urn:schemas-microsoft-com:asm.v3}windowsSettings"));

    // Store packages declare it in the package manifest instead.
    [Fact]
    public void StorePackageManifestSelectsUtf8() =>
        Assert.Equal("UTF-8", Read("src/TypeWhisper.Windows.StorePackage/Package.appxmanifest.template",
            "{http://schemas.microsoft.com/appx/manifest/uap/windows10/8}ActiveCodePage",
            "{http://schemas.microsoft.com/appx/manifest/uap/windows10/7}Properties"));

    private static string? Read(string file, XName entry, XName parent) =>
        XDocument.Load(Path.Combine(Repository.Root(), file)).Descendants(entry)
            .SingleOrDefault(element => element.Parent?.Name == parent)?.Value;
}
