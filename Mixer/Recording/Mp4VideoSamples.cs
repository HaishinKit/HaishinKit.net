using HaishinKit.Codecs;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Recording;

// Both layouts describe all pictures with the same single avc1 sample entry.
internal sealed class Mp4VideoSamples
{
    private readonly AvcPacketizer packetizer;
    private readonly MemoryStream buffer = new();
    internal VideoStreamFormat Format { get; }

    internal Mp4VideoSamples(VideoStreamFormat format)
    {
        if (format.Codec != VideoStreamCodec.H264AnnexB || format.MaxBFrames != 0)
            throw new NotSupportedException("MP4 requires H.264 without B-frames.");
        if (format.FrameRate is < 1 or > (int)Mp4Box.Clock ||
            format.Width is < 1 or > ushort.MaxValue || format.Height is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(format));
        Format = format;
        packetizer = new(format.DecoderConfiguration, forMp4: true);
    }

    // The returned picture is valid until the next call. Configuration-only input
    // updates the packetizer without creating a sample or consuming a timestamp.
    internal ReadOnlySpan<byte> Pack(ReadOnlyMemory<byte> sample, out bool key, out byte[]? entry)
    {
        // AnnexB.Enumerate skips to the first start code. Only leading zero bytes may precede it.
        int marker = sample.Span.IndexOfAnyExcept((byte)0);
        if (marker < 2 || sample.Span[marker] != 1)
            throw new InvalidDataException("An MP4 video sample must start with an Annex B start code.");
        buffer.SetLength(0);
        var config = packetizer.WriteFrame(sample, buffer, out key);
        entry = config == null ? null : Mp4Box.VideoEntry(Format, config);
        return buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length));
    }
}
