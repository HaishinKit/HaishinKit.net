using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Opus;

/// <summary>Encodes 20 ms blocks of interleaved 48 kHz PCM16 using libopus.</summary>
public sealed unsafe class OpusEncoder : IAudioEncoder, IBorrowedAudioEncoder
{
    public const int SampleRate = 48_000;
    public const int FrameSamples = 960;

    private readonly EncoderHandle encoder;
    private readonly int channels;
    private readonly int lookahead;

    public OpusEncoder(int channels = 2, int bitrate = 128_000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channels, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 500);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bitrate, 512_000);
        this.channels = channels;
        encoder = Native.Create(SampleRate, channels, 2049, out int error); // OPUS_APPLICATION_AUDIO
        try
        {
            Check(error);
            Check(Native.SetControl(encoder, 4002, bitrate)); // OPUS_SET_BITRATE_REQUEST
            Check(Native.GetControl(encoder, 4027, out lookahead)); // OPUS_GET_LOOKAHEAD_REQUEST
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    /// <summary>Encoder delay in samples at 48 kHz.</summary>
    public int Lookahead => lookahead;

    int IAudioEncoder.SamplesPerFrame => FrameSamples;

    public AudioStreamFormat GetStreamFormat()
    {
        byte[] header = new byte[19];
        "OpusHead"u8.CopyTo(header);
        header[8] = 1;
        header[9] = (byte)channels;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), checked((ushort)lookahead));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), SampleRate);
        return new(AudioStreamCodec.Opus, SampleRate, channels, header);
    }

    private readonly byte[] packet = new byte[1276];
    public byte[] Encode(ReadOnlySpan<short> pcm) => EncodePacket(pcm).ToArray();

    ReadOnlyMemory<byte> IBorrowedAudioEncoder.EncodeBorrowed(ReadOnlySpan<short> pcm) => EncodePacket(pcm);

    private ReadOnlyMemory<byte> EncodePacket(ReadOnlySpan<short> pcm)
    {
        ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
        if (pcm.Length != FrameSamples * channels)
            throw new ArgumentException("Expected 20 ms of interleaved PCM16.", nameof(pcm));
        fixed (short* input = pcm)
        fixed (byte* output = packet)
        {
            int size = Native.Encode(encoder, input, FrameSamples, output, packet.Length);
            Check(size);
            return packet.AsMemory(0, size);
        }
    }

    public void Dispose() => encoder.Dispose();

    private static void Check(int result)
    {
        if (result < 0)
            throw new InvalidOperationException($"libopus returned error {result}.");
    }

    private sealed class EncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public EncoderHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            Native.Destroy(handle);
            return true;
        }
    }

    private static class Native
    {
        private const string Library = NativeLibraryNames.Opus;

        [DllImport(Library, EntryPoint = "opus_encoder_create", CallingConvention = CallingConvention.Cdecl)]
        public static extern EncoderHandle Create(int sampleRate, int channels, int application, out int error);

        [DllImport(Library, EntryPoint = "opus_encoder_ctl", CallingConvention = CallingConvention.Cdecl)]
        private static extern int SetControlDirect(EncoderHandle encoder, int request, int value);

        [DllImport(Library, EntryPoint = "opus_encoder_ctl", CallingConvention = CallingConvention.Cdecl)]
        private static extern int GetControlDirect(EncoderHandle encoder, int request, out int value);

        [DllImport("hkopus", EntryPoint = "hk_opus_encoder_set", CallingConvention = CallingConvention.Cdecl)]
        private static extern int SetControlMac(EncoderHandle encoder, int request, int value);

        [DllImport("hkopus", EntryPoint = "hk_opus_encoder_get", CallingConvention = CallingConvention.Cdecl)]
        private static extern int GetControlMac(EncoderHandle encoder, int request, out int value);

        public static int SetControl(EncoderHandle encoder, int request, int value) =>
            OperatingSystem.IsMacOS() ? SetControlMac(encoder, request, value) : SetControlDirect(encoder, request, value);

        public static int GetControl(EncoderHandle encoder, int request, out int value) =>
            OperatingSystem.IsMacOS() ? GetControlMac(encoder, request, out value) : GetControlDirect(encoder, request, out value);

        [DllImport(Library, EntryPoint = "opus_encode", CallingConvention = CallingConvention.Cdecl)]
        public static extern int Encode(EncoderHandle encoder, short* pcm, int frameSize, byte* packet, int capacity);

        [DllImport(Library, EntryPoint = "opus_encoder_destroy", CallingConvention = CallingConvention.Cdecl)]
        public static extern void Destroy(nint encoder);
    }
}
