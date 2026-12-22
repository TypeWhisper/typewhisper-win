using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>A key or token field with a button beside it that opens the page where the user gets one.</summary>
internal sealed class KeyPageRow : Grid
{
    /// <param name="opened">Called after a click with whether the browser took the page.</param>
    internal KeyPageRow(FrameworkElement field, Uri page, string label, string help, Action<bool> opened)
    {
        ColumnSpacing = 8;
        ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        var button = new HandCursorButton { Content = label, VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetHelpText(button, help);
        ToolTipService.SetToolTip(button, help);
        button.Click += async (_, _) =>
        {
            bool launched;
            try { launched = await Launcher.LaunchUriAsync(page); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { launched = false; }
            if (IsLoaded) opened(launched);
        };
        Children.Add(field);
        Children.Add(button);
        SetColumn(button, 1);
        // A narrow page keeps the full width for the field and puts the button below it.
        SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 460;
            SetColumnSpan(field, narrow ? 2 : 1);
            SetRow(button, narrow ? 1 : 0);
            SetColumn(button, narrow ? 0 : 1);
            button.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
        };
    }

    internal static KeyPageRow ForToken(FrameworkElement field, Uri page, Action<bool> opened) => new(field, page, Loc.T("Get token"),
        Loc.T("Opens the page for a new Hugging Face token in your browser. The token is optional."), opened);
}
