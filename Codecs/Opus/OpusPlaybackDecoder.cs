namespace HaishinKit.Codecs.Opus;

// Maintain both decoder histories so an observer may attach after playback starts.
internal sealed class OpusPlaybackDecoder : IAudioDecoder, IPlaybackOnlyAudioDecoder
{
    private readonly OpusDecoder stereoDecoder = new();
    private readonly OpusDecoder monoDecoder;
    private readonly short[] monoBuffer = new short[OpusDecoder.MaxSamplesPerChannel];

    public int SampleRate => OpusEncoder.SampleRate;
    public int PlaybackChannels => 2;

    public OpusPlaybackDecoder()
    {
        try { monoDecoder = new(channels: 1); }
        catch
        {
            stereoDecoder.Dispose();
            throw;
        }
    }

    public short[]? DecodePlaybackOnly(ReadOnlySpan<byte> packet) => stereoDecoder.Decode(packet);

    public short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> observedPcm, out int observedChannels)
    {
        observedPcm = default;
        observedChannels = 2;
        if (packet.IsEmpty || stereoDecoder.Decode(packet) is not { } stereoPcm)
            return null;

        int monoSamples = monoDecoder.Decode(packet, monoBuffer);
        // The RFC 6716 TOC describes the coded layout of each packet, which can change
        // during a mono/stereo stream without a new transport configuration.
        if ((packet[0] & 0x04) != 0)
            observedPcm = stereoPcm;
        else
        {
            observedPcm = monoBuffer.AsSpan(0, monoSamples);
            observedChannels = 1;
        }
        return stereoPcm;
    }

    public void Reset()
    {
        monoDecoder.Reset();
        stereoDecoder.Reset();
    }

    public void Dispose()
    {
        monoDecoder.Dispose();
        stereoDecoder.Dispose();
    }
}
