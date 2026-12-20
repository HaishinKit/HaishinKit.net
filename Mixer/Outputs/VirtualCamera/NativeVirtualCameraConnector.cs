using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Outputs;

/// <summary>Adapts a product-owned native camera ABI without putting its IDs or installer in the SDK.</summary>
public sealed class NativeVirtualCameraConnector : IVirtualCameraConnector
{
    readonly Func<VirtualCameraVideoFormat, nint> open;
    readonly Func<nint, byte[], int> write;
    readonly Action<nint> close;
    readonly SemaphoreSlim lease;
    public NativeVirtualCameraConnector(Func<VirtualCameraVideoFormat, nint> open,
        Func<nint, byte[], int> write, Action<nint> close, SemaphoreSlim? lease = null)
    {
        ArgumentNullException.ThrowIfNull(open); ArgumentNullException.ThrowIfNull(write); ArgumentNullException.ThrowIfNull(close);
        this.open = open; this.write = write; this.close = close; this.lease = lease ?? new(1, 1);
    }
    public IVirtualCameraConnection Open(VirtualCameraVideoFormat format, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(format);
        lease.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            nint handle = open(format);
            if (handle == 0) throw new IOException("Native virtual camera connection is unavailable.");
            return new Connection(handle, format.FrameBytes, write, close, lease);
        }
        catch { lease.Release(); throw; }
    }
    sealed class Connection(nint handle, int frameBytes, Func<nint, byte[], int> write, Action<nint> close, SemaphoreSlim lease) : IVirtualCameraConnection
    {
        int disposed;
        public bool RepeatLastFrame => false;
        public bool Write(ReadOnlyMemory<byte> nv12, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this); cancellationToken.ThrowIfCancellationRequested();
            if (nv12.Length != frameBytes) throw new ArgumentException("Unexpected NV12 frame size.", nameof(nv12));
            var bytes = MemoryMarshal.TryGetArray(nv12, out var segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length
                ? segment.Array : nv12.ToArray();
            int result = write(handle, bytes);
            if (result < 0) throw new IOException("Native virtual camera rejected the frame.");
            return result == 0;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { close(handle); } finally { lease.Release(); }
        }
    }
}
