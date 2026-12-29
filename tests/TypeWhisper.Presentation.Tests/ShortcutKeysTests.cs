using System.Globalization;
using TypeWhisper.Core;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI;
using Xunit;

public class ShortcutKeysTests
{
    [Theory]
    [InlineData(0xDC, "\\")]
    [InlineData(0xBC, "Comma")]
    [InlineData(0xC0, "`")]
    [InlineData(0xE2, "Oem102")]
    [InlineData(0xDF, "Oem8")]
    [InlineData(0x2D, "Insert")]
    [InlineData(0x21, "PageUp")]
    [InlineData(0x26, "Up")]
    [InlineData(0x6A, "NumMultiply")]
    [InlineData(0x61, "Num1")]
    [InlineData(0x20, "Space")]
    [InlineData(0xA6, "BrowserBack")]
    [InlineData(0xB3, "MediaPlayPause")]
    public void RecordedKeyStartsDictationFromTheHook(int key, string token)
    {
        Assert.Equal(token, ShortcutKeys.Token(key));
        var recorded = "Ctrl+" + ShortcutKeys.Token(key);
        Assert.Null(ShortcutRules.Validate(recorded, allowModifiersOnly: true));
        var bindings = new HashSet<string> { ShortcutRules.Normalize(recorded) };
        var state = new HybridHotkeyState();
        Assert.Null(state.Key(0xA2, true, 0, bindings));
        Assert.Equal(HybridHotkeyAction.Start, state.Key(key, true, 0, bindings));
    }

