using HaishinKit.Codecs;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

/// <summary>Initializes and releases the decoder used by SDR playback without decoding a stream.</summary>
/// <remarks>Call on an MTA thread on Windows. Initialization failures propagate to the caller.</remarks>
public static class PlaybackDecoderProbe
{
    /// <summary>Checks whether the video decoder can initialize.</summary>
    public static void Initialize(VideoStreamCodec codec) => Initialize(codec, out _);

    internal static void Initialize(VideoStreamCodec codec, out string? registration)
    {
        if (!Enum.IsDefined(codec)) throw new ArgumentOutOfRangeException(nameof(codec));
        using var decoder = VideoCodecRegistry.Shared.CreateDecoder(codec, static (_, _, _) => { }, null, out registration);
    }

    /// <summary>Checks whether the AV1 decoder can initialize.</summary>
    public static void InitializeAv1() => Initialize(VideoStreamCodec.Av1);

    /// <summary>Checks whether the audio decoder can initialize for stereo playback.</summary>
    public static void Initialize(AudioStreamCodec codec) => Initialize(codec, out _);

    internal static void Initialize(AudioStreamCodec codec, out string? registration)
    {
        switch (codec)
        {
            case AudioStreamCodec.AacRaw:
                registration = null;
                using (AudioCodec.CreateAacDecoder([0x11, 0x90])) { } // AAC-LC, 48 kHz stereo
                break;
            case AudioStreamCodec.Opus:
                using (AudioCodec.CreateOpusPlaybackDecoder(out registration)) { }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(codec));
        }
    }
}
