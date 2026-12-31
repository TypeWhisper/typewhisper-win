using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// Both pointer and keyboard context requests use the same current action state.
internal static class EntryActionMenu
{
    internal sealed record Action(string Label, System.Action Invoke, bool Enabled = true)
    {
        /// <summary>Opens these in a menu of their own instead.</summary>
        internal IReadOnlyList<Action>? Choices { get; init; }
        /// <summary>Said beside a choice, such as where a model runs.</summary>
        internal string? Hint { get; init; }
        /// <summary>Says something instead of doing something, at the end of the menu.</summary>
        internal bool Information { get; init; }
        /// <summary>Marks a choice as the one in use.</summary>
        internal bool Chosen { get; init; }
    }

    internal static void Attach(FrameworkElement surface, Func<IEnumerable<Action>> actions)
    {
        MenuFlyout? openMenu = null;
        bool Show(DependencyObject? source, global::Windows.Foundation.Point? point)
        {
            if (openMenu is not null) return true;
            ListViewItem? row = null;
            var preserveNativeMenu = false;
            for (var node = source; node is not null && node != surface; node = VisualTreeHelper.GetParent(node))
            {
                if (node is ListViewItem item) { row = item; break; }
                if (node is TextBox or PasswordBox or RichEditBox ||
                    node is TextBlock { IsTextSelectionEnabled: true } ||
                    node is Button or Border && node.ReadLocalValue(FrameworkElement.ContextFlyoutProperty) is MenuFlyout)
                    preserveNativeMenu = true;
            }
            if (row is null && preserveNativeMenu) return false;
            if (row is not null && ItemsControl.ItemsControlFromItemContainer(row) is ListView list)
            {
                if (!row.IsSelected)
                {
                    if (list.SelectionMode == ListViewSelectionMode.Single)
                        list.SelectedItem = list.ItemFromContainer(row);
                    else if (list.SelectionMode != ListViewSelectionMode.None)
                    {
                        list.SelectedItems.Clear();
                        list.SelectedItems.Add(list.ItemFromContainer(row));
                    }
                }
                row.Focus(FocusState.Programmatic);
            }
            var menu = Create(actions());
            if (menu.Items.Count == 0) return false;
            openMenu = menu;
            menu.Closed += (_, _) => openMenu = null;
            if (point is { } location)
                menu.ShowAt(surface, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = location });
            else menu.ShowAt(row ?? surface);
            return true;
        }
        surface.AddHandler(UIElement.PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, e) =>
        {
            var point = e.GetCurrentPoint(surface);
            if (point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased &&
                Show(e.OriginalSource as DependencyObject, point.Position)) e.Handled = true;
        }), handledEventsToo: true);
        surface.IsRightTapEnabled = true;
        surface.AddHandler(UIElement.RightTappedEvent, new Microsoft.UI.Xaml.Input.RightTappedEventHandler((_, e) =>
        {
            if (Show(e.OriginalSource as DependencyObject, e.GetPosition(surface))) e.Handled = true;
        }), handledEventsToo: true);
        surface.ContextRequested += (_, e) =>
        {
            if (!e.Handled && Show(e.OriginalSource as DependencyObject, e.TryGetPosition(surface, out var point) ? point : null))
                e.Handled = true;
        };
        surface.KeyDown += (_, e) =>
        {
            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Shift)
                .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
            if (!e.Handled && (e.Key == global::Windows.System.VirtualKey.Application ||
                e.Key == global::Windows.System.VirtualKey.F10 && shift))
                e.Handled = Show(Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(surface.XamlRoot) as DependencyObject, null);
        };
    }

    internal static MenuFlyout Create(IEnumerable<Action> actions)
    {
        var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, Application.Current.Resources["ElevatedBrush"]));
        presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, Application.Current.Resources["HairlineBrush"]));
        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(6)));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 280d));
        var menu = new MenuFlyout { MenuFlyoutPresenterStyle = presenterStyle };
        Fill(menu, actions);
        return menu;
    }

    /// <summary>
    /// One menu for all rows of a list. It asks for the actions of the row it opens on, so a long list does not carry
    /// a menu per row.
    /// </summary>
    internal static MenuFlyout Shared(Func<FrameworkElement, IEnumerable<Action>> actions)
    {
        // A menu without any item never opens and would not ask.
        var menu = Create([new("", () => { })]);
        menu.Opening += (_, _) => { if (menu.Target is { } row) { menu.Items.Clear(); Fill(menu, actions(row)); } };
        return menu;
    }

    /// <summary>Gives a menu that is about to open the actions of this moment.</summary>
    internal static void Refill(MenuFlyout menu, IEnumerable<Action> actions) { menu.Items.Clear(); Fill(menu, actions); }

    private static void Fill(MenuFlyout menu, IEnumerable<Action> actions)
    {
        foreach (var action in actions)
        {
            var parts = action.Label.Split(" · ", 2, StringSplitOptions.TrimEntries);
            var label = parts[0];
            // Separator and icon follow the English wording, whatever language the label is shown in.
            var english = Loc.English(action.Label);
            if (english == action.Label) english = Loc.English(label);
            if (menu.Items.Count > 0 && (action.Information || english.StartsWith("Delete", StringComparison.Ordinal)))
                menu.Items.Add(new MenuFlyoutSeparator());
            var glyph = english switch
            {
                _ when action.Information => "\uE946",
                "Disable" => "\uE7E8",
                var text when text.StartsWith("Uninstall", StringComparison.Ordinal) => "\uE74D",
                var text when text.StartsWith("Set shortcut", StringComparison.Ordinal) => "\uE765",
                var text when text.StartsWith("Copy", StringComparison.Ordinal) => "\uE8C8",
                var text when text.StartsWith("Edit", StringComparison.Ordinal) => "\uE70F",
                var text when text.StartsWith("Delete", StringComparison.Ordinal) || text.StartsWith("Remove", StringComparison.Ordinal) => "\uE74D",
                var text when text.StartsWith("Export", StringComparison.Ordinal) => "\uE74E",
                var text when text.StartsWith("Run", StringComparison.Ordinal) || text.StartsWith("Play", StringComparison.Ordinal) => "\uE768",
                "Cancel" => "\uE711",
                var text when text.StartsWith("Show in folder", StringComparison.Ordinal) => "\uE8B7",
                "Tell speakers apart" or "Correct speakers…" => "\uE716",
                var text when text.StartsWith("Transcribe", StringComparison.Ordinal) => "\uE8E4",
                _ => "\uE8A7"
            };
            if (action.Choices is { } choices)
            {
                var more = new MenuFlyoutSubItem { Text = label, IsEnabled = action.Enabled, Icon = new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 14 } };
                foreach (var choice in choices)
                {
                    // What leads on stands apart from what can be chosen.
                    if (choice.Hint is null && more.Items.Count > 0) more.Items.Add(new MenuFlyoutSeparator());
                    MenuFlyoutItem entry = choice.Hint is null ? new MenuFlyoutItem() : new RadioMenuFlyoutItem { IsChecked = choice.Chosen, GroupName = action.Label };
                    (entry.Text, entry.KeyboardAcceleratorTextOverride, entry.IsEnabled) = (choice.Label, choice.Hint ?? "", choice.Enabled);
                    entry.Click += (_, _) => choice.Invoke();
                    more.Items.Add(entry);
                }
                menu.Items.Add(more);
                continue;
            }
            var item = new MenuFlyoutItem
            {
                Text = label, IsEnabled = action.Enabled && !action.Information,
                KeyboardAcceleratorTextOverride = parts.Length > 1 ? parts[1] : "",
                Icon = new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons"), FontSize = 14 }
            };
            item.Click += (_, _) => action.Invoke();
            menu.Items.Add(item);
        }
    }

    internal static IEnumerable<Action> FromButtons(DependencyObject root)
    {
        if (root is UIElement { Visibility: Visibility.Collapsed }) yield break;
        if (root is Button button)
        {
            var label = button.Content as string ?? Texts(button.Content as DependencyObject).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(label))
                yield return new(label, () =>
                {
                    if (!button.IsEnabled || button.Visibility != Visibility.Visible) return;
                    var peer = FrameworkElementAutomationPeer.CreatePeerForElement(button) ?? new ButtonAutomationPeer(button);
                    (peer.GetPattern(PatternInterface.Invoke) as IInvokeProvider)?.Invoke();
                }, button.IsEnabled);
            yield break;
        }
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var action in FromButtons(VisualTreeHelper.GetChild(root, index))) yield return action;
    }

    private static IEnumerable<string> Texts(DependencyObject? root)
    {
        if (root is null) yield break;
        if (root is TextBlock text) { yield return text.Text; yield break; }
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var value in Texts(VisualTreeHelper.GetChild(root, index))) yield return value;
    }
}
