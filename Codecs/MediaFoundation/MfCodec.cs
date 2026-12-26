using HaishinKit.Interop.Windows;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal abstract class MfCodec : IDisposable
{
    private readonly ComObject transform;
    private readonly bool preserveInputTimeline;
    private long? firstInputTime;
    private long? timestampOffset;
    private protected nint Transform => transform.Pointer;

    private protected MfCodec(Guid encoder, Action<nint> configure, bool preserveInputTimeline = false)
    {
        this.preserveInputTimeline = preserveInputTimeline;
        transform = Mf.CreateTransform(encoder);
        try
        {
            configure(Transform);
            Mf.Message(Transform, 0x10000000); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
            Mf.Message(Transform, 0x10000003); // MFT_MESSAGE_NOTIFY_START_OF_STREAM
        }
        catch
        {
            transform.Dispose();
            throw;
        }
    }

    private protected void Push(ReadOnlySpan<byte> data, long time, long duration, ref EncodedPacketWriter writer)
    {
        // Drain after every synchronous input so the transform can accept the next sample.
        Mf.Push(Transform, data, time, duration);
        firstInputTime ??= time;
        ReadPackets(ref writer);
    }

    private protected void ReadPackets(ref EncodedPacketWriter writer)
    {
        while (Mf.PullInto(Transform, ref writer, preserveInputTimeline ? firstInputTime : null, ref timestampOffset)) { }
    }

    public void Dispose() => transform.Dispose();
}
