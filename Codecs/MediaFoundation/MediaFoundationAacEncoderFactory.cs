#if WINDOWS
using System.Runtime.InteropServices;
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class MediaFoundationAacEncoderFactory : IAudioEncoderFactory
{
    public string Identifier => "media-foundation-aac";
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.AacRaw];

    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) =>
        OperatingSystem.IsWindows() && codec == AudioStreamCodec.AacRaw && Supports(settings);

    // 64 kbps mono is requested by the Kotlin preset. It depends on the installed transform.
    internal static bool Supports(AudioEncoderSettings settings) =>
        settings.SampleRate is 44_100 or 48_000 && settings.Channels is 1 or 2 &&
        (settings.Bitrate is 96_000 or 128_000 or 160_000 or 192_000 ||
            settings is { Channels: 1, Bitrate: 64_000 });

    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings)
    {
        if (!IsAvailable(codec, settings))
            throw new NotSupportedException("Media Foundation AAC requires Windows, 44.1 or 48 kHz mono or stereo and a supported bitrate.");
        return new Encoder(settings);
    }

    internal sealed class Encoder : IAudioEncoder, IBorrowedAudioEncoder
    {
        readonly MediaFoundationRuntime runtime = new();
        readonly MediaFoundationAudioCodec encoder;
        readonly AudioEncoderSettings settings;
        readonly EncodedPacketBuffer packets = new();
        long samples;
        bool disposed;

        public int SamplesPerFrame => MediaFoundationAudioCodec.BlockSamples;
        public int Lookahead { get; }

        public Encoder(AudioEncoderSettings settings)
        {
            this.settings = settings;
            try
            {
                encoder = new MediaFoundationAudioCodec(settings.Bitrate, settings.SampleRate, settings.Channels);
                // The mixer expects one packet per input. Prime the synchronous MFT until its
                // first packet, then compensate the retained silence in the mixer's timeline.
                var silence = new short[SamplesPerFrame * settings.Channels];
                for (int i = 0; i < 8; i++)
                {
                    var count = Push(silence);
                    if (count == 1)
                    {
                        Lookahead = i * SamplesPerFrame;
                        return;
                    }
                    if (count != 0) break;
                }
                throw new NotSupportedException("Unexpected Media Foundation AAC buffering");
            }
            catch (Exception error)
            {
                encoder?.Dispose();
                runtime.Dispose();
                if (error.HResult == unchecked((int)0xC00D36B4)) // MF_E_INVALIDMEDIATYPE
                    throw new NotSupportedException($"Media Foundation rejected AAC at {settings.SampleRate} Hz, {settings.Channels} channel(s), {settings.Bitrate} bps.", error);
                throw;
            }
        }

        public AudioStreamFormat GetStreamFormat()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return new(AudioStreamCodec.AacRaw, settings.SampleRate, settings.Channels, encoder.ReadAudioSpecificConfig());
        }

        public byte[] Encode(ReadOnlySpan<short> pcm) => EncodeBorrowed(pcm).ToArray();

        public ReadOnlyMemory<byte> EncodeBorrowed(ReadOnlySpan<short> pcm)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (pcm.Length != SamplesPerFrame * settings.Channels)
                throw new ArgumentException("Expected 1024 interleaved PCM16 samples per channel.", nameof(pcm));
            if (Push(pcm) != 1)
                throw new InvalidOperationException("Expected exactly one Media Foundation AAC packet.");
            return packets[0].Data;
        }

        int Push(ReadOnlySpan<short> pcm)
        {
            long time = samples * TimeSpan.TicksPerSecond / settings.SampleRate;
            samples += SamplesPerFrame;
            packets.Clear();
            var writer = new EncodedPacketWriter(packets);
            encoder.EncodeInto(MemoryMarshal.AsBytes(pcm), time,
                samples * TimeSpan.TicksPerSecond / settings.SampleRate - time, ref writer);
            return packets.Count;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            using (runtime) encoder.Dispose();
        }
    }
}
#endif
