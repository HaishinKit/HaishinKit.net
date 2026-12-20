namespace HaishinKit.Interop.MediaFoundation;

/// <summary>Initializes Media Foundation on the calling MTA thread. Dispose on the same thread.</summary>
public sealed class MediaFoundationRuntime : IDisposable
{
    private Mf.Runtime? runtime = new();

    public void Dispose()
    {
        runtime?.Dispose();
        runtime = null;
    }
}
