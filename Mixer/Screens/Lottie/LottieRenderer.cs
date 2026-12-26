using HaishinKit.Mixer.Screens.Lottie;

namespace HaishinKit.Mixer.Screens;

/// <summary>Supplies Skottie playback from the optional HaishinKit.ScreenObjects.Lottie assembly.</summary>
public static class LottieScreenObjectExtensions
{
    extension(LottieScreenObject)
    {
        /// <summary>Plays an embedded Lottie asset on a worker without a browser or UI thread.</summary>
        /// <param name="asset">The loaded animation.</param>
        /// <param name="userDataFolder">Retained for compatibility. Skottie does not use a browser profile.</param>
        public static LottieScreenObject Open(LottieAsset asset, string? userDataFolder = null)
        {
            ArgumentNullException.ThrowIfNull(asset);
            return new(asset, new SkottieSource(asset));
        }
    }
}
