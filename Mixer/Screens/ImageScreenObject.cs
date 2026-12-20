namespace HaishinKit.Mixer.Screens;

/// <summary>An immutable still image shared by any number of video-only scene placements.</summary>
/// <remarks>Keep the frame's pixel and alpha buffers unchanged for the lifetime of the placements.</remarks>
public class ImageScreenObject(ScreenFrame frame)
{
    public const string TypeIdentifier = "image";
    public ScreenFrame Frame { get; } = frame ?? throw new ArgumentNullException(nameof(frame));
    public int Width => Frame.Width;
    public int Height => Frame.Height;

    public static ImageScreenObject FromBgra32(ReadOnlySpan<byte> pixels, int width, int height, int stride) =>
        new(ScreenFrame.FromBgra32(pixels, width, height, stride));

    public ScreenFrame GetFrame(long frameIndex) => Frame;

    public ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement, int zIndex = 0) =>
        new(id, name, placement, Video: GetFrame, ZIndex: zIndex);
}
