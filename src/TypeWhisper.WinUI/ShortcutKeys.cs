namespace TypeWhisper.WinUI;

// One key vocabulary for the shortcut recorder, the dictation hook and RegisterHotKey.
// Tokens follow the 1.0 hotkey map so imported shortcuts keep matching.
internal static class ShortcutKeys
{
    private static readonly (string Token, int Key)[] Named =
    [
        ("Space", 0x20), ("Enter", 0x0D), ("Backspace", 0x08), ("Tab", 0x09), ("Esc", 0x1B),
        ("Delete", 0x2E), ("Insert", 0x2D), ("Home", 0x24), ("End", 0x23), ("PageUp", 0x21), ("PageDown", 0x22),
        ("Up", 0x26), ("Down", 0x28), ("Left", 0x25), ("Right", 0x27),
        ("PrintScreen", 0x2C), ("Pause", 0x13), ("ScrollLock", 0x91), ("CapsLock", 0x14), ("NumLock", 0x90), ("Apps", 0x5D), ("Sleep", 0x5F),
        ("NumMultiply", 0x6A), ("NumAdd", 0x6B), ("NumSeparator", 0x6C), ("NumSubtract", 0x6D), ("NumDecimal", 0x6E), ("NumDivide", 0x6F),
        ("BrowserBack", 0xA6), ("BrowserForward", 0xA7), ("BrowserRefresh", 0xA8), ("BrowserStop", 0xA9), ("BrowserSearch", 0xAA), ("BrowserFavorites", 0xAB), ("BrowserHome", 0xAC),
        ("VolumeMute", 0xAD), ("VolumeDown", 0xAE), ("VolumeUp", 0xAF), ("MediaNext", 0xB0), ("MediaPrevious", 0xB1), ("MediaStop", 0xB2), ("MediaPlayPause", 0xB3),
        ("LaunchMail", 0xB4), ("MediaSelect", 0xB5), ("LaunchApp1", 0xB6), ("LaunchApp2", 0xB7),
        ("`", 0xC0), ("-", 0xBD), ("=", 0xBB), ("[", 0xDB), ("]", 0xDD), (";", 0xBA), ("'", 0xDE),
        // A literal comma would split the stored shortcut list.
        ("Comma", 0xBC), (".", 0xBE), ("/", 0xBF), ("\\", 0xDC), ("Oem8", 0xDF), ("Oem102", 0xE2),
        // Mouse buttons use their virtual-key codes. The left and right buttons are never shortcuts.
        ("MouseMiddle", 0x04), ("MouseBack", 0x05), ("MouseForward", 0x06)
    ];
    private static readonly Dictionary<int, string> TokensByKey = Named.ToDictionary(item => item.Key, item => item.Token);
    private static readonly Dictionary<string, int> KeysByToken = Named
        // Windows.System.VirtualKey names, which earlier 1.1 Daily builds stored and registered.
        .Concat<(string Token, int Key)>([("Cancel", 0x03), ("Back", 0x08), ("Clear", 0x0C), ("Return", 0x0D), ("CapitalLock", 0x14),
            ("Kana", 0x15), ("Hangul", 0x15), ("Hanja", 0x19), ("Kanji", 0x19), ("Escape", 0x1B), ("Help", 0x2F),
            ("Application", 0x5D), ("NumberKeyLock", 0x90), ("Scroll", 0x91)])
        .Concat(Run(0x16, "ImeOn", "Junja", "Final", "", "ImeOff", "", "Convert", "NonConvert", "Accept", "ModeChange"))
        .Concat(Run(0x29, "Select", "Print", "Execute", "Snapshot"))
        .Concat(Run(0x6A, "Multiply", "Add", "Separator", "Subtract", "Decimal", "Divide"))
        .Concat(Run(0x88, "NavigationView", "NavigationMenu", "NavigationUp", "NavigationDown", "NavigationLeft", "NavigationRight", "NavigationAccept", "NavigationCancel"))
        .Concat(Run(0xA6, "GoBack", "GoForward", "Refresh", "Stop", "Search", "Favorites", "GoHome"))
        .Concat(Run(0xC3, "GamepadA", "GamepadB", "GamepadX", "GamepadY", "GamepadRightShoulder", "GamepadLeftShoulder", "GamepadLeftTrigger", "GamepadRightTrigger",
            "GamepadDPadUp", "GamepadDPadDown", "GamepadDPadLeft", "GamepadDPadRight", "GamepadMenu", "GamepadView", "GamepadLeftThumbstickButton", "GamepadRightThumbstickButton",
            "GamepadLeftThumbstickUp", "GamepadLeftThumbstickDown", "GamepadLeftThumbstickRight", "GamepadLeftThumbstickLeft",
            "GamepadRightThumbstickUp", "GamepadRightThumbstickDown", "GamepadRightThumbstickRight", "GamepadRightThumbstickLeft"))
        .Concat<(string Token, int Key)>(Enumerable.Range(0, 10).SelectMany(digit => new[] { ($"Number{digit}", 0x30 + digit), ($"NumberPad{digit}", 0x60 + digit) }))
        .ToDictionary(item => item.Token, item => item.Key, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<(string Token, int Key)> Run(int first, params string[] names) =>
        names.Select((name, index) => (name, first + index)).Where(item => item.name.Length > 0);

    internal static string Token(int key) => key switch
    {
        >= 'A' and <= 'Z' or >= '0' and <= '9' => ((char)key).ToString(),
        >= 0x70 and <= 0x87 => $"F{key - 0x6F}",
        >= 0x60 and <= 0x69 => $"Num{key - 0x60}",
        _ => TokensByKey.GetValueOrDefault(key, $"VK{key}")
    };

    // Also accepts raw virtual-key numbers ("220", "VK220"), which earlier 1.1 Daily builds stored for unnamed keys.
    internal static bool TryParse(string token, out int key)
    {
        key = 0;
        if (string.IsNullOrWhiteSpace(token)) return false;
        if (KeysByToken.TryGetValue(token, out key)) return true;
        if (token.Length == 1 && char.ToUpperInvariant(token[0]) is var single and (>= 'A' and <= 'Z' or >= '0' and <= '9'))
        { key = single; return true; }
        if (token.Length is 2 or 3 && token[0] is 'F' or 'f' && int.TryParse(token.AsSpan(1), out var function) && function is >= 1 and <= 24)
        { key = 0x6F + function; return true; }
        if (token.Length == 4 && token.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && token[3] is >= '0' and <= '9')
        { key = 0x60 + token[3] - '0'; return true; }
        var number = token.StartsWith("VK", StringComparison.OrdinalIgnoreCase) ? token.AsSpan(2) : token.AsSpan();
        if (int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out key)
            && key is >= 3 and <= 254 && !IsModifier(key)) return true;
        key = 0;
        return false;
    }

