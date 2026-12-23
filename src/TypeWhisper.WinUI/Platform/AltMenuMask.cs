using System.Runtime.InteropServices;

namespace TypeWhisper.WinUI.Platform;

// Alt pressed and released without another key opens the menu of the app in front. Electron apps that hide their
// menu bar, such as Element, also count the Alt of a shortcut that way when it is released first: the menu bar takes
// the focus and the Ctrl+V that follows a dictation goes there instead of into the text field (#861).
// A key without a function or character while Alt is held tells the app that this Alt belongs to a shortcut.
internal static class AltMenuMask
{
    // Unassigned in Windows; other shortcut tools use it for the same purpose.
    private const ushort UnassignedKey = 0xE8;
    private const int Alt = 0x12;

    /// <summary>For a registered shortcut, whose message can arrive after its keys were released.</summary>
    internal static void SendIfHeld(string chord)
    {
        if (ShortcutRules.UsesAlt(chord) && (NativeMethods.GetAsyncKeyState(Alt) & 0x8000) != 0) Send();
    }

    /// <summary>Must be sent while the app sees Alt as held. Marked as TypeWhisper's own input, so its shortcut hooks
    /// skip it.</summary>
    internal static void Send()
    {
        var keys = new SyntheticKeys(0);
        NativeMethods.Input[] inputs = [keys.Down(UnassignedKey), keys.Up(UnassignedKey)];
        NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.Input>());
    }
}
