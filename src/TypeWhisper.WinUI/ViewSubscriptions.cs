using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// Own external event subscriptions only while the view is in the visual tree.
internal static class ViewSubscriptions
{
    internal static void Attach(FrameworkElement view, Action subscribe, Action unsubscribe)
    {
        var attachment = new TypeWhisper.Presentation.ViewAttachment(() => view.IsLoaded, subscribe, unsubscribe);
        view.Loaded += (_, _) => attachment.OnLoaded();
        view.Unloaded += (_, _) => attachment.OnUnloaded();
        if (view.IsLoaded) attachment.OnLoaded();
    }

    // Whether the view is in the visual tree and neither it nor an ancestor is collapsed. Settings keeps its
    // hidden pages in the tree, so a loaded view is not necessarily shown.
    internal static bool IsShown(FrameworkElement view)
    {
        if (!view.IsLoaded) return false;
        for (DependencyObject? element = view; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }
}
