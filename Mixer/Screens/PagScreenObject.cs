using HaishinKit.Mixer.Screens.Pag;

namespace HaishinKit.Mixer.Screens;

/// <summary>A looping PAG animation that supplies transparent video to a mixer scene.</summary>
public sealed class PagScreenObject : IDisposable
{
    private readonly object gate = new();
    private readonly PagFrameSource source;
    private readonly double framesPerOutputFrame;
    private bool disposed;

    private PagScreenObject(PagFrameSource source, double outputFrameRate)
    {
        this.source = source;
        framesPerOutputFrame = source.FrameRate / outputFrameRate;
    }

    public int Width => source.Width;
    public int Height => source.Height;

    /// <summary>Loads a local PAG animation for the scene's output frame rate.</summary>
    public static PagScreenObject Load(string path, double outputFrameRate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!double.IsFinite(outputFrameRate) || outputFrameRate < 1 || outputFrameRate > float.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(outputFrameRate));

        var source = PagFrameSource.OpenFullSize(File.ReadAllBytes(path), (float)outputFrameRate);
        return new PagScreenObject(source, outputFrameRate);
    }

    /// <summary>Creates a video layer. Remove it from the scene before disposing this animation.</summary>
    public ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement, int zIndex = 0) =>
        new(id, name, placement, Video: GetFrame, ZIndex: zIndex);

    /// <summary>Decodes the animation frame at the specified mixer output index.</summary>
    public ScreenFrame? GetFrame(long frameIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        lock (gate)
        {
            if (disposed) return null;
            int index = (int)(Math.Floor(frameIndex * framesPerOutputFrame) % source.FrameCount);
            return source.GetFrame(index);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            source.Dispose();
        }
    }
}
