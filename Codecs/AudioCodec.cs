using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>An audio encoding or decoding session that owns its selected backend.</summary>
/// <remarks>Use each session on one processing thread.</remarks>
public sealed class AudioCodec : IAudioEncoder
{
    private IAudioDecoder? decoder;
    private IAudioEncoder? encoder;
    internal IBorrowedAudioEncoder? BufferedEncoder => Encoder as IBorrowedAudioEncoder;
    internal Aac.IBorrowedAacDecoder? BufferedAacDecoder => Decoder as Aac.IBorrowedAacDecoder;
    private bool disposed;

    private AudioCodec(IAudioDecoder decoder) => this.decoder = decoder;

    private AudioCodec(IAudioEncoder encoder) => this.encoder = encoder;

    /// <summary>Creates an audio encoder using the supplied or shared registry.</summary>
    public static AudioCodec CreateEncoder(AudioStreamCodec codec, AudioEncoderSettings settings,
        AudioCodecRegistry? registry = null, string? factoryIdentifier = null) =>
        new((registry ?? AudioCodecRegistry.Shared).CreateEncoder(codec, settings, factoryIdentifier));

    /// <inheritdoc/>
    public int SamplesPerFrame => Encoder.SamplesPerFrame;

    /// <inheritdoc/>
    public int Lookahead => Encoder.Lookahead;

    /// <inheritdoc/>
    public AudioStreamFormat GetStreamFormat() => Encoder.GetStreamFormat();

    /// <inheritdoc/>
    public byte[] Encode(ReadOnlySpan<short> pcm) => Encoder.Encode(pcm);

    /// <summary>The decoded PCM sample rate.</summary>
    public int SampleRate => Decoder.SampleRate;

    /// <summary>The channel count of the interleaved playback PCM.</summary>
    public int PlaybackChannels => Decoder.PlaybackChannels;

    /// <summary>Creates an audio decoder for the requested compressed format.</summary>
    public static AudioCodec CreateDecoder(AudioStreamCodec codec) =>
        CreateDecoder(codec, AudioCodecRegistry.Shared);

    /// <summary>Creates a decoder using the supplied registry and optional exact factory identifier.</summary>
    public static AudioCodec CreateDecoder(AudioStreamCodec codec, AudioCodecRegistry registry,
        string? factoryIdentifier = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return new(registry.CreateDecoder(codec, factoryIdentifier));
    }

    /// <summary>Indexed AAC-LC sample rates in AudioSpecificConfig order, in Hz.</summary>
    /// <remarks>These are codec candidates. Probe the selected rate, bitrate and layout on the target machine.
    /// Streaming transports and mixer inputs can have narrower limits.</remarks>
    public static IReadOnlyList<int> AacSampleRates { get; } = Array.AsReadOnly(Aac.AacLc.SampleRates.ToArray());

    /// <summary>Creates an AAC-LC decoder for raw access units with a mono or stereo AudioSpecificConfig.</summary>
    /// <remarks>Playback PCM is stereo at the coded sample rate. The coded PCM preserves the original channels.
    /// Windows uses Media Foundation through 48 kHz and optional FDK-AAC 2.x above 48 kHz.
    /// On Windows, create, use and dispose on one MTA thread.</remarks>
    public static AudioCodec CreateAacDecoder(ReadOnlySpan<byte> audioSpecificConfig)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            if (Aac.AacLc.Parse(audioSpecificConfig).SampleRate <= 48000)
                return new AudioCodec(new MediaFoundation.MediaFoundationAacDecoder(audioSpecificConfig));
            return new AudioCodec(AudioCodecRegistry.CreateFdkAacDecoder(audioSpecificConfig));
        }
#else
        if (OperatingSystem.IsMacOS())
            return new AudioCodec(new Aac.AVAudioConverterDecoder(audioSpecificConfig));
        if (OperatingSystem.IsLinux())
            return new AudioCodec(AudioCodecRegistry.CreateFdkAacDecoder(audioSpecificConfig));
#endif
        throw new PlatformNotSupportedException("Raw AAC decoding through this API requires Windows with Media Foundation, macOS with libhkaac.dylib or Linux with libfdk-aac.so.2.");
    }

#if !WINDOWS
    internal static bool IsAacDecoderAvailable => OperatingSystem.IsMacOS() ? Aac.AVAudioConverterDecoder.IsAvailable : OperatingSystem.IsLinux() && AudioCodecRegistry.IsFdkAacDecoderAvailable;
#endif

    internal static AudioCodec CreateOpusPlaybackDecoder() => CreateOpusPlaybackDecoder(out _);

    internal static AudioCodec CreateOpusPlaybackDecoder(out string? registration)
    {
        var codec = new AudioCodec(AudioCodecRegistry.Shared.CreateDecoder(AudioStreamCodec.Opus, null, out registration));
        try
        {
            if (codec.SampleRate == 48000 && codec.PlaybackChannels == 2)
                return codec;
            throw new NotSupportedException("Opus playback requires 48 kHz stereo PCM output.");
        }
        catch
        {
            codec.Dispose();
            throw;
        }
    }

    private IAudioDecoder Decoder => disposed ? throw new ObjectDisposedException(nameof(AudioCodec))
        : decoder ?? throw new InvalidOperationException("This audio session is an encoder.");

    private IAudioEncoder Encoder => disposed ? throw new ObjectDisposedException(nameof(AudioCodec))
        : encoder ?? throw new InvalidOperationException("This audio session is a decoder.");

    /// <summary>
    /// Decodes a complete packet to interleaved PCM16 owned by the caller.
    /// Returns null if the packet does not decode.
    /// </summary>
    /// <remarks>
    /// The coded-channel PCM may alias the playback buffer and is valid until the
    /// next call to Decode, Reset or Dispose. Packet timing and trimming are handled by the caller.
    /// </remarks>
    public short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> codedPcm, out int codedChannels) =>
        Decoder.Decode(packet, out codedPcm, out codedChannels);

    // Use only when no coded-channel observer can attach during the decoder's lifetime.
    internal short[]? DecodePlaybackOnly(ReadOnlySpan<byte> packet) =>
        Decoder is IPlaybackOnlyAudioDecoder playback ? playback.DecodePlaybackOnly(packet) : Decode(packet, out _, out _);

    /// <summary>Discards decoder history after a discontinuity.</summary>
    public void Reset() => Decoder.Reset();

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        var active = (IDisposable?)decoder ?? encoder;
        decoder = null;
        encoder = null;
        active?.Dispose();
    }
}
