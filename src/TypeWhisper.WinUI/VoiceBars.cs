using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using global::Windows.UI;

namespace TypeWhisper.WinUI;

/// <summary>
/// Five small bars that follow a voice. The compositor moves them by itself and only the loudness comes from the app, so
/// they keep moving in every frame while the app is busy.
/// </summary>
internal sealed class VoiceBars : UserControl
{
    private const float Thickness = 3, Gap = 2, Tall = 18;
    // While it listens the bars never stand still: a quiet room lets them ripple a little.
    private const float Quiet = 0.12f;
    private static readonly (float Share, int Milliseconds)[] Bars = [(0.55f, 460), (0.85f, 610), (1, 520), (0.85f, 700), (0.55f, 560)];
    private CompositionPropertySet? _values;
    private CompositionColorBrush? _brush;
    private ScalarKeyFrameAnimation? _glide;
    private Color _ink = Microsoft.UI.Colors.White;
    private bool _listening;
    private float _level;
    private int _calls;

    internal VoiceBars()
    {
        Width = Bars.Length * Thickness + (Bars.Length - 1) * Gap; Height = Tall;
        IsHitTestVisible = false; IsTabStop = false;
        // Content of its own keeps the element in the tree with this size; the bars hang on its visual.
        Content = new Grid();
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) => { Build(); Move(); };
    }

    internal Color Ink { set { _ink = value; if (_brush is not null) _brush.Color = value; } }

    internal bool Listening
    {
        set
        {
            if (_listening == value) return;
            _listening = value; _level = 0;
            Move();
        }
    }

    /// <summary>How loud the voice is, from 0 to 1. Called once per frame.</summary>
    internal void Level(float level)
    {
        if (!_listening || _values is null) return;
        // Up fast, down slowly, as a voice sounds.
        _level += (Math.Clamp(level, 0, 1) - _level) * (level > _level ? 0.6f : 0.2f);
        // Every second frame is enough, because the compositor glides between two values.
        if (++_calls % 2 == 0) Glide(Math.Max(Quiet, _level), 50);
    }

    private void Build()
    {
        if (_values is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        _values = compositor.CreatePropertySet();
        _values.InsertScalar("Level", 0);
        _brush = compositor.CreateColorBrush(_ink);
        _glide = compositor.CreateScalarKeyFrameAnimation();
        _glide.InsertExpressionKeyFrame(1, "to", compositor.CreateLinearEasingFunction());
        var visual = compositor.CreateShapeVisual();
        visual.Size = new((float)Width, Tall);
        for (var index = 0; index < Bars.Length; index++)
        {
            _values.InsertScalar("Sway" + index, 1);
            var bar = compositor.CreateRoundedRectangleGeometry();
            bar.CornerRadius = new(Thickness / 2);
            var size = compositor.CreateExpressionAnimation($"Vector2(thick, thick + (tall - thick) * values.Level * share * values.Sway{index})");
            size.SetScalarParameter("thick", Thickness); size.SetScalarParameter("tall", Tall); size.SetScalarParameter("share", Bars[index].Share);
            size.SetReferenceParameter("values", _values);
            bar.StartAnimation("Size", size);
            // A bar grows from its middle.
            var middle = compositor.CreateExpressionAnimation("Vector2(left, (tall - bar.Size.Y) / 2)");
            middle.SetScalarParameter("left", index * (Thickness + Gap)); middle.SetScalarParameter("tall", Tall); middle.SetReferenceParameter("bar", bar);
            bar.StartAnimation("Offset", middle);
            var shape = compositor.CreateSpriteShape(bar);
            shape.FillBrush = _brush;
            visual.Shapes.Add(shape);
        }
        ElementCompositionPreview.SetElementChildVisual(this, visual);
    }

    private void Move()
    {
        if (_values is null) return;
        for (var index = 0; index < Bars.Length; index++)
        {
            var name = "Sway" + index;
            _values.StopAnimation(name);
            _values.InsertScalar(name, 1);
            if (!_listening || !Look.Motion) continue;
            var compositor = _values.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new(0.45f, 0), new(0.55f, 1));
            var sway = compositor.CreateScalarKeyFrameAnimation();
            sway.Duration = TimeSpan.FromMilliseconds(Bars[index].Milliseconds);
            sway.IterationBehavior = AnimationIterationBehavior.Forever;
            sway.InsertKeyFrame(0, 1); sway.InsertKeyFrame(0.5f, 0.45f, ease); sway.InsertKeyFrame(1, 1, ease);
            _values.StartAnimation(name, sway);
        }
        Glide(_listening ? Quiet : 0, 160);
    }

    private void Glide(float level, int milliseconds)
    {
        if (!Look.Motion) { _values!.StopAnimation("Level"); _values.InsertScalar("Level", level); return; }
        _glide!.Duration = TimeSpan.FromMilliseconds(milliseconds);
        _glide.SetScalarParameter("to", level);
        _values!.StartAnimation("Level", _glide);
    }
}
