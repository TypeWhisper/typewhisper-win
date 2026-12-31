using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>
/// The course of a recording, as high as it is loud. Once it plays, what is still to come is grey. The bars are drawn below
/// an invisible slider, so mouse, keyboard and screen readers get a slider.
/// </summary>
internal sealed class WaveTimeline : UserControl
{
    private const double Step = 6, BarWidth = 2.5, Tall = 32;
    private readonly Microsoft.UI.Xaml.Shapes.Path _rest = new() { Fill = Look.Brush("ControlBorderBrush") }, _played = new() { Fill = Look.Brush("AccentBrush") };
    private readonly RectangleGeometry _clip = new();
    private readonly Slider _slider = new() { Minimum = 0, Maximum = 1, StepFrequency = 0.001, SmallChange = 0.02, LargeChange = 0.1, Opacity = 0, IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center };
    // The focus of an invisible slider would be invisible too.
    private readonly Border _focus = new() { BorderBrush = Look.Brush("FocusBrush"), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(5), Margin = new Thickness(-6, -2, -6, -2), Visibility = Visibility.Collapsed };
    private float[] _peaks = [];
    private double _share;
    private bool _moving;

    /// <summary>Raised with the place the user chose, from 0 to 1.</summary>
    internal event Action<double>? Sought;

    /// <param name="name">What a screen reader calls it.</param>
    /// <param name="seekable">Whether the user can choose a place, or it only shows how far the sound has played.</param>
    internal WaveTimeline(string name, bool seekable = true)
    {
        IsHitTestVisible = _slider.IsTabStop = seekable;
        if (!seekable) AutomationProperties.SetAccessibilityView(_slider, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        IsTabStop = false;
        Height = Tall + 8;
        HorizontalContentAlignment = HorizontalAlignment.Stretch; VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(_slider, name);
        _played.Clip = _clip;
        _rest.VerticalAlignment = _played.VerticalAlignment = VerticalAlignment.Center;
        _rest.HorizontalAlignment = _played.HorizontalAlignment = HorizontalAlignment.Left;
        _slider.ValueChanged += (_, e) => { if (!_moving) { _share = e.NewValue; Paint(); Sought?.Invoke(e.NewValue); } };
        // The slider knows the arrow keys, Home and End, but not these two.
        _slider.KeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.PageUp or VirtualKey.PageDown)) return;
            _slider.Value += e.Key == VirtualKey.PageUp ? _slider.LargeChange : -_slider.LargeChange;
            e.Handled = true;
        };
        _slider.GotFocus += (_, _) => _focus.Visibility = _slider.FocusState == FocusState.Keyboard ? Visibility.Visible : Visibility.Collapsed;
        _slider.LostFocus += (_, _) => _focus.Visibility = Visibility.Collapsed;
        Content = new Grid { Children = { _rest, _played, _slider, _focus } };
        SizeChanged += (_, _) => Draw();
    }

    internal void Show(float[] peaks) { _peaks = peaks; Draw(); }

    internal void Move(double share, TimeSpan? duration)
    {
        _share = Math.Clamp(share, 0, 1);
        _moving = true;
        if (duration is { } length) (_slider.StepFrequency, _slider.SmallChange, _slider.LargeChange) = RecordingList.KeySteps(length);
        _slider.Value = _share;
        _moving = false;
        if (duration is { } whole) AutomationProperties.SetHelpText(_slider, $"{whole * _share:m\\:ss} / {whole:m\\:ss}");
        Paint();
    }

    private void Draw()
    {
        var count = (int)(ActualWidth / Step);
        if (count < 1) return;
        // Without the file there is still a line to click on.
        var bars = _peaks.Length == 0 ? new float[count] : HistoryTexts.Bars(_peaks, count);
        _rest.Data = Shape(bars); _played.Data = Shape(bars);
        Paint();
    }

    private void Paint() => _clip.Rect = new(0, 0, ActualWidth * (_share > 0 ? _share : 1), Tall);

    private static GeometryGroup Shape(float[] bars)
    {
        // An invisible frame keeps every shape as tall as the loudest one.
        var shape = new GeometryGroup { FillRule = FillRule.Nonzero, Children = { new RectangleGeometry { Rect = new(0, 0, 0, Tall) } } };
        for (var index = 0; index < bars.Length; index++)
        {
            var height = Math.Max(3, bars[index] * Tall);
            shape.Children.Add(new RectangleGeometry { Rect = new(index * Step, (Tall - height) / 2, BarWidth, height) });
        }
        return shape;
    }
}
