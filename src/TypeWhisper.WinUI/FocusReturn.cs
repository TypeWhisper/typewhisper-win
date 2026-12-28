using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>
/// Gives a button the focus back once its work is done. The button is off while it works, and Windows then moves the
/// focus elsewhere. Where the user went meanwhile, by key or by pointer, the focus stays.
/// </summary>
internal sealed class FocusReturn : IDisposable
{
    private readonly Control _button;
    private readonly FocusState _state;
    private readonly UIElement? _page;
    private readonly KeyEventHandler _key;
    private readonly PointerEventHandler _pointer;
    private bool _moved;

    internal FocusReturn(Control button)
    {
        (_button, _state, _page) = (button, button.FocusState, button.XamlRoot?.Content);
        _key = (_, args) => _moved |= args.Key is VirtualKey.Tab or VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right;
        _pointer = (_, _) => _moved = true;
        _page?.AddHandler(UIElement.KeyDownEvent, _key, true);
        _page?.AddHandler(UIElement.PointerPressedEvent, _pointer, true);
    }

    internal void Return()
    {
        if (!_moved && _state != FocusState.Unfocused && _button is { IsEnabled: true, Visibility: Visibility.Visible, IsLoaded: true }) _button.Focus(_state);
    }

    public void Dispose()
    {
        _page?.RemoveHandler(UIElement.KeyDownEvent, _key);
        _page?.RemoveHandler(UIElement.PointerPressedEvent, _pointer);
    }
}
