using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace TypeWhisper.WinUI.Platform;

// Whether an element of another app lies in a given top-level window. Focus can lag behind a foreground change, so
// this is checked before a field is read or written.
internal static class AutomationElementWindow
{
    private const int NativeWindowHandleProperty = 30020;

    internal static bool Contains(IUIAutomation2 automation, IUIAutomationElement element, IntPtr window)
    {
        if (window == IntPtr.Zero) return false;
        // One call into the other app finds the closest element with a window of its own, however deep the field is
        // nested. Asking level by level takes two calls each, which adds up in web pages right before the paste.
        var closest = ClosestWindow(automation, element);
        if (closest != IntPtr.Zero && (closest == window || NativeMethods.GetAncestor(closest, NativeMethods.GA_ROOT) == window)) return true;
        // UI Automation can place a separate window, such as a popup, below the window that owns it.
        return HasParent(automation, element, window);
    }

    private static IntPtr ClosestWindow(IUIAutomation2 automation, IUIAutomationElement element)
    {
        IUIAutomationCondition? without = null, with = null;
        IUIAutomationTreeWalker? walker = null;
        IUIAutomationCacheRequest? handle = null;
        IUIAutomationElement? closest = null;
        try
        {
            without = automation.CreatePropertyCondition(NativeWindowHandleProperty, 0);
            with = automation.CreateNotCondition(without);
            walker = automation.CreateTreeWalker(with);
            handle = automation.CreateCacheRequest();
            handle.AddProperty(NativeWindowHandleProperty);
            closest = walker.NormalizeElementBuildCache(element, handle);
            return closest is null ? IntPtr.Zero : (IntPtr)closest.CachedNativeWindowHandle;
        }
        finally { Release(closest); Release(handle); Release(walker); Release(with); Release(without); }
    }

    private static bool HasParent(IUIAutomation2 automation, IUIAutomationElement element, IntPtr window)
    {
        var walker = automation.RawViewWalker;
        IUIAutomationElement? parent = null;
        try
        {
            var current = element;
            for (var depth = 0; depth < 64; depth++)
            {
                if ((IntPtr)current.CurrentNativeWindowHandle == window) return true;
                var next = walker.GetParentElement(current); Release(parent); parent = next;
                if (next is null) return false;
                current = next;
            }
            return false;
        }
        finally { Release(parent); Release(walker); }
    }

    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
}
