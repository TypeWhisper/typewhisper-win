using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

public sealed class ResizeHandleGrid : Grid
{
    internal ResizeHandleGrid(InputSystemCursorShape shape) => ProtectedCursor = InputSystemCursor.Create(shape);
}
