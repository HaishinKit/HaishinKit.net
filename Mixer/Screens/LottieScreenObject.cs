using HaishinKit.Mixer.Screens.Lottie;

namespace HaishinKit.Mixer.Screens;

/// <summary>A Lottie animation whose composition can be fitted independently of the capture viewport.</summary>
public sealed class LottieScreenObject(LottieAsset asset, IScreenRenderer renderer) : RenderedScreenObject(renderer)
{
    public LottieAsset Asset { get; } = asset ?? throw new ArgumentNullException(nameof(asset));

    public override ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement, int zIndex = 0) =>
        base.CreateScreenObject(id, name, Asset.ResolvePlacement(placement), zIndex);
}
