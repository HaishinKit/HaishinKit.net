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

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> data, long time, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(data, time, duration, ref writer);
        return writer.Owned;
    }

    internal void EncodeInto(ReadOnlySpan<byte> data, long time, long duration, ref EncodedPacketWriter writer)
    {
        // Drain after every synchronous input so the transform can accept the next sample.
        Mf.Push(Transform, data, time, duration);
        firstInputTime ??= time;
        ReadPackets(ref writer);
    }

    public IReadOnlyList<EncodedSample> Drain()
    {
        Mf.Message(Transform, 0x10000002); // MFT_MESSAGE_NOTIFY_END_OF_STREAM
        Mf.Message(Transform, 1); // MFT_MESSAGE_COMMAND_DRAIN
        EncodedPacketWriter writer = default;
        ReadPackets(ref writer);
        return writer.Owned;
    }

    private void ReadPackets(ref EncodedPacketWriter writer)
    {
        while (Mf.PullInto(Transform, ref writer, preserveInputTimeline ? firstInputTime : null, ref timestampOffset)) { }
    }

    public void Dispose() => transform.Dispose();
}