    // Punctuation keys are stored by position; show the character they type on the
    // active layout instead, e.g. "<" or "^" on a German keyboard.
    internal static string Label(string part, Func<int, char?>? layout = null) => !TryParse(part, out var key) ? ModifierLabel(part)
        : IsMouseButton(key) ? MouseLabel(key)
        : IsLayoutKey(key) && layout?.Invoke(key) is { } character ? char.ToUpperInvariant(character).ToString() : KeyLabel(key);

    // As printed on the keys of a keyboard in the user's language.
    private static string ModifierLabel(string part) => part.ToUpperInvariant() switch
    {
        "CTRL" or "CONTROL" => Loc.T("Ctrl"),
        "SHIFT" => Loc.T("Shift"),
        "ALT" => "Alt",
        "WIN" => "Win",
        _ => part
    };

    // The stored token stays English, so a shortcut keeps working when the language changes.
    private static string KeyLabel(int key) => key switch
    {
        0x20 => Loc.T("Space"), 0x08 => Loc.T("Backspace"), 0x2E => Loc.T("Del"), 0x2D => Loc.T("Ins"),
        // In English the text of the catalog is longer than the name on the key, because the plain word means something else.
        0x24 => Short(Loc.T("Home key")), 0x23 => Short(Loc.T("End key")), 0x13 => Short(Loc.T("Pause key")), 0x5F => Short(Loc.T("Sleep key")), 0xAD => Short(Loc.T("Mute key")),
        0x21 => Loc.T("Page Up"), 0x22 => Loc.T("Page Down"), 0x26 => "↑", 0x28 => "↓", 0x25 => "←", 0x27 => "→",
        0x2C => Loc.T("Print Screen"), 0x91 => Loc.T("Scroll Lock"), 0x14 => Loc.T("Caps Lock"), 0x90 => "Num", 0x5D => Loc.T("Menu key"),
        >= 0x60 and <= 0x69 => Loc.T("Num {0}", key - 0x60), 0x6A => Loc.T("Num {0}", "*"), 0x6B => Loc.T("Num {0}", "+"), 0x6D => Loc.T("Num {0}", "-"), 0x6F => Loc.T("Num {0}", "/"),
        0x6E => Loc.T("Num {0}", System.Globalization.CultureInfo.CurrentUICulture.NumberFormat.NumberDecimalSeparator),
        0xA6 => Loc.T("Browser back"), 0xA7 => Loc.T("Browser forward"), 0xA8 => Loc.T("Browser refresh"), 0xA9 => Loc.T("Browser stop"), 0xAA => Loc.T("Browser search"),
        0xAB => Loc.T("Browser favorites"), 0xAC => Loc.T("Browser home"), 0xAE => Loc.T("Volume down"), 0xAF => Loc.T("Volume up"),
        0xB0 => Loc.T("Next track"), 0xB1 => Loc.T("Previous track"), 0xB2 => Loc.T("Stop media"), 0xB3 => Loc.T("Play/Pause"),
        0xB4 => Loc.T("Mail key"), 0xB5 => Loc.T("Media key"), 0xB6 => Loc.T("Launch key {0}", 1), 0xB7 => Loc.T("Launch key {0}", 2),
        0xBC => ",",
        _ => Token(key)
    };

