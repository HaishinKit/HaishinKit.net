using System.Buffers;

namespace HlgValidation;

// Signal when the worker reads the plane, without triggering a read when the frame is queued.
sealed class GatedPlane(byte[] pixels) : MemoryManager<byte>
{
    readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Started => started.Task.WaitAsync(TimeSpan.FromSeconds(10));
    public void Release() => release.TrySetResult();
    public void Fail() => release.SetException(new InvalidDataException("Injected plane read failure"));

    public override Memory<byte> Memory => CreateMemory(pixels.Length);
    public override Span<byte> GetSpan()
    {
        started.TrySetResult();
        release.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        return pixels;
    }

    public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
    public override void Unpin() { }
    protected override void Dispose(bool disposing) => Release();
}
