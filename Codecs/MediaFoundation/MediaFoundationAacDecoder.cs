using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using HaishinKit.Codecs.Aac;
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.MediaFoundation;

// Use the same MFT as stream playback, without its 48 kHz resampler or playback clock.
internal sealed class MediaFoundationAacDecoder : IAudioDecoder
{
    private readonly MediaFoundationRuntime runtime;
    private readonly int channels;
    private ComObject transform;
    private PlaybackPcmFormat format;
    private long frames;

    public int SampleRate { get; }
    public int PlaybackChannels => 2;

    internal MediaFoundationAacDecoder(ReadOnlySpan<byte> asc)
    {
        (SampleRate, channels) = AacLc.Parse(asc);
        if (SampleRate > 48000)
            throw new NotSupportedException("Media Foundation AAC decoding supports 8–48 kHz.");
        runtime = new MediaFoundationRuntime();
        try { transform = MediaFoundationAudioDecoder.CreateAudio(SampleRate, channels, out format); }
        catch
        {
            runtime.Dispose();
            throw;
        }
    }

    private long Ticks(long frame) => (long)((Int128)frame * 1024 * TimeSpan.TicksPerSecond / SampleRate);

    public short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> codedPcm, out int codedChannels)
    {
        ObjectDisposedException.ThrowIf(transform.Pointer == 0, this);
        codedPcm = default;
        codedChannels = channels;
        // The first syntax element cannot be ID_END in a raw frame with audio.
        if (packet.IsEmpty || packet.Length > 8191 || (packet[0] >> 5) == 7) return null;

        try
        {
            long time = Ticks(frames);
            Mf.Push(transform.Pointer, packet, time, Ticks(frames + 1) - time);
            frames++;
            short[]? pcm = null;
            while (MediaFoundationAudioDecoder.PullAudio(transform.Pointer, SampleRate, channels, ref format, out _) is { } block)
            {
                if (block.Data.Length == 0) continue;
                if (pcm != null || format.SampleRate != SampleRate || format.Channels != channels ||
                    block.Data.Length != 1024 * channels * sizeof(short))
                    throw new InvalidDataException("Decoded AAC does not match the configured PCM format.");
                pcm = MemoryMarshal.Cast<byte, short>(block.Data).ToArray();
            }
            if (pcm == null) return null;
            codedPcm = pcm;
            return AacLc.Playback(pcm, channels);
        }
        catch (COMException error) when (error.HResult == unchecked((int)0xc00d36cb)) // MF_E_INVALID_STREAM_DATA
        {
            Reset();
            return null;
        }
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(transform.Pointer == 0, this);
        var replacement = MediaFoundationAudioDecoder.CreateAudio(SampleRate, channels, out var nextFormat);
        transform.Dispose();
        transform = replacement;
        format = nextFormat;
        frames = 0;
    }

    public void Dispose()
    {
        transform.Dispose();
        runtime.Dispose();
    }
}
