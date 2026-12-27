using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

/// <summary>
/// Opens and closes a part of a page in place. The page is laid out once; everything that moves, moves in the
/// compositor, so it stays smooth while the UI thread works.
/// </summary>
internal static class Unfold
{
    internal const int Milliseconds = 300;
    private static Action? _finish;

    /// <summary>Shows <paramref name="opening"/> and hides <paramref name="closing"/> in one movement.</summary>
    /// <param name="shown">Runs once <paramref name="opening"/> is on the page. Before that nothing in it can take the focus.</param>
    internal static void Run(FrameworkElement? opening, FrameworkElement? closing, Action? shown = null)
    {
        void Shown()
        {
            opening?.Visibility = Visibility.Visible;
            if (opening is not null && shown is not null) opening.DispatcherQueue.Enqueue(() => shown());
        }
        // A second click finishes the movement that is still under way.
        _finish?.Invoke();
        var anchor = opening ?? closing;
        if (anchor is null) return;
        if (!Look.Motion || anchor.XamlRoot is null || VisualTreeHelper.GetParent(anchor) is null)
        {
            if (closing is not null) closing.Visibility = Visibility.Collapsed;
            Shown();
            return;
        }
        var canceled = false;
        _finish = () =>
        {
            canceled = true; _finish = null;
            if (closing is not null) closing.Visibility = Visibility.Collapsed;
            Shown();
        };
        // Layout and movement have to start in the same frame, or the page would jump for one.
        NextFrame(() => { if (canceled) return; Start(opening, closing); Shown(); });
    }

    /// <summary>Turns a chevron that points down when closed and up when open.</summary>
    internal static void Turn(FrameworkElement chevron, bool open)
    {
        var visual = ElementCompositionPreview.GetElementVisual(chevron);
        visual.CenterPoint = new Vector3((float)chevron.Width / 2, (float)chevron.Height / 2, 0);
        var angle = open ? 180f : 0;
        visual.StopAnimation("RotationAngleInDegrees");
        if (!Look.Motion || !chevron.IsLoaded) { visual.RotationAngleInDegrees = angle; return; }
        var turn = visual.Compositor.CreateScalarKeyFrameAnimation();
        turn.Duration = TimeSpan.FromMilliseconds(Milliseconds);
        turn.InsertKeyFrame(1, angle, Ease(visual.Compositor));
        visual.StartAnimation("RotationAngleInDegrees", turn);
    }

    private static CompositionEasingFunction Ease(Compositor compositor) => compositor.CreateCubicBezierEasingFunction(new(0.2f, 0), new(0, 1));

    private static void NextFrame(Action action)
    {
        void Rendering(object? sender, object e)
        {
            CompositionTarget.Rendering -= Rendering;
            action();
        }
        CompositionTarget.Rendering += Rendering;
    }

    private static void Start(FrameworkElement? opening, FrameworkElement? closing)
    {
        if (opening is not null) opening.Visibility = Visibility.Visible;
        (opening ?? closing)!.UpdateLayout();
        // The page is now laid out with both parts open. Everything is shown shifted by what is not there yet, and
        // ends shifted by what is about to go.
        var moves = new Dictionary<FrameworkElement, (double From, double To)>();
        var cuts = new Dictionary<FrameworkElement, (double From, double To)>();
        ScrollViewer? scroll = null;
        void Add(FrameworkElement part, bool opens)
        {
            var height = part.ActualHeight + part.Margin.Top + part.Margin.Bottom + ((part.Parent as StackPanel)?.Spacing ?? 0);
            void Shift(Dictionary<FrameworkElement, (double From, double To)> list, FrameworkElement element)
            {
                var (from, to) = list.GetValueOrDefault(element);
                list[element] = opens ? (from - height, to) : (from, to - height);
            }
            Shift(cuts, part);
            for (FrameworkElement child = part; VisualTreeHelper.GetParent(child) is FrameworkElement parent; child = parent)
            {
                if (parent is ScrollViewer viewer) { scroll = viewer; break; }
                if (parent is Panel panel && panel.Children.Count > 1)
                {
                    var bottom = Top(child, parent) + child.ActualHeight;
                    foreach (var sibling in panel.Children.OfType<FrameworkElement>())
                        if (!ReferenceEquals(sibling, child) && sibling.Visibility == Visibility.Visible && sibling.ActualHeight > 0 && Top(sibling, parent) >= bottom - 1)
                            Shift(moves, sibling);
                }
                if (Radius(parent) is not null) Shift(cuts, parent);
            }
        }
        if (opening is not null) Add(opening, true);
        if (closing is not null) Add(closing, false);

        var visuals = new List<(Visual Visual, bool Cut)>();
        var compositor = ElementCompositionPreview.GetElementVisual((opening ?? closing)!).Compositor;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var ease = Ease(compositor);
        ScalarKeyFrameAnimation Move(double from, double to)
        {
            var move = compositor.CreateScalarKeyFrameAnimation();
            move.Duration = TimeSpan.FromMilliseconds(Milliseconds);
            move.InsertKeyFrame(0, (float)from);
            move.InsertKeyFrame(1, (float)to, ease);
            return move;
        }
        foreach (var (element, (from, to)) in moves)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StartAnimation("Translation.Y", Move(from, to));
            visuals.Add((visual, false));
        }
        foreach (var (element, (from, to)) in cuts)
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var radius = Radius(element) ?? default;
            var clip = compositor.CreateRectangleClip(0, 0, (float)element.ActualWidth, (float)element.ActualHeight,
                Corner(radius.TopLeft), Corner(radius.TopRight), Corner(radius.BottomRight), Corner(radius.BottomLeft));
            visual.Clip = clip;
            clip.StartAnimation("Bottom", Move(element.ActualHeight + from, element.ActualHeight + to));
            visuals.Add((visual, true));
        }
        batch.End();
        // Closing near the end of a page: scroll along instead of jumping when the page gets shorter.
        if (scroll is not null && closing is not null)
        {
            var shorter = closing.ActualHeight - (opening?.ActualHeight ?? 0);
            if (scroll.VerticalOffset > scroll.ScrollableHeight - shorter) scroll.ChangeView(null, Math.Max(0, scroll.ScrollableHeight - shorter), null);
        }

        var finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            if (closing is not null) { closing.Visibility = Visibility.Collapsed; closing.UpdateLayout(); }
            foreach (var (visual, cut) in visuals)
            {
                if (cut) { visual.Clip = null; continue; }
                visual.StopAnimation("Translation.Y");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
        }
        _finish = () => { _finish = null; Finish(); };
        var own = _finish;
        batch.Completed += (_, _) => NextFrame(() => { if (ReferenceEquals(_finish, own)) _finish = null; Finish(); });
        opening?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
    }

    private static Vector2 Corner(double radius) => new((float)radius);

    private static double Top(FrameworkElement child, FrameworkElement parent) => child.TransformToVisual(parent).TransformPoint(default).Y;

    // Panels with a shape of their own, such as cards, grow and shrink with the part.
    private static CornerRadius? Radius(FrameworkElement element) => element switch
    {
        Border { Background: not null } border => border.CornerRadius,
        StackPanel { Background: not null } panel => panel.CornerRadius,
        Grid { Background: not null } grid when grid.CornerRadius != default => grid.CornerRadius,
        _ => null
    };
}
