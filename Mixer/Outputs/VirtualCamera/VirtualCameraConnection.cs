namespace HaishinKit.Mixer.Outputs;

// Hold the producer lease from before the endpoint opens until its close has finished.
internal abstract class VirtualCameraConnection : IVirtualCameraConnection
{
    private SemaphoreSlim? lease;

    internal static T Open<T>(SemaphoreSlim lease, CancellationToken token, Func<T> open)
        where T : VirtualCameraConnection
    {
        lease.Wait(token);
        try
        {
            // Each backend checks cancellation at its own boundary. Windows
            // must report pipe creation failures before checking for cancellation.
            var connection = open();
            connection.lease = lease;
            return connection;
        }
        catch
        {
            lease.Release();
            throw;
        }
    }

    public abstract bool RepeatLastFrame { get; }
    public abstract bool Write(ReadOnlyMemory<byte> nv12, CancellationToken cancellationToken);

    protected void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref lease) is null, this);
    protected abstract void Close();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref lease, null) is not { } held) return;
        try { Close(); }
        finally { held.Release(); }
    }
}
