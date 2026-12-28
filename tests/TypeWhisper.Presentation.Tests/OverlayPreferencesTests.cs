using System.Text.Json;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class OverlayPreferencesTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "typewhisper-overlay-" + Guid.NewGuid());
    private string FilePath => Path.Combine(_directory, "overlay.json");

    [Fact]
    public void OldOverlayJsonReceivesRealDefaults()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, "{\"Mode\":1,\"LiveText\":false,\"TechnicalDetails\":true,\"Anchor\":2,\"Left\":3,\"Right\":0}");
        var loaded = OverlayPreferencesStore.Read(FilePath);
        Assert.Equal(OverlayScreen.ActiveScreen, loaded.Screen);
        Assert.Equal(12, loaded.LiveTranscriptionFontSize);
        Assert.Equal((null, 400d, 5), (loaded.Place, loaded.TextWidth, loaded.Lines));
        Assert.Equal(1500, loaded.PreviewBubbleAutoHideMilliseconds);
        Assert.Equal(OverlayMode.Overlay, loaded.Mode);
        Assert.Equal(OverlayDesign.Classic, loaded.Design);
        Assert.Equal(OverlayWidget.Timer, loaded.Left);
        Assert.Equal(OverlayWidget.None, loaded.Right);
        Assert.True(loaded.TechnicalDetails);
        Assert.Equal(OverlayAnchor.TopRight, loaded.Anchor);
        Assert.False(loaded.LiveText);
    }

    [Fact]
    public void WithoutSavedChoicesTheClassicOverlayShows() => Assert.Equal(new OverlayPreferences(OverlayMode.Overlay, true, false,
        OverlayAnchor.BottomCenter, OverlayWidget.Timer, OverlayWidget.Waveform, Design: OverlayDesign.Classic), OverlayPreferencesStore.Read(FilePath));

    // 0 was Standard, 1 Compact and 2 Minimal; the blue view was saved as Standard with a mark. 7 is from a later version.
    [Theory]
    [InlineData("0", 0)]
    [InlineData("1", 0)]
    [InlineData("2", 2)]
    [InlineData("0,\"Stage\":true", 0)]
    [InlineData("7", 0)]
    public void ASavedStyleBecomesTheOverlayAndKeepsEveryOtherChoice(string saved, int expected)
    {
        foreach (var anchor in Enum.GetValues<OverlayAnchor>())
        {
            Write($"{{\"Mode\":{saved},\"LiveText\":false,\"TechnicalDetails\":true,\"Anchor\":{(int)anchor},\"Left\":4,\"Right\":7,"
                + "\"LiveTranscriptionFontSize\":16,\"PreviewBubbleAutoHideMilliseconds\":3000,\"Screen\":1,\"FloatingLiveText\":true}");
            Assert.Equal(new OverlayPreferences((OverlayMode)expected, false, true, anchor, OverlayWidget.Clock, OverlayWidget.AppName, 16, 3000,
                OverlayScreen.PrimaryScreen), OverlayPreferencesStore.Read(FilePath));
        }
    }

    // The blue view showed no widgets. Whoever saw them in Standard or Compact, or changed them, keeps them.
    [Theory]
    [InlineData("\"Mode\":0,\"Stage\":true", 2, 3, true)]
    [InlineData("\"Mode\":0,\"Stage\":true", 4, 3, false)]
    [InlineData("\"Mode\":0,\"Stage\":false", 2, 3, false)]
    [InlineData("\"Mode\":0", 2, 3, false)]
    [InlineData("\"Mode\":1", 2, 3, false)]
    public void OnlyUntouchedSidesOfTheBlueViewBecomeTheNewOnes(string saved, int left, int right, bool renewed)
    {
        Write($"{{{saved},\"LiveText\":true,\"TechnicalDetails\":false,\"Left\":{left},\"Right\":{right}}}");
        var loaded = OverlayPreferencesStore.Read(FilePath);
        Assert.Equal(renewed ? (OverlayWidget.Timer, OverlayWidget.Waveform) : ((OverlayWidget)left, (OverlayWidget)right), (loaded.Left, loaded.Right));
    }

    // The live text had a window of its own before. Whether the words show is a different choice, and it stays.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheWindowForTheLiveTextIsGoneAndTheChoiceToSeeItStays(bool liveText)
    {
        var words = liveText ? "true" : "false";
        Write($"{{\"Mode\":0,\"LiveText\":{words},\"TechnicalDetails\":false,\"Anchor\":4,\"FloatingLiveText\":true}}");
        var loaded = OverlayPreferencesStore.Read(FilePath);
        Assert.Equal((liveText, OverlayAnchor.BottomCenter, null, 5), (loaded.LiveText, loaded.Anchor, loaded.Place, loaded.Lines));
        OverlayPreferencesStore.Save(FilePath, loaded);
        Assert.DoesNotContain("FloatingLiveText", File.ReadAllText(FilePath));
    }

    [Fact]
    public void ThePlaceAndTheSizeOfTheTextAreKept()
    {
        var chosen = OverlayPreferences.Default with { Place = new(0.25, 0.75), TextWidth = 520, Lines = 8 };
        Directory.CreateDirectory(_directory);
        OverlayPreferencesStore.Save(FilePath, chosen);
        Assert.Equal(chosen, OverlayPreferencesStore.Read(FilePath));
    }

    [Theory]
    [InlineData("\"Place\":{\"X\":4,\"Y\":0.5}", null, 400d, 5)]
    [InlineData("\"TextWidth\":5000,\"Lines\":90", null, 900d, 14)]
    [InlineData("\"TextWidth\":-1,\"Lines\":0", null, 320d, 2)]
    public void APlaceOutsideTheDisplayAndAnImpossibleSizeDoNotLoseTheRest(string saved, string? place, double width, int lines)
    {
        Write($"{{\"Mode\":0,\"LiveText\":false,\"TechnicalDetails\":false,\"Anchor\":1,{saved}}}");
        var loaded = OverlayPreferencesStore.Read(FilePath);
        Assert.Equal((place, width, lines, OverlayAnchor.TopCenter), (loaded.Place?.ToString(), loaded.TextWidth, loaded.Lines, loaded.Anchor));
    }

    [Fact]
    public void UnknownLooksFallBackAndKeepTheRest()
    {
        Write("{\"Mode\":0,\"LiveText\":false,\"TechnicalDetails\":false,\"Anchor\":1,\"Design\":9,\"Visibility\":9,\"ShowInCaptures\":false}");
        var loaded = OverlayPreferencesStore.Read(FilePath);
        Assert.Equal((OverlayDesign.Classic, OverlayVisibility.DuringActivity), (loaded.Design, loaded.Visibility));
        Assert.Equal((OverlayAnchor.TopCenter, false, false), (loaded.Anchor, loaded.LiveText, loaded.ShowInCaptures));
    }

    // Older versions refuse a file with a mode above 2 and drop every choice with it.
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void AnEarlierVersionCanReadTheFile(int mode)
    {
        var expected = OverlayPreferences.Default with { Mode = (OverlayMode)mode, Design = OverlayDesign.Glass, LiveTranscriptionFontSize = 16,
            Visibility = OverlayVisibility.Always, ShowInCaptures = false };
        OverlayPreferencesStore.Save(FilePath, expected);
        Assert.Equal(expected, OverlayPreferencesStore.Read(FilePath));
        using var file = JsonDocument.Parse(File.ReadAllText(FilePath));
        Assert.Equal(mode, file.RootElement.GetProperty("Mode").GetInt32());
    }

    private void Write(string json)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, json);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void DisplayChoicePersists(int screen)
    {
        var expected = new OverlayPreferences(OverlayMode.Overlay, true, false, Screen: (OverlayScreen)screen);
        OverlayPreferencesStore.Save(FilePath, expected);
        Assert.Equal(expected, OverlayPreferencesStore.Read(FilePath));
    }

    [Fact]
    public void InvalidDisplayDoesNotReplaceSavedChoice()
    {
        var expected = new OverlayPreferences(OverlayMode.Overlay, true, false, Screen: OverlayScreen.PrimaryScreen);
        OverlayPreferencesStore.Save(FilePath, expected);
        Assert.Throws<ArgumentException>(() => OverlayPreferencesStore.Save(FilePath, expected with { Screen = (OverlayScreen)99 }));
        Assert.Equal(expected, OverlayPreferencesStore.Read(FilePath));
    }

    [Theory]
    [InlineData(10, 0)]
    [InlineData(18, 5000)]
    [InlineData(13.5, 1200)]
    public void BoundaryValuesPersistAcrossRestart(double size, int delay)
    {
        var expected = new OverlayPreferences(OverlayMode.Overlay, true, false,
            LiveTranscriptionFontSize: size, PreviewBubbleAutoHideMilliseconds: delay);
        OverlayPreferencesStore.Save(FilePath, expected);
        Assert.Equal(expected, OverlayPreferencesStore.Read(FilePath));
    }

    [Theory]
    [InlineData(9, 1500)]
    [InlineData(19, 1500)]
    [InlineData(12, -1)]
    [InlineData(12, 5001)]
    [InlineData(double.NaN, 1500)]
    public void InvalidChoicesDoNotOverwriteSavedPreferences(double size, int delay)
    {
        var valid = new OverlayPreferences(OverlayMode.Overlay, true, false);
        OverlayPreferencesStore.Save(FilePath, valid);
        Assert.Throws<ArgumentException>(() => OverlayPreferencesStore.Save(FilePath, valid with
            { LiveTranscriptionFontSize = size, PreviewBubbleAutoHideMilliseconds = delay }));
        Assert.Equal(valid, OverlayPreferencesStore.Read(FilePath));
    }

    [Fact]
    public void InvalidPersistedValuesFailVisibly()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, "{\"Mode\":0,\"LiveText\":true,\"LiveTranscriptionFontSize\":99}");
        Assert.Throws<JsonException>(() => OverlayPreferencesStore.Read(FilePath));
    }

    [Fact]
    public void FailedWritePreservesExistingPreferencesAndCleansTemporaryFile()
    {
        var valid = new OverlayPreferences(OverlayMode.Overlay, true, false);
        OverlayPreferencesStore.Save(FilePath, valid);
        var blocked = Path.Combine(_directory, "blocked");
        Directory.CreateDirectory(blocked);
        var error = Record.Exception(() => OverlayPreferencesStore.Save(blocked, valid with { LiveTranscriptionFontSize = 18 }));
        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.Equal(valid, OverlayPreferencesStore.Read(FilePath));
        Assert.Single(Directory.GetFiles(_directory));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
