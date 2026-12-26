using HaishinKit.Codecs.Aac;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.FdkAac;

// FDK-AAC 2.x uses 16-bit signed PCM by default. One TT_MP4_RAW input is a complete access unit.
internal sealed unsafe class FdkAacDecoder : IAudioDecoder, IBorrowedAacDecoder
{
#if WINDOWS
    internal const string Library = "libfdk-aac-2.dll";
#else
    internal const string Library = "libfdk-aac.so.2";
#endif
    internal static ReadOnlySpan<int> SampleRates => AacLc.SampleRates;

    private readonly byte[] configuration;
    private readonly int channels;
    private short[]? scratch;
    private DecoderHandle handle;
    public int SampleRate { get; }
    public int PlaybackChannels => 2;

    internal static bool IsAvailable
    {
        get
        {
            try
            {
                using var probe = new FdkAacDecoder([0x11, 0x90]);
                return true;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException
                or BadImageFormatException or InvalidOperationException or InvalidDataException)
            {
                return false;
            }
        }
    }

    internal FdkAacDecoder(ReadOnlySpan<byte> asc)
    {
        (SampleRate, channels) = AacLc.Parse(asc);
        if (channels == 1) scratch = new short[1024];
        configuration = asc[..2].ToArray();
        handle = Create();
    }

    private DecoderHandle Create()
    {
        var decoder = aacDecoder_Open(0, 1); // TT_MP4_RAW, one layer
        try
        {
            if (decoder.IsInvalid)
                throw new InvalidOperationException("FDK-AAC decoder initialization failed.");
            fixed (byte* bytes = configuration)
            {
                byte* config = bytes;
                int length = configuration.Length;
                if (aacDecoder_ConfigRaw(decoder, &config, &length) != 0)
                    throw new InvalidDataException("FDK-AAC rejected the AudioSpecificConfig.");
            }
            // The default PCM limiter holds 15 ms across packet boundaries.
            // Keep the decoded block aligned with the access unit's timestamp.
            if (aacDecoder_SetParam(decoder, 0x0004, 0) != 0) // AAC_PCM_LIMITER_ENABLE
                throw new InvalidOperationException("FDK-AAC could not disable limiter lookahead.");
            return decoder;
        }
        catch
        {
            decoder.Dispose();
            throw;
        }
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

        fixed (byte* source = packet)
        {
            byte* input = source;
            int length = packet.Length, remaining = length;
            if (aacDecoder_Fill(handle, &input, &length, &remaining) != 0 || remaining != 0)
            {
                Reset();
                return null;
            }
        }

        short[] pcm = AacLc.DecodeBuffer(channels, borrow, ref scratch);
        fixed (short* samples = pcm)
        {
            if (aacDecoder_DecodeFrame(handle, samples, pcm.Length, 0) != 0)
                return null;
        }
        StreamInfo* info = aacDecoder_GetStreamInfo(handle);
        if (info == null || info->Rate != SampleRate || info->FrameSize != 1024 || info->Channels != channels)
            throw new InvalidDataException("Decoded AAC does not match the configured PCM format.");
        GC.KeepAlive(handle);

        return pcm;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        var next = Create();
        handle.Dispose();
        handle = next;
    }

    public void Dispose() => handle.Dispose();

    private sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DecoderHandle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            aacDecoder_Close(handle);
            return true;
        }
    }

    // Only the first three fields of the library-owned CStreamInfo are read.
    [StructLayout(LayoutKind.Sequential)]
    private struct StreamInfo { public int Rate, FrameSize, Channels; }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern DecoderHandle aacDecoder_Open(int transport, uint layers);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int aacDecoder_SetParam(DecoderHandle decoder, int parameter, int value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int aacDecoder_ConfigRaw(DecoderHandle decoder, byte** config, int* length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int aacDecoder_Fill(DecoderHandle decoder, byte** data, int* size, int* valid);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int aacDecoder_DecodeFrame(DecoderHandle decoder, short* samples, int count, uint flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern StreamInfo* aacDecoder_GetStreamInfo(DecoderHandle decoder);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void aacDecoder_Close(nint decoder);
}
