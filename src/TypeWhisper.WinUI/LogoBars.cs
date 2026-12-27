using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace TypeWhisper.WinUI;

/// <summary>
/// The five TypeWhisper bars. The compositor draws and moves them, so they cost the UI thread nothing, and they only
/// move while there is something to show: growing in, a short breath, a voice, a download or work in progress.
/// </summary>
internal sealed class LogoBars : UserControl
{
    private static readonly float[] Heights = [0.4f, 0.75f, 1, 0.75f, 0.4f];
    private const int BreathMilliseconds = 3200;
    // A breath ends by itself after at most 20 seconds, however long the page stays open.
    private const int Breaths = 6;
    private const float FaintOpacity = 0.35f;
    private readonly global::Windows.UI.Color _color;
    private readonly float _height, _thickness, _gap;
    private readonly CompositionRoundedRectangleGeometry[] _bars = new CompositionRoundedRectangleGeometry[Heights.Length];
    private readonly CompositionRoundedRectangleGeometry[] _track = new CompositionRoundedRectangleGeometry[Heights.Length];
    private ShapeVisual? _visual;
    private ShapeVisual? _trackVisual;
    private bool _grown;
    private double? _progress;
    private bool _working;
    private bool _listening;
    private bool _followsMotion;

    internal LogoBars(double height, global::Windows.UI.Color color)
    {
        _color = color;
        _height = (float)height;
        _thickness = MathF.Round(_height * 0.135f * 2) / 2;
        _gap = MathF.Round(_height * 0.088f * 2) / 2;
        Width = Heights.Length * _thickness + (Heights.Length - 1) * _gap;
        Height = height;
        IsHitTestVisible = false; IsTabStop = false;
        // Content of its own keeps the element in the tree with this size; the bars hang on its visual.
        Content = new Grid();
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) =>
        {
            Build(); Show();
            if (!_followsMotion) { _followsMotion = true; Look.MotionChanged += FollowMotion; }
        };
        // A view that moves is loaded at the new place before it is unloaded at the old one.
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            StopAll();
            _followsMotion = false; Look.MotionChanged -= FollowMotion;
        };
    }

    // A wave or a breath that is under way ends as well when Windows is to show no animations.
    private void FollowMotion() => DispatcherQueue.Enqueue(() => { if (IsLoaded) Show(); });

    /// <summary>How far a download is, or null when none runs. The bars fill from left to right.</summary>
    internal double? Progress
    {
        get => _progress;
        set { if (_progress == value) return; _progress = value; if (_visual is not null) Show(); }
    }

    /// <summary>Whether something is being worked on that has no known end: a wave runs through the bars.</summary>
    internal bool Working
    {
        get => _working;
        set { if (_working == value) return; _working = value; if (_visual is not null) Show(); }
    }

    /// <summary>Whether the bars stand for a microphone. They rest as dots until <see cref="Level"/> reports a voice.</summary>
    internal bool Listening
    {
        get => _listening;
        set { if (_listening == value) return; _listening = value; if (_visual is not null) Show(); }
    }

    /// <summary>A loudness (RMS) as a level for the bars. Room noise stays below 0, normal speech fills most of them.</summary>
    internal static double Loudness(float rms) =>
        !float.IsFinite(rms) || rms <= 0 ? 0 : Math.Clamp((20 * Math.Log10(rms) + 50) / 32, 0, 1);

    /// <summary>The loudest sample of a moment as a level. Only the loudest possible sound fills it, so loud music still moves.</summary>
    internal static double PeakLoudness(float peak) =>
        !float.IsFinite(peak) || peak <= 0 ? 0 : Math.Pow(Math.Clamp((20 * Math.Log10(peak) + 50) / 50, 0, 1), 1.5);

    /// <summary>Shows how loud the microphone is, from 0 (silent) to 1.</summary>
    internal void Level(double level)
    {
        if (!_listening || _visual is null) return;
        var voice = (float)Math.Clamp(level, 0, 1);
        // Straight and longer than the time between two values: a curve that brakes at every value makes the bars stutter.
        for (var i = 0; i < _bars.Length; i++) MoveTo(_bars[i], Size(Heights[i] * voice), 70, even: true);
    }

    private void Build()
    {
        if (_visual is not null) return;
        var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        var root = compositor.CreateContainerVisual();
        root.Size = new Vector2((float)Width, _height);
        _trackVisual = Shapes(compositor, _track); _trackVisual.Opacity = 0;
        _visual = Shapes(compositor, _bars);
        root.Children.InsertAtTop(_trackVisual); root.Children.InsertAtTop(_visual);
        for (var i = 0; i < Heights.Length; i++) _track[i].Size = Size(Heights[i]);
        ElementCompositionPreview.SetElementChildVisual(this, root);
    }

    private ShapeVisual Shapes(Compositor compositor, CompositionRoundedRectangleGeometry[] bars)
    {
        var visual = compositor.CreateShapeVisual();
        visual.Size = new Vector2((float)Width, _height);
        for (var i = 0; i < bars.Length; i++)
        {
            var bar = compositor.CreateRoundedRectangleGeometry();
            bar.CornerRadius = new Vector2(_thickness / 2);
            bar.Size = Size(0);
            // A bar grows from its middle: the offset follows the size, whatever animates it.
            var center = compositor.CreateExpressionAnimation("Vector2(left, (height - bar.Size.Y) / 2)");
            center.SetScalarParameter("left", i * (_thickness + _gap));
            center.SetScalarParameter("height", _height);
            center.SetReferenceParameter("bar", bar);
            bar.StartAnimation("Offset", center);
            var shape = compositor.CreateSpriteShape(bar);
            shape.FillBrush = compositor.CreateColorBrush(_color);
            visual.Shapes.Add(shape); bars[i] = bar;
        }
        return visual;
    }

    // The smallest bar is a dot.
    private Vector2 Size(float share) => new(_thickness, Math.Max(_thickness, _height * share));

    private void Show()
    {
        if (_trackVisual is null) return;
        _trackVisual.Opacity = _progress is null ? 0 : FaintOpacity;
        if (_progress is { } progress) { Fill(progress); return; }
        if (_listening) { foreach (var bar in _bars) MoveTo(bar, Size(0), 160); return; }
        if (_working && Look.Motion) { Wave(); return; }
        if (!Look.Motion || _grown) { for (var i = 0; i < _bars.Length; i++) MoveTo(_bars[i], Size(Heights[i]), 260); _grown = true; return; }
        Grow();
    }

    private void StopAll()
    {
        foreach (var bar in _bars) bar?.StopAnimation("Size");
    }

    private void MoveTo(CompositionRoundedRectangleGeometry bar, Vector2 size, int milliseconds, bool even = false)
    {
        bar.StopAnimation("Size");
        if (!Look.Motion) { bar.Size = size; return; }
        var move = bar.Compositor.CreateVector2KeyFrameAnimation();
        move.Duration = TimeSpan.FromMilliseconds(milliseconds);
        move.InsertKeyFrame(1, size, even ? bar.Compositor.CreateLinearEasingFunction() : bar.Compositor.CreateCubicBezierEasingFunction(new(0.2f, 0), new(0, 1)));
        bar.StartAnimation("Size", move);
    }

    // Once from dots to the logo, the middle first, then a few slow breaths.
    private void Grow()
    {
        _grown = true;
        const float grow = 620, step = 70;
        for (var i = 0; i < _bars.Length; i++)
        {
            var bar = _bars[i];
            var compositor = bar.Compositor;
            var full = Size(Heights[i]);
            var delay = Math.Abs(i - 2) * step;
            var total = grow + 2 * step + Breaths * BreathMilliseconds;
            float At(float milliseconds) => Math.Min(1, milliseconds / total);
            var animation = compositor.CreateVector2KeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(total);
            var ease = compositor.CreateCubicBezierEasingFunction(new(0.45f, 0), new(0.55f, 1));
            animation.InsertKeyFrame(0, Size(0));
            animation.InsertKeyFrame(At(delay + 1), Size(0));
            animation.InsertKeyFrame(At(delay + grow * 0.68f), new Vector2(full.X, Math.Min(_height, full.Y * 1.07f)), compositor.CreateCubicBezierEasingFunction(new(0.2f, 0), new(0, 1)));
            animation.InsertKeyFrame(At(delay + grow), full, ease);
            for (var breath = 0; breath < Breaths; breath++)
            {
                var from = grow + 2 * step + breath * BreathMilliseconds + Math.Abs(i - 2) * 110;
                animation.InsertKeyFrame(At(from + BreathMilliseconds * 0.42f), Size(Heights[i] * 0.84f), ease);
                animation.InsertKeyFrame(At(from + BreathMilliseconds * 0.84f), full, ease);
            }
            animation.InsertKeyFrame(1, full);
            bar.StartAnimation("Size", animation);
        }
    }

    private void Wave()
    {
        _grown = true;
        for (var i = 0; i < _bars.Length; i++)
        {
            var bar = _bars[i];
            var compositor = bar.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new(0.45f, 0), new(0.55f, 1));
            var wave = compositor.CreateVector2KeyFrameAnimation();
            wave.Duration = TimeSpan.FromMilliseconds(1100);
            wave.DelayTime = TimeSpan.FromMilliseconds(i * 110);
            wave.IterationBehavior = AnimationIterationBehavior.Forever;
            wave.InsertKeyFrame(0.3f, Size(0.85f), ease);
            wave.InsertKeyFrame(0.7f, Size(0.25f), ease);
            wave.InsertKeyFrame(1, Size(0.25f));
            bar.StartAnimation("Size", wave);
        }
    }

    private void Fill(double progress)
    {
        _grown = true;
        for (var i = 0; i < _bars.Length; i++)
        {
            var share = (float)Math.Clamp(progress * _bars.Length - i, 0, 1);
            MoveTo(_bars[i], share <= 0 ? new Vector2(_thickness, 0) : Size(Heights[i] * share), 300);
        }
    }
}
