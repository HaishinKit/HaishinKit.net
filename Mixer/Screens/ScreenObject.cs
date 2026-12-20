using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Screens;

/// <summary>A scene object supplying a video frame, a PCM block, or both.</summary>
public sealed record ScreenObject(
    Guid Id,
    string Name,
    ScreenPlacement Placement,
    ScreenVideoSource? Video = null,
    ScreenAudioSource? Audio = null,
    int ZIndex = 0,
    bool IsVisible = true,
    byte Opacity = 255,
    float Gain = 1,
    bool AudioMuted = false,
    int? LeftChannel = null,
    int? RightChannel = null)
{
    /// <summary>Corner radius in composition pixels, limited at draw time to half the shorter side.</summary>
    public double CornerRadius { get; init => field = double.IsFinite(value) && value > 0 ? value : 0; }
}

/// <summary>Supplies the visual frame for an output frame index.</summary>
public delegate ScreenFrame? ScreenVideoSource(long frameIndex);

/// <summary>Supplies interleaved PCM16 at the caller's sample rate and timeline.</summary>
public delegate ScreenAudioFrame? ScreenAudioSource(long firstSample, int samplesPerChannel);

public readonly record struct ScreenAudioFrame(ReadOnlyMemory<short> Samples, int Channels);

/// <summary>An even-aligned rectangle in canvas pixels, optionally fitting the source aspect ratio.</summary>
public readonly record struct ScreenPlacement(int X, int Y, int Width, int Height, bool Fit = false)
{
    internal bool Cover { get; private init; }
    // Aspect fill expands the sampling rectangle. Round the original viewport.
    internal (int Width, int Height) ClipSize { get; init; }

    /// <summary>Creates a centered aspect-fill placement clipped by the canvas.</summary>
    /// <remarks>Use the full canvas as the destination to crop the image to its edges.</remarks>
    public static ScreenPlacement AspectFill(int x, int y, int width, int height) =>
        new(x, y, width, height) { Cover = true };

    internal ScreenPlacement Resolve(int width, int height)
    {
        if (Width <= 0 || Height <= 0 || ((X | Y | Width | Height) & 1) != 0)
            throw new ArgumentException("The destination position and size must be even, with positive dimensions.");
        Nv12Size.ByteCount(width, height);

        if (Cover)
        {
            long scaledWidth = ((long)height * Width >= (long)width * Height)
                ? Width : (((long)width * Height + height - 1) / height + 1) & ~1L;
            long scaledHeight = ((long)height * Width <= (long)width * Height)
                ? Height : (((long)height * Width + width - 1) / width + 1) & ~1L;
            return new ScreenPlacement(checked(X + (int)(((Width - scaledWidth) / 2) & ~1L)),
                checked(Y + (int)(((Height - scaledHeight) / 2) & ~1L)),
                checked((int)scaledWidth), checked((int)scaledHeight)) { ClipSize = (Width, Height) };
        }

        if (!Fit)
            return this;

        double scale = Math.Min((double)Width / width, (double)Height / height);
        int fittedWidth = Math.Max(2, (int)Math.Floor(width * scale) & ~1);
        int fittedHeight = Math.Max(2, (int)Math.Floor(height * scale) & ~1);
        return new ScreenPlacement(checked(X + ((Width - fittedWidth) / 2 & ~1)),
            checked(Y + ((Height - fittedHeight) / 2 & ~1)), fittedWidth, fittedHeight);
    }
}