    private static string Short(string label) => label.EndsWith(" key", StringComparison.Ordinal) ? label[..^4] : label;

    private static string MouseLabel(int key) => key switch
    {
        0x04 => Loc.T("Middle mouse button"),
        0x05 => Loc.T("Mouse back button"),
        _ => Loc.T("Mouse forward button")
    };

    internal static string Display(string chord, Func<int, char?>? layout = null) => string.Join(" + ",
        chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(part => Label(part, layout)));

    internal static char? LayoutCharacter(int key)
    {
        // MapVirtualKey returns ANSI characters on e.g. Cyrillic layouts, so ask for Unicode.
        // Flag 4 keeps the thread's dead-key state; a dead key (^, ´) returns -1 with its character.
        var buffer = new char[4];
        var count = ToUnicodeEx((uint)key, MapVirtualKey((uint)key, 0), new byte[256], buffer, buffer.Length, 4, GetKeyboardLayout(0));
        return count != 0 && !char.IsControl(buffer[0]) && !char.IsWhiteSpace(buffer[0]) ? buffer[0] : null;
    }

    // AltGr arrives as Ctrl+Alt, so a global Ctrl+Alt+S would swallow "ś" on a Polish keyboard.
    // Checks every installed layout, since the user can switch layouts after recording.
    internal static char? AltGrCharacter(int key, bool shift)
    {
        var state = new byte[256];
        state[0x11] = state[0x12] = state[0xA2] = state[0xA5] = 0x80;
        if (shift) state[0x10] = state[0xA0] = 0x80;
        var layouts = new IntPtr[Math.Max(GetKeyboardLayoutList(0, null), 0)];
        GetKeyboardLayoutList(layouts.Length, layouts);
        var buffer = new char[4];
        foreach (var layout in layouts)
            if (ToUnicodeEx((uint)key, MapVirtualKeyEx((uint)key, 0, layout), state, buffer, buffer.Length, 4, layout) != 0
                && !char.IsControl(buffer[0]) && buffer[0] != ' ') return buffer[0];
        return null;
    }

