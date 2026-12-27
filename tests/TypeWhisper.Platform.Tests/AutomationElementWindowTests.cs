using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.Platform.Tests;

// Real windows and the real UI Automation client: a wrong answer would read or write a field of another window.
public sealed partial class AutomationElementWindowTests : IDisposable
{
    private const uint WS_POPUP = 0x80000000, WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WM_QUIT = 0x12;
    private readonly IUIAutomation2 _automation = (IUIAutomation2)new CUIAutomation8();
    private readonly Thread _thread;
    private uint _threadId;
    private IntPtr _window, _nestedField, _other, _ownedPopup, _popupField;

    public AutomationElementWindowTests()
    {
        _automation.ConnectionTimeout = 5000; _automation.TransactionTimeout = 5000;
        using var ready = new ManualResetEventSlim();
        Exception? failure = null;
        // UI Automation asks the thread that owns a window, so the windows need one that handles messages.
        _thread = new(() =>
        {
            try
            {
                _threadId = GetCurrentThreadId();
                _window = Create("STATIC", WS_POPUP | WS_VISIBLE, 0);
                var parent = _window;
                for (var level = 0; level < 5; level++) parent = Create("STATIC", WS_CHILD | WS_VISIBLE, parent);
                _nestedField = Create("EDIT", WS_CHILD | WS_VISIBLE, parent);
                _other = Create("STATIC", WS_POPUP | WS_VISIBLE, 0);
                _ownedPopup = Create("STATIC", WS_POPUP | WS_VISIBLE, _window);
                _popupField = Create("EDIT", WS_CHILD | WS_VISIBLE, _ownedPopup);
            }
            catch (Exception ex) { failure = ex; }
            finally { ready.Set(); }
            while (failure is null && GetMessageW(out var message, 0, 0, 0) > 0) DispatchMessageW(in message);
            foreach (var window in new[] { _ownedPopup, _other, _window }) if (window != 0) DestroyWindow(window);
        }) { IsBackground = true };
        _thread.Start();
        Assert.True(ready.Wait(TimeSpan.FromSeconds(30)));
        if (failure is not null) throw failure;
    }

    [Fact]
    public void NestedFieldBelongsToItsTopLevelWindowOnly()
    {
        var field = _automation.ElementFromHandle(_nestedField);
        Assert.True(AutomationElementWindow.Contains(_automation, field, _window));
        Assert.False(AutomationElementWindow.Contains(_automation, field, _other));
        Assert.False(AutomationElementWindow.Contains(_automation, field, _ownedPopup));
    }

    [Fact]
    public void WindowContainsItself() =>
        Assert.True(AutomationElementWindow.Contains(_automation, _automation.ElementFromHandle(_window), _window));

    [Fact]
    public void FieldOfAnOwnedPopupBelongsToThePopupAndNotToAnotherWindow()
    {
        var field = _automation.ElementFromHandle(_popupField);
        Assert.True(AutomationElementWindow.Contains(_automation, field, _ownedPopup));
        Assert.False(AutomationElementWindow.Contains(_automation, field, _other));
    }

    [Fact]
    public void NoWindowContainsNothing() =>
        Assert.False(AutomationElementWindow.Contains(_automation, _automation.ElementFromHandle(_nestedField), IntPtr.Zero));

    public void Dispose()
    {
        PostThreadMessageW(_threadId, WM_QUIT, 0, 0);
        Assert.True(_thread.Join(TimeSpan.FromSeconds(30)));
    }

    private static IntPtr Create(string className, uint style, IntPtr parent)
    {
        var window = CreateWindowExW(0, className, "", style, 0, 0, 200, 100, parent, 0, 0, 0);
        return window != 0 ? window : throw new System.ComponentModel.Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public IntPtr Window; public uint Id; public nuint W; public nint L; public uint Time; public int X, Y; }

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowExW(uint extendedStyle, string className, string name, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out Message message, IntPtr window, uint first, uint last);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(in Message message);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint thread, uint message, nuint w, nint l);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
}
