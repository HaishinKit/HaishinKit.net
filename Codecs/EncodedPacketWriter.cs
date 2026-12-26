using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

// Internal publishing contract. A batch belongs to one encoder worker and is borrowed
// only until the corresponding send completes. Public Encode always returns owned bytes.
internal interface IBufferedVideoEncoder
{
    void EncodeInto(ReadOnlySpan<byte> frame, long time, long duration, ref EncodedPacketWriter writer);
}

internal interface IBorrowedAudioEncoder
{
    ReadOnlyMemory<byte> EncodeBorrowed(ReadOnlySpan<short> pcm);
}

internal sealed class EncodedPacketBuffer
{
    private struct Slot
    {
        public byte[] Bytes;
        public StreamSample Sample;
    }

    private Slot[] slots = new Slot[1];
    internal int Count { get; private set; }
    internal StreamSample this[int index] => slots[index].Sample;
    internal void Clear() => Count = 0;

    // A synchronous capture worker consumes each native packet before writing another.
    internal StreamSample TakeSingle(int maximumRetainedBytes)
    {
        if (Count != 1) throw new InvalidOperationException();
        var sample = slots[0].Sample;
        if (slots[0].Bytes.Length > maximumRetainedBytes) slots[0] = default;
        Clear();
        return sample;
    }

    // Some encoders provide headers separately. Only the latest output can still
    // change, before the worker starts consuming the batch.
    internal void DiscardLast() => Count--;

    internal void CompleteLast(bool key, ReadOnlySpan<byte> prefix)
    {
        ref var slot = ref slots[Count - 1];
        var packet = slot.Sample;
        int length = checked(prefix.Length + packet.Data.Length);
        if (!prefix.IsEmpty)
        {
            EnsureCapacity(ref slot, length);
            packet.Data.Span.CopyTo(slot.Bytes.AsSpan(prefix.Length));
            prefix.CopyTo(slot.Bytes);
        }
        slot.Sample = packet with { Data = slot.Bytes.AsMemory(0, length), IsKeyFrame = key };
    }

    private static void EnsureCapacity(ref Slot slot, int length)
    {
        if (slot.Bytes == null || slot.Bytes.Length < length)
            slot.Bytes = GC.AllocateUninitializedArray<byte>(checked((int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)length)));
    }

    internal void Add(ReadOnlySpan<byte> data, long pts, long? dts, bool? key)
    {
        if (Count == slots.Length) Array.Resize(ref slots, checked(Count * 2));
        ref var slot = ref slots[Count++];
        EnsureCapacity(ref slot, data.Length);
        data.CopyTo(slot.Bytes);
        slot.Sample = new(slot.Bytes.AsMemory(0, data.Length), TimeSpan.FromTicks(pts),
            dts.HasValue ? TimeSpan.FromTicks(dts.Value) : null) { IsKeyFrame = key == true };
    }
}

// The native packet must be copied before unlocking or releasing its backing storage.
// A default writer preserves the public API's independent arrays, including for multi-packet output.
internal ref struct EncodedPacketWriter(EncodedPacketBuffer? buffer, Func<int, byte[]>? rent = null)
{
    private EncodedSample? first;
    private List<EncodedSample>? many;

    internal void Add(scoped ReadOnlySpan<byte> data, long pts, long? dts = null, bool? key = null)
    {
        if (buffer != null) { buffer.Add(data, pts, dts, key); return; }
        byte[] bytes = rent?.Invoke(data.Length) ?? new byte[data.Length];
        data.CopyTo(bytes);
        AddOwned(new EncodedSample(bytes, pts) { DecodeTimestamp = dts, IsKeyFrame = key });
    }

    internal void AddOwned(EncodedSample sample)
    {
        if (buffer != null) throw new InvalidOperationException("A buffered batch cannot take ownership.");
        if (first == null) first = sample;
        else (many ??= [first]).Add(sample);
    }

    internal readonly EncodedPacketBuffer? Buffer => buffer;
    internal readonly EncodedSample? Single => many == null ? first : throw new InvalidOperationException();
    internal readonly IReadOnlyList<EncodedSample> Owned => many != null ? many : first == null ? [] : [first];
}