    private static bool IsLayoutKey(int key) => key is >= 0xBA and <= 0xC0 or >= 0xDB and <= 0xDF or 0xE2;

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint MapVirtualKeyEx(uint code, uint mapType, IntPtr layout);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetKeyboardLayoutList(int count, IntPtr[]? layouts);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint key, uint scan, byte[] state, [System.Runtime.InteropServices.Out] char[] buffer, int size, uint flags, IntPtr layout);

    // AltGr sends a synthetic left Ctrl with this scan code before right Alt.
    internal static bool IsAltGrControl(uint key, uint scan) => key == 0xA2 && scan == 0x21D;

    // For the diagnostic log: only keys that never type text keep their virtual-key code, e.g. vk-FF. They are
    // control, editing and navigation keys, Windows and menu keys, F1-F24, lock keys, modifiers, browser and media
    // keys, the OEM attention keys and 0xFF. Every other key, on any layout, is only "text".
    internal static string DiagnosticKind(int key) => key is >= 0x01 and <= 0x1F or >= 0x21 and <= 0x2F or >= 0x5B and <= 0x5F
        or >= 0x70 and <= 0x87 or 0x90 or 0x91 or >= 0xA0 and <= 0xB7 or >= 0xF6 and <= 0xFF ? $"vk-{key:X2}" : "text";

    // Middle, back (XButton1) and forward (XButton2). RegisterHotKey cannot reserve them, so a mouse hook handles them.
    internal static bool IsMouseButton(int key) => key is 0x04 or 0x05 or 0x06;

    internal static bool IsMouseChord(string chord) =>
        TryParse(chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "", out var key) && IsMouseButton(key);

    internal static bool IsModifier(int key) => key is 0x10 or 0x11 or 0x12 or >= 0xA0 and <= 0xA5 or 0x5B or 0x5C;

    // Codes that stand for text instead of a key: an input method hides the pressed key behind VK_PROCESSKEY,
    // and VK_PACKET carries a character sent by another program.
    internal static bool IsTextInput(int key) => key is 0xE5 or 0xE7;

    // Keys the shortcut recorder takes from the keyboard hook. Esc, Tab and a bare Enter operate the editor, and
    // modifiers and mouse buttons have their own events.
    internal static bool RecordsFromHook(int key, bool withModifiers) =>
        key is not (0x1B or 0x09) && (key != 0x0D || withModifiers) && !IsModifier(key) && !IsMouseButton(key) && !IsTextInput(key);

    // Esc, Tab and Enter operate the shortcut editor. Esc also cancels a dictation and Enter submits it.
    // Every other key may be a shortcut without a modifier.
    internal static bool NeedsModifier(int key) => key is 0x1B or 0x09 or 0x0D;

    // Keys that cost nothing as a shortcut without a modifier: F1-F24, Insert, Pause and the browser, volume,
    // media and launch keys. They don't type or edit text, and RegisterHotKey swallows their press.
    // The middle and side mouse buttons don't type either. The editor warns about every other key.
    internal static bool FreeAlone(int key) => key is >= 0x70 and <= 0x87 or 0x2D or 0x13 or >= 0xA6 and <= 0xB7 || IsMouseButton(key);

    // Keys that do their own job as well when they are a shortcut: lock keys still toggle their state, apps open
    // the context menu when the menu key is released (RegisterHotKey lets that through), and Windows uses
    // Print Screen and Sleep itself.
    internal static bool KeepsItsJob(int key) => key is 0x14 or 0x90 or 0x91 or 0x5D or 0x2C or 0x5F;
}
