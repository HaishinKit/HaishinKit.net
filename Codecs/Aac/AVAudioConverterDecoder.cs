using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Aac;

// Matches the portable AAC playback contract: original coded PCM plus stereo playback PCM.
internal sealed unsafe class AVAudioConverterDecoder : IAudioDecoder, IBorrowedAacDecoder
{
    private const string Library = "hkaac";
    private readonly int channels;
    private short[]? scratch;
    private DecoderHandle handle;
    public int SampleRate { get; }
    public int PlaybackChannels => 2;

    internal static bool IsAvailable
    {
        get
        {
            try { using var decoder = new AVAudioConverterDecoder([0x11, 0x90]); return true; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or
                BadImageFormatException or InvalidOperationException) { return false; }
        }
    }

    internal AVAudioConverterDecoder(ReadOnlySpan<byte> asc)
    {
        (SampleRate, channels) = AacLc.Parse(asc);
        if (channels == 1) scratch = new short[1024];
        handle = Create();
    }

    private DecoderHandle Create()
    {
        int status = CreateNative(SampleRate, channels, out nint native);
        var result = new DecoderHandle(native);
        if (status != 0 || result.IsInvalid)
        {
            result.Dispose();
            throw new InvalidOperationException("AVAudioConverter AAC decoder initialization failed.");
        }
        return result;
    }

    public short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> codedPcm, out int codedChannels)
    {
        var pcm = DecodePcm(packet, borrow: false);
        codedPcm = pcm;
        codedChannels = channels;
        return pcm is null ? null : AacLc.Playback(pcm, channels);
    }

    public ReadOnlySpan<short> DecodeBorrowed(ReadOnlySpan<byte> packet, out int codedChannels)
    {
        codedChannels = channels;
        return DecodePcm(packet, borrow: true);
    }

    private short[]? DecodePcm(ReadOnlySpan<byte> packet, bool borrow)
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        if (packet.IsEmpty) return null;
        short[] pcm = AacLc.DecodeBuffer(channels, borrow, ref scratch);
        fixed (byte* input = packet)
        fixed (short* output = pcm)
        {
            if (DecodeNative(handle, input, packet.Length, output, pcm.Length, out int count) != 0) return null;
            if (count != pcm.Length) throw new InvalidDataException("Decoded AAC does not match its configured PCM format.");
        }
        return pcm;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        var replacement = Create();
        handle.Dispose();
        handle = replacement;
    }

    public void Dispose() => handle.Dispose();

    private sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal DecoderHandle(nint native) : base(true) => SetHandle(native);
        protected override bool ReleaseHandle() { DestroyNative(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "hk_aac_decoder_create")]
    private static extern int CreateNative(int rate, int channels, out nint handle);
    [DllImport(Library, EntryPoint = "hk_aac_decoder_decode")]
    private static extern int DecodeNative(DecoderHandle handle, byte* input, int length, short* output, int capacity, out int count);
    [DllImport(Library, EntryPoint = "hk_aac_decoder_destroy")]
    private static extern void DestroyNative(nint handle);
}
