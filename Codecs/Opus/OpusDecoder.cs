using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Opus;

internal sealed unsafe class OpusDecoder : IDisposable
{
    // Opus permits up to 120 ms in a packet at 48 kHz.
    internal const int MaxSamplesPerChannel = 5760;

    private readonly DecoderHandle decoder;
    private readonly int channels;

    public OpusDecoder(int channels = 2)
    {
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels));
        this.channels = channels;
        decoder = Create(48000, channels, out int result);
        if (result < 0 || decoder.IsInvalid)
        {
            decoder.Dispose();
            throw new IOException($"libopus decoder initialization failed ({result}).");
        }
    }

    public short[]? Decode(ReadOnlySpan<byte> packet)
    {
        Span<short> pcm = stackalloc short[MaxSamplesPerChannel * channels];
        int samples = Decode(packet, pcm);
        return samples > 0 ? pcm[..samples].ToArray() : null;
    }

    public int Decode(ReadOnlySpan<byte> packet, Span<short> pcm)
    {
        int capacity = Math.Min(MaxSamplesPerChannel, pcm.Length / channels);
        fixed (byte* data = packet)
        fixed (short* output = pcm)
        {
            int samples = DecodePacket(decoder, data, packet.Length, output, capacity, 0);
            return samples > 0 ? samples * channels : 0;
        }
    }

    internal void Reset()
    {
        int result = ResetState(decoder, 4028); // OPUS_RESET_STATE
        if (result < 0)
            throw new IOException($"libopus decoder reset failed ({result}).");
    }

    public void Dispose() => decoder.Dispose();

    private sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DecoderHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            Destroy(handle);
            return true;
        }
    }

    [DllImport(NativeLibraryNames.Opus, EntryPoint = "opus_decoder_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern DecoderHandle Create(int rate, int channels, out int result);

    [DllImport(NativeLibraryNames.Opus, EntryPoint = "opus_decode", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DecodePacket(DecoderHandle decoder, byte* data, int size, short* output, int capacity, int fec);

    [DllImport(NativeLibraryNames.Opus, EntryPoint = "opus_decoder_ctl", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ResetState(DecoderHandle decoder, int request);

    [DllImport(NativeLibraryNames.Opus, EntryPoint = "opus_decoder_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Destroy(nint decoder);
}
