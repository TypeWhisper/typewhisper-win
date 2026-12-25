using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>A search field with a magnifier, a hint while it is empty, and a button that empties it. Esc does the same.</summary>
internal sealed partial class SearchField : Grid
{
    private readonly TextBox _input = new() { FontSize = 13, Style = Look.Style("SearchTextBoxStyle") };

    internal event Action<string>? Changed;

    internal SearchField(string hint, string name)
    {
        MinHeight = 36; Padding = new Thickness(10, 0, 3, 0); CornerRadius = Look.ControlRadius;
        Background = Look.Brush("SurfaceBrush"); BorderBrush = Look.Brush("HairlineBrush"); BorderThickness = new Thickness(1);
        ColumnDefinitions.Add(new() { Width = GridLength.Auto }); ColumnDefinitions.Add(new()); ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var empty = Look.Text(hint, 13, "MutedBrush");
        empty.Margin = new Thickness(10, 0, 4, 0); empty.TextWrapping = TextWrapping.NoWrap; empty.TextTrimming = TextTrimming.CharacterEllipsis;
        empty.VerticalAlignment = VerticalAlignment.Center; empty.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(empty, AccessibilityView.Raw);
        AutomationProperties.SetName(_input, name);
        var clear = Look.Button("×", "IconButtonStyle", () => { _input.Text = ""; _input.Focus(FocusState.Programmatic); });
        clear.Padding = new Thickness(6, 0, 6, 0); clear.MinWidth = 26; clear.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(clear, Loc.T("Clear search"));
        SetColumn(_input, 1); SetColumn(empty, 1); SetColumn(clear, 2);
        Children.Add(new TypeWhisperGlyph { Kind = "search", Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center });
        Children.Add(_input); Children.Add(empty); Children.Add(clear);
        _input.TextChanged += (_, _) =>
        {
            empty.Visibility = _input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            clear.Visibility = _input.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Changed?.Invoke(_input.Text);
        };
        ShowFocus(_input, this);
        _input.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || _input.Text.Length == 0) return;
            _input.Text = ""; e.Handled = true;
        };
    }

    /// <summary>The field itself has no frame, so what surrounds it shows that it has the focus.</summary>
    internal static void ShowFocus(TextBox input, FrameworkElement frame)
    {
        input.GotFocus += (_, _) => Paint("AccentBrush");
        input.LostFocus += (_, _) => Paint("HairlineBrush");

        void Paint(string brush)
        {
            if (frame is Border border) border.BorderBrush = Look.Brush(brush);
            else if (frame is Grid grid) grid.BorderBrush = Look.Brush(brush);
        }
    }

    internal string Text { get => _input.Text; set => _input.Text = value; }
    internal bool FocusInput() => _input.Focus(FocusState.Programmatic);
}