    [Theory]
    [InlineData(0x2D, "Insert")]
    [InlineData(0x13, "Pause")]
    [InlineData(0x70, "F1")]
    [InlineData(0x87, "F24")]
    [InlineData(0xA6, "BrowserBack")]
    [InlineData(0xAD, "VolumeMute")]
    [InlineData(0xB3, "MediaPlayPause")]
    [InlineData(0xB7, "LaunchApp2")]
    public void KeyWithoutTypingJobWorksAloneWithoutAWarning(int key, string token)
    {
        Assert.Null(ShortcutRules.Validate(token, allowModifiersOnly: true));
        Assert.Null(ShortcutRules.Validate(token, allowModifiersOnly: false));
        Assert.Null(ShortcutRules.LoneKeyWarning(token));
        var bindings = new HashSet<string> { ShortcutRules.Normalize(token) };
        var state = new HybridHotkeyState();
        Assert.Equal(HybridHotkeyAction.Start, state.Key(key, true, 0, bindings));
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(key, false, HybridHotkeyState.HoldMilliseconds, bindings, recording: true));
    }

    [Theory]
    [InlineData(0x7C, false, true)]
    [InlineData(0x7F, false, true)]
    [InlineData(0x80, false, true)]
    [InlineData(0x87, false, true)]
    [InlineData(0x4B, true, true)]
    [InlineData(0x0D, true, true)]
    // These operate the shortcut editor: confirm, cancel, move to the buttons.
    [InlineData(0x0D, false, false)]
    [InlineData(0x1B, false, false)]
    [InlineData(0x1B, true, false)]
    [InlineData(0x09, true, false)]
    // Modifiers and mouse buttons arrive through their own events; VK_PACKET carries text, not a key.
    [InlineData(0xA2, false, false)]
    [InlineData(0x5B, false, false)]
    [InlineData(0x05, false, false)]
    [InlineData(0xE7, false, false)]
    [InlineData(0xE5, true, false)]
    public void HookPassesOnlyMainKeysToTheRecorder(int key, bool withModifiers, bool recorded) =>
        Assert.Equal(recorded, ShortcutKeys.RecordsFromHook(key, withModifiers));

    [Fact]
    public void EveryFunctionKeyWorksAloneFromTheHook()
    {
        for (var key = 0x70; key <= 0x87; key++)
        {
            Assert.True(ShortcutKeys.RecordsFromHook(key, withModifiers: false));
            var token = ShortcutKeys.Token(key);
            Assert.Null(ShortcutRules.Validate(token, allowModifiersOnly: false));
            Assert.Equal(HybridHotkeyAction.Start, new HybridHotkeyState().Key(key, true, 0, new HashSet<string> { ShortcutRules.Normalize(token) }));
        }
    }

    [Theory]
    [InlineData("A")]
    [InlineData("5")]
    [InlineData("Space")]
    [InlineData("Backspace")]
    [InlineData("Delete")]
    [InlineData("Home")]
    [InlineData("Up")]
    [InlineData("Comma")]
    [InlineData("Num1")]
    [InlineData("NumAdd")]
    [InlineData("VK232")]
    public void KeyThatTypesWorksAloneWithAWarning(string token)
    {
        Assert.Null(ShortcutRules.Validate(token, allowModifiersOnly: true));
        Assert.Null(ShortcutRules.Validate(token, allowModifiersOnly: false));
        Assert.Contains("no longer types", ShortcutRules.LoneKeyWarning(token));
        Assert.Null(ShortcutRules.LoneKeyWarning("Ctrl+" + token));
    }

    [Theory]
    [InlineData("CapsLock")]
    [InlineData("NumLock")]
    [InlineData("ScrollLock")]
    [InlineData("Apps")]
    [InlineData("PrintScreen")]
    [InlineData("Sleep")]
    public void KeyThatKeepsItsJobWorksAloneWithAWarning(string token)
    {
        Assert.Null(ShortcutRules.Validate(token, allowModifiersOnly: false));
        Assert.Contains("still does its usual job", ShortcutRules.LoneKeyWarning(token));
        Assert.Null(ShortcutRules.LoneKeyWarning("Ctrl+" + token));
    }

    [Theory]
    [InlineData("Esc")]
    [InlineData("Tab")]
    [InlineData("Enter")]
    public void KeyThatOperatesTheEditorNeedsAModifier(string token)
    {
        Assert.NotNull(ShortcutRules.Validate(token, allowModifiersOnly: true));
        Assert.Null(ShortcutRules.Validate("Ctrl+" + token, allowModifiersOnly: true));
    }

    [Theory]
    [InlineData("VK229")]
    [InlineData("VK231")]
    [InlineData("Ctrl+VK231")]
    public void TextInputCodesAreNoShortcut(string candidate) =>
        Assert.NotNull(ShortcutRules.Validate(candidate, allowModifiersOnly: true));

    [Fact]
    public void LetterShortcutIgnoresCapitalsAndOtherChords()
    {
        var bindings = new HashSet<string> { "A" };
        var state = new HybridHotkeyState();
        Assert.Null(state.Key(0xA0, true, 0, bindings));
        Assert.Null(state.Key('A', true, 0, bindings));
        Assert.Null(state.Key('A', false, 0, bindings));
        Assert.Null(state.Key(0xA0, false, 0, bindings));
        Assert.Equal(HybridHotkeyAction.Start, state.Key('A', true, 0, bindings));
    }

    [Fact]
    public void CopyAndPasteWithInsertDoNotStartAnInsertShortcut()
    {
        var bindings = new HashSet<string> { "INSERT" };
        var state = new HybridHotkeyState();
        Assert.Null(state.Key(0xA2, true, 0, bindings));
        Assert.Null(state.Key(0x2D, true, 0, bindings));
        Assert.Null(state.Key(0x2D, false, 0, bindings));
        Assert.Null(state.Key(0xA2, false, 0, bindings));
        Assert.Null(state.Key(0xA0, true, 0, bindings));
        Assert.Null(state.Key(0x2D, true, 0, bindings));
    }

    [Theory]
    [InlineData("Ctrl+220", "CTRL+\\")]
    [InlineData("Ctrl+VK220", "CTRL+\\")]
    [InlineData("Ctrl+Snapshot", "CTRL+PRINTSCREEN")]
    [InlineData("Ctrl+Escape", "CTRL+ESC")]
    [InlineData("Ctrl+GoBack", "CTRL+BROWSERBACK")]
    [InlineData("Ctrl+BrowserBack", "CTRL+BROWSERBACK")]
    [InlineData("Ctrl+VolumeMute", "CTRL+VOLUMEMUTE")]
    [InlineData("Ctrl+MediaPlayPause", "CTRL+MEDIAPLAYPAUSE")]
    [InlineData("Ctrl+Sleep", "CTRL+SLEEP")]
    [InlineData("Ctrl+Convert", "CTRL+VK28")]
    [InlineData("Ctrl+NumberPad1", "CTRL+NUM1")]
    [InlineData("control+shift+a", "CTRL+SHIFT+A")]
    public void StoredValuesFromEarlierBuildsMatchTheHookChord(string stored, string normalized) =>
        Assert.Equal(normalized, ShortcutRules.Normalize(stored));

    [Fact]
    public void StoredNumericKeyIsShownAsItsKey() => Assert.Equal("\\", ShortcutKeys.Label("220"));

    [Fact]
    public void PunctuationKeysShowTheCharacterOfTheActiveLayout()
    {
        // German layout: OEM_102 types "<", OEM_5 the dead key "^", OEM_1 "ü".
        var german = new Dictionary<int, char> { [0xE2] = '<', [0xDC] = '^', [0xBA] = 'ü', ['Z'] = 'z' };
        char? Layout(int key) => german.TryGetValue(key, out var character) ? character : null;
        Assert.Equal("Ctrl + <", ShortcutKeys.Display("CTRL+OEM102", Layout));
        Assert.Equal("Ctrl + ^", ShortcutKeys.Display("Ctrl+220", Layout));
        Assert.Equal("Ü", ShortcutKeys.Label(";", Layout));
        Assert.Equal("Z", ShortcutKeys.Label("Z", Layout));
        Assert.Equal("Space", ShortcutKeys.Label("SPACE", Layout));
        Assert.Equal("Oem102", ShortcutKeys.Label("OEM102"));
    }

    [Theory]
    [InlineData("Home", "Home")]
    [InlineData("Pause", "Pause")]
    [InlineData("PageUp", "Page Up")]
    [InlineData("Delete", "Del")]
    [InlineData("Left", "←")]
    [InlineData("Num7", "Num 7")]
    [InlineData("NumMultiply", "Num *")]
    [InlineData("VolumeMute", "Mute")]
    [InlineData("Comma", ",")]
    [InlineData("F5", "F5")]
    [InlineData("Enter", "Enter")]
    public void NamedKeysShowTheNameOnTheKey(string token, string label) => Assert.Equal(label, ShortcutKeys.Label(token));

    [Theory]
    [InlineData("Ctrl+Alt+S", "ś")]
    [InlineData("Alt+Ctrl+Shift+S", "Ś")]
    [InlineData("Ctrl+Alt+Comma", "<")]
    [InlineData("Ctrl+Alt+A", null)]
    [InlineData("Ctrl+S", null)]
    [InlineData("Alt+Shift+S", null)]
    [InlineData("Ctrl+Alt+Win+S", null)]
    [InlineData("Ctrl+Alt", null)]
    public void CtrlAltShortcutsMustNotSwallowAltGrCharacters(string candidate, string? typed)
    {
        // Polish programmer's layout for S, Czech for the comma key.
        char? Layout(int key, bool shift) => key switch { 'S' => shift ? 'Ś' : 'ś', 0xBC when !shift => '<', _ => null };
        var error = ShortcutRules.AltGrConflict(candidate, Layout);
        if (typed is null) Assert.Null(error);
        else Assert.Contains($"\"{typed}\"", error);
    }

    [Theory]
    [InlineData("Shift+Win+S", "takes screenshots")]
    [InlineData("Win+Shift+S", "takes screenshots")]
    [InlineData("Win+PrintScreen", "takes screenshots")]
    [InlineData("Win+L", "uses this combination")]
    [InlineData("Win+V", "uses this combination")]
    [InlineData("Win+1", "uses this combination")]
    [InlineData("Win+Comma", "uses this combination")]
    [InlineData("Win+Space", "uses this combination")]
    [InlineData("Ctrl+Win+Left", "uses this combination")]
    [InlineData("Ctrl+Win+F4", "uses this combination")]
    [InlineData("Win+Alt+K", "uses this combination")]
    [InlineData("Ctrl+Shift+Win+B", "uses this combination")]
    [InlineData("Ctrl+Shift+Esc", "uses this combination")]
    [InlineData("Alt+Shift+Tab", "uses this combination")]
    [InlineData("Ctrl+Win", null)]
    [InlineData("Shift+Win", null)]
    [InlineData("Ctrl+Shift", null)]
    [InlineData("Win+F9", null)]
    [InlineData("Ctrl+Win+H", null)]
    [InlineData("Ctrl+Alt+Win+S", null)]
    [InlineData("Ctrl+Shift+S", null)]
    [InlineData("Alt+Space", null)]
    [InlineData("F9", null)]
    [InlineData("Win+MouseBack", null)]
    public void CombinationsOfWindowsAreRefusedOnlyWhileRecording(string candidate, string? reason)
    {
        var error = ShortcutRules.WindowsConflict(candidate);
        if (reason is null) Assert.Null(error);
        else Assert.Contains(reason, error);
        // A shortcut saved earlier is still valid.
        Assert.Null(ShortcutRules.Validate(candidate, allowModifiersOnly: true));
    }

    [Theory]
    [InlineData("Ctrl+Shift", "SHIFT+Control", true)]
    [InlineData("", "", true)]
    [InlineData("F3,Ctrl+Alt+D", "F3", false)]
    [InlineData("F3", "", false)]
    public void RestoringIsOfferedOnlyWhenItChangesSomething(string current, string standard, bool same) =>
        Assert.Equal(same, ShortcutRules.Same(ShortcutRules.Split(current), ShortcutRules.Split(standard)));

    [Theory]
    [InlineData("Ctrl+Foo")]
    [InlineData("Ctrl+VK0")]
    [InlineData("Ctrl+300")]
    public void UnknownKeysAreRejected(string candidate) =>
        Assert.NotNull(ShortcutRules.Validate(candidate, allowModifiersOnly: true));

    [Theory]
    [InlineData(0x41, "text")]
    [InlineData(0x35, "text")]
    [InlineData(0x20, "text")]
    [InlineData(0xBE, "text")]
    [InlineData(0x65, "text")]
    [InlineData(0xE7, "text")]
    [InlineData(0x92, "text")]
    [InlineData(0xC1, "text")]
    [InlineData(0xC2, "text")]
    [InlineData(0xE9, "text")]
    [InlineData(0x2D, "vk-2D")]
    [InlineData(0x0D, "vk-0D")]
    [InlineData(0x90, "vk-90")]
    [InlineData(0xFF, "vk-FF")]
    [InlineData(0xAF, "vk-AF")]
    [InlineData(0x7C, "vk-7C")]
    public void DiagnosticKindNeverNamesTextKeys(int key, string kind) => Assert.Equal(kind, ShortcutKeys.DiagnosticKind(key));
}

