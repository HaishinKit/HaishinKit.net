using HaishinKit.Codecs.Opus;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Optional software Opus encoder and playback decoder backed by libopus.</summary>
public static class OpusCodec
{
    /// <summary>Enable libopus for all audio registries. Safe to call more than once.</summary>
    public static void Register() => AudioCodecRegistry.Install(new Provider());

    private sealed class Provider : IAudioCodecProvider
    {
        public string Identifier => AudioCodecRegistry.OpusIdentifier;
        public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];

        public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) =>
            codec == AudioStreamCodec.Opus && settings.SampleRate == OpusEncoder.SampleRate && settings.Channels is 1 or 2;

        public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) =>
            new OpusEncoder(settings.Channels, settings.Bitrate);

        public bool IsDecoderAvailable => NativeBridgeProbe.Inspect(NativeLibraryNames.Opus,
            typeof(OpusCodec).Assembly, static bridge => bridge.HasExports("opus_decoder_create"));

        public IAudioDecoder CreateDecoder(ReadOnlySpan<byte> configuration) => new OpusPlaybackDecoder();
    }
}
