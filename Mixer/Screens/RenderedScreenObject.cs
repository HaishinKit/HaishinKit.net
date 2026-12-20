namespace HaishinKit.Mixer.Screens;

/// <summary>Owns an asynchronous renderer and shares its latest frame across video-only scene placements.</summary>
/// <remarks>Keep the host UI loop running until asynchronous shutdown completes.</remarks>
public abstract class RenderedScreenObject(IScreenRenderer renderer) : IDisposable, IAsyncDisposable
{
    readonly IScreenRenderer renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
    int disposed;

    public ScreenFrame? Latest => Volatile.Read(ref disposed) == 0 ? renderer.Latest : null;
    public string Status => Volatile.Read(ref disposed) == 0 ? renderer.Status : "Inactive";
    public Task Completion => renderer.Completion;

    /// <summary>Samples the most recent capture without advancing or blocking the renderer.</summary>
    public ScreenFrame? GetFrame(long frameIndex) => Latest;

    public virtual ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement, int zIndex = 0) =>
        new(id, name, placement, Video: GetFrame, ZIndex: zIndex);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) renderer.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Completion.ConfigureAwait(false);
    }
}
