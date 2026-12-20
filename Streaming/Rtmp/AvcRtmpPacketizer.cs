using HaishinKit.Codecs;

namespace HaishinKit.Streaming.Rtmp;

// RTMP carries an AVC configuration record and length-prefixed NAL units.
public sealed class AvcRtmpPacketizer(byte[]? sequenceHeader)
{
    private readonly AvcPacketizer packetizer = new(sequenceHeader);
    internal bool RefreshConfiguration
    {
        get => packetizer.RefreshConfiguration;
        init => packetizer.RefreshConfiguration = value;
    }

    public sealed record Output(byte[]? Configuration, byte[]? Frame);

    public Output Pack(ReadOnlyMemory<byte> sample)
    {
        using var frame = new MemoryStream();
        byte[]? configuration = WriteFrame(sample, 0, frame);
        // Public callers own the returned bytes.
        return new Output(configuration, frame.Length == 0 ? null : frame.ToArray());
    }

    internal byte[]? WriteFrame(ReadOnlyMemory<byte> sample, int compositionOffset, MemoryStream frame,
        bool enhanced = false)
    {
        int start = (int)frame.Position;
        if (enhanced)
        {
            frame.WriteByte(0xa1);
            frame.Write("avc1"u8);
        }
        else
            frame.Write([0x27, 1]);
        frame.Write([(byte)(compositionOffset >> 16), (byte)(compositionOffset >> 8), (byte)compositionOffset]);
        var config = packetizer.WriteFrame(sample, frame, out bool keyframe,
            enhanced ? [0x90, (byte)'a', (byte)'v', (byte)'c', (byte)'1'] : [0x17, 0, 0, 0, 0]);
        if (keyframe)
            frame.GetBuffer()[start] = enhanced ? (byte)0x91 : (byte)0x17;
        return config;
    }
}