// Changes the language of the whole process, so it runs alone.
[Collection(TypeWhisper.Presentation.Tests.ModelDownloadRequirementLanguageCollection.Name)]
public class ShortcutKeyLanguageTests
{
    [Fact]
    public void KeyNamesFollowTheLanguageAndTheStoredShortcutDoesNot()
    {
        var (language, culture, usual) = (Loc.Language, CultureInfo.CurrentUICulture, CultureInfo.DefaultThreadCurrentUICulture);
        try
        {
            foreach (var (code, shown) in new[] { ("de", "Strg + Umschalt + Leertaste"), ("ja", "Ctrl + Shift + スペース"), ("ru", "Ctrl + Shift + Пробел"), ("zh-Hans", "Ctrl + Shift + 空格") })
            {
                Loc.Use(code);
                Assert.Equal(shown, ShortcutKeys.Display("Ctrl+Shift+Space"));
                Assert.Equal("Space", ShortcutKeys.Token(0x20));
                Assert.Equal("CTRL+SHIFT+SPACE", ShortcutRules.Normalize("Ctrl+Shift+Space"));
            }
            Loc.Use("de");
            Assert.Equal(["Pos1", "Ende", "Entf", "Einfg", "Bild auf", "Pause", "Druck", "Num ,"],
                new[] { "Home", "End", "Delete", "Insert", "PageUp", "Pause", "PrintScreen", "NumDecimal" }.Select(token => ShortcutKeys.Label(token)));
        }
        finally { Loc.Use(language); CultureInfo.CurrentUICulture = culture; CultureInfo.DefaultThreadCurrentUICulture = usual; }
    }
}
