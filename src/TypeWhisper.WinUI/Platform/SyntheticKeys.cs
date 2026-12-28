namespace TypeWhisper.WinUI.Platform;

// Builds the keys TypeWhisper sends itself (paste, copy, Enter) the way a real keyboard reports them.
// Flutter reads the physical key from the scan code. Without one, Ctrl and V look like the same key,
// Flutter releases Ctrl before V, and the app receives a plain "v" instead of a paste.
internal readonly struct SyntheticKeys(uint targetThread)
{
    // The target's own layout, so the scan codes match what its keyboard would send.
    // Thread 0 (target gone) falls back to this thread's layout.
    private readonly IntPtr _layout = NativeMethods.GetKeyboardLayout(targetThread);

    /// <summary>Presses the keys in this order and releases them in reverse. Send the result right away: from now on
    /// these presses count as TypeWhisper's own.</summary>
    internal NativeMethods.Input[] Press(params IReadOnlyList<ushort> chord)
    {
        var inputs = new NativeMethods.Input[chord.Count * 2];
        var modifiers = HeldModifiers();
        for (var index = 0; index < chord.Count; index++)
        {
            var key = chord[index];
            if (OwnKeyboardInput.Modifier(key) is not 0 and var modifier) modifiers |= modifier;
            else OwnKeyboardInput.Sending(key, modifiers, InputEventTiming.Now);
            inputs[index] = Down(key);
            inputs[^(index + 1)] = Up(key);
        }
        return inputs;
    }

    /// <summary>The modifiers the user holds. Windows adds them to the keys TypeWhisper sends.</summary>
    internal static uint HeldModifiers()
    {
        uint held = 0;
        foreach (var key in (ReadOnlySpan<int>)[0x10, 0x11, 0x12, 0x5B, 0x5C])
            if ((NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0) held |= OwnKeyboardInput.Modifier(key);
        return held;
    }

    internal NativeMethods.Input Down(ushort key) => Create(key, 0);
    internal NativeMethods.Input Up(ushort key) => Create(key, NativeMethods.KEYEVENTF_KEYUP);

    private NativeMethods.Input Create(ushort key, uint flags)
    {
        var scan = NativeMethods.MapVirtualKeyEx(key, NativeMethods.MAPVK_VK_TO_VSC_EX, _layout);
        // Extended keys come back with an 0xE0 prefix, which SendInput takes as a flag instead.
        if ((scan & 0xFF00) == 0xE000) flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
        return new()
        {
            Type = NativeMethods.INPUT_KEYBOARD,
            Data = new() { Keyboard = new() { Key = key, Scan = (ushort)(scan & 0xFF), Flags = flags, Extra = OwnKeyboardInput.Marker } }
        };
    }
}
