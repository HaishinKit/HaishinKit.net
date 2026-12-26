using HaishinKit.Interop.Windows;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class MediaFoundationAudioCodec : MfCodec
{
    public const int BlockSamples = 1024;
    private static readonly Guid PayloadType = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    private static readonly Guid UserData = new("b6bc765f-4c3b-40a4-bd51-2535b66fe09d");

    /// <summary>Creates an AAC-LC encoder for 44.1 or 48 kHz mono or stereo PCM.</summary>
    public MediaFoundationAudioCodec(int bitrate, int sampleRate, int channels) : base(Mf.AudioEncoder,
        transform => Configure(transform, bitrate, sampleRate, channels)) { }

    internal void EncodeInto(ReadOnlySpan<byte> data, long time, long duration, ref EncodedPacketWriter writer) =>
        Push(data, time, duration, ref writer);

    public byte[] ReadAudioSpecificConfig()
    {
        using ComObject type = Mf.GetOutputType(Transform);
        byte[]? data = Mf.ReadBlob(type.Pointer, UserData);
        // MF_MT_USER_DATA contains the 12-byte HEAACWAVEINFO extension, then the AAC config.
        return data is { Length: > 12 } ? data[12..] : throw new InvalidOperationException("Missing AAC decoder configuration.");
    }

    private static void Configure(nint transform, int bitrate, int sampleRate, int channels)
    {
        if (sampleRate is not (44_100 or 48_000))
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels));
        using var input = MfMediaType.CreatePcmType((uint)sampleRate, (uint)channels);
        Mf.SetType(transform, input.Pointer, input: true);

        using ComObject output = Mf.CreateType();
        SetAacType(output.Pointer, bitrate, sampleRate, channels);
        Mf.SetType(transform, output.Pointer, input: false);
    }

    internal static void SetAacType(nint type, int bitrate, int sampleRate, int channels,
        ReadOnlySpan<byte> decoderConfiguration = default)
    {
        MfMediaType.SetAudioType(type, 0x1610, (uint)sampleRate, (uint)channels); // AAC
        Mf.SetUInt32(type, MfMediaType.BytesPerSecond, checked((uint)(bitrate / 8)));
        Mf.SetUInt32(type, PayloadType, 0); // Raw AAC
        if (!decoderConfiguration.IsEmpty)
        {
            // The HEAACWAVEINFO extension precedes AudioSpecificConfig on an AAC media type.
            byte[] userData = new byte[12 + decoderConfiguration.Length];
            decoderConfiguration.CopyTo(userData.AsSpan(12));
            Mf.SetBlob(type, UserData, userData);
        }
    }
}
