using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using global::Windows.Foundation;

namespace TypeWhisper.WinUI;

/// <summary>
/// The soft shadow of the overlay. It is drawn once as a picture whose corners keep their size while the rest stretches,
/// so it costs nothing while the overlay grows. Nothing of it lies under the overlay, which lets some light through.
/// </summary>
internal sealed class OverlayShadow : UserControl
{
    private const float Radius = 24, Reach = 30, Blur = 8, Down = 5;
    private const float Corner = Radius + Reach, Side = 2 * Corner + 2;
    private SpriteVisual? _visual;
    private CompositionGraphicsDevice? _device;
    private double _drawnScale;

    internal OverlayShadow()
    {
        IsHitTestVisible = false; IsTabStop = false;
        Content = new Grid();
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Loaded += (_, _) => { Draw(); XamlRoot.Changed += (_, _) => Draw(); };
        SizeChanged += (_, _) => Fit();
        Unloaded += (_, _) => { _visual = null; _device?.Dispose(); _device = null; _drawnScale = 0; };
    }

    /// <summary>How dark the shadow is, from 0 (none).</summary>
    internal float Strength { get; set { field = value; if (_visual is not null) _visual.Opacity = value; } }

    private void Draw()
    {
        if (XamlRoot is not { } root || _drawnScale == root.RasterizationScale) return;
        try
        {
            var scale = _drawnScale = root.RasterizationScale;
            var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
            _device ??= CanvasComposition.CreateCompositionGraphicsDevice(compositor, CanvasDevice.GetSharedDevice());
            var surface = _device.CreateDrawingSurface(new Size(Math.Ceiling(Side * scale), Math.Ceiling(Side * scale)),
                Microsoft.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, Microsoft.Graphics.DirectX.DirectXAlphaMode.Premultiplied);
            using (var session = CanvasComposition.CreateDrawingSession(surface))
            using (var shape = new CanvasCommandList(session))
            {
                session.Clear(Microsoft.UI.Colors.Transparent);
                session.Transform = System.Numerics.Matrix3x2.CreateScale((float)scale);
                using (var draw = shape.CreateDrawingSession()) draw.FillRoundedRectangle(Reach, Reach, Side - 2 * Reach, Side - 2 * Reach, Radius, Radius, Microsoft.UI.Colors.Black);
                using var soft = new GaussianBlurEffect { Source = shape, BlurAmount = Blur };
                session.DrawImage(soft, 0, Down);
                session.Blend = CanvasBlend.Copy;
                session.FillRoundedRectangle(Reach + 0.5f, Reach + 0.5f, Side - 2 * Reach - 1, Side - 2 * Reach - 1, Radius, Radius, Microsoft.UI.Colors.Transparent);
            }
            var picture = compositor.CreateSurfaceBrush(surface);
            picture.Stretch = CompositionStretch.Fill;
            var brush = compositor.CreateNineGridBrush();
            brush.Source = picture;
            brush.SetInsets((float)(Corner * scale)); brush.SetInsetScales((float)(1 / scale));
            _visual ??= compositor.CreateSpriteVisual();
            _visual.Brush = brush; _visual.Opacity = Strength;
            ElementCompositionPreview.SetElementChildVisual(this, _visual);
            Fit();
        }
        // The overlay works without its shadow, for example while the graphics device is lost.
        catch (Exception ex) when (ex is not OutOfMemoryException) { _device = null; _drawnScale = 0; AppDiagnostics.Write("overlay.shadow.failed", ex); }
    }

    private void Fit()
    {
        if (_visual is null) return;
        _visual.Offset = new(-Reach, -Reach, 0);
        _visual.Size = new((float)ActualWidth + 2 * Reach, (float)ActualHeight + 2 * Reach);
    }
}
