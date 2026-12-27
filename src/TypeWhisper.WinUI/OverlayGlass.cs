using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

/// <summary>
/// The blurred screen behind the Glass overlay. The backdrop XAML brings along turns into a plain colour as soon as its
/// window is not the active one, and the overlay never is, because it must not take the focus.
/// </summary>
/// <param name="solid">Told whether Windows shows a plain colour instead, for example while it saves energy.</param>
internal sealed class OverlayGlass(bool light, Action<bool> solid) : SystemBackdrop
{
    private DesktopAcrylicController? _controller;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        var tint = light ? global::Windows.UI.Color.FromArgb(255, 255, 255, 255) : global::Windows.UI.Color.FromArgb(255, 28, 32, 40);
        _controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Thin, TintColor = tint, TintOpacity = 0.2f, LuminosityOpacity = 0.5f, FallbackColor = tint };
        _controller.SetSystemBackdropConfiguration(new() { IsInputActive = true, Theme = light ? SystemBackdropTheme.Light : SystemBackdropTheme.Dark });
        _controller.StateChanged += (controller, _) => solid(controller.State != SystemBackdropState.Active);
        _controller.AddSystemBackdropTarget(connectedTarget);
        solid(_controller.State != SystemBackdropState.Active);
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        base.OnTargetDisconnected(disconnectedTarget);
        _controller?.RemoveSystemBackdropTarget(disconnectedTarget);
        _controller?.Dispose();
        _controller = null;
        // XAML is done with the target. Left to the garbage collector it closes on the wrong thread, which ends the app.
        (disconnectedTarget as IDisposable)?.Dispose();
    }
}
