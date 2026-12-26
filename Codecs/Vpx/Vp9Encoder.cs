using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Vpx;

/// <summary>Encodes packed NV12 frames as VP9 or VP8 using libvpx.</summary>
public sealed unsafe class Vp9Encoder : IDisposable
{
    private const string Library = NativeLibraryNames.Vpx;
    private readonly object gate = new();
    private readonly EncoderHandle encoder;
    private readonly int frameBytes;
    internal bool IsDisposed => encoder.IsClosed;

    public Vp9Encoder(int width, int height, int frameRate, int bitrateKbps)
        : this(width, height, frameRate, bitrateKbps, vp8: false) { }

    public Vp9Encoder(int width, int height, int frameRate, int bitrateKbps, bool vp8)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrateKbps);
        if ((width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("Packed NV12 requires even width and height.");
        frameBytes = checked(width * height + width * (height / 2));
        encoder = vp8
            ? vpx_encoder_create_vp8((uint)width, (uint)height, (uint)frameRate, (uint)bitrateKbps, out int error)
            : vpx_encoder_create((uint)width, (uint)height, (uint)frameRate, (uint)bitrateKbps, out error);
        if (encoder.IsInvalid)
        {
            encoder.Dispose();
            throw new InvalidOperationException($"libvpx initialization failed ({error}).");
        }
    }

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long timestamp, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(nv12, timestamp, duration, ref writer);
        return writer.Owned;
    }

    internal void EncodeInto(ReadOnlySpan<byte> nv12, long timestamp, long duration, ref EncodedPacketWriter writer)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
            if (nv12.Length != frameBytes)
                throw new ArgumentException("Expected a packed NV12 frame.", nameof(nv12));
            fixed (byte* pixels = nv12)
            {
                int error = vpx_encoder_encode(encoder, pixels, timestamp, checked((uint)duration));
                if (error != 0)
                    throw new InvalidOperationException($"libvpx encoding failed ({error}).");
            }

            nint packet = vpx_encoder_next(encoder, out nuint size, out long pts, out int keyframe);
            while (packet != 0)
            {
                writer.Add(new ReadOnlySpan<byte>((void*)packet, checked((int)size)), pts, key: keyframe != 0);
                packet = vpx_encoder_next(encoder, out size, out pts, out keyframe);
            }
            GC.KeepAlive(encoder);
        }
    }

    internal static void RequireFeedbackSupport()
    {
        try
        {
            if (hkvpx_encoder_feedback_version() < 1)
                throw new NotSupportedException("Managed VP8/VP9 requires hkvpx.dll with encoder feedback support.");
        }
        catch (EntryPointNotFoundException error)
        {
            throw new NotSupportedException("Managed VP8/VP9 requires hkvpx.dll with encoder feedback support.", error);
        }
    }

    internal int GetTargetBitrate()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
            return checked((int)hkvpx_encoder_get_bitrate(encoder) * 1000);
        }
    }

    internal int SetTargetBitrate(int bitrateKbps)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
            int error = hkvpx_encoder_set_bitrate(encoder, (uint)bitrateKbps);
            const int incapable = 4, invalidParameter = 8;
            if (error is incapable or invalidParameter)
                throw new NotSupportedException($"libvpx rejected the bitrate change ({error}).");
            if (error != 0)
                throw new InvalidOperationException($"libvpx failed to update the bitrate ({error}).");
            return checked((int)hkvpx_encoder_get_bitrate(encoder) * 1000);
        }
    }

    internal void RequestKeyFrame()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
            hkvpx_encoder_request_keyframe(encoder);
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int hkvpx_encoder_feedback_version();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int hkvpx_encoder_set_bitrate(EncoderHandle state, uint bitrate);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern uint hkvpx_encoder_get_bitrate(EncoderHandle state);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void hkvpx_encoder_request_keyframe(EncoderHandle state);

    public void Dispose()
    {
        lock (gate)
            encoder.Dispose();
    }

    private sealed class EncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public EncoderHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            vpx_encoder_destroy(handle);
            return true;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern EncoderHandle vpx_encoder_create(uint width, uint height, uint fps, uint bitrate, out int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern EncoderHandle vpx_encoder_create_vp8(uint width, uint height, uint fps, uint bitrate, out int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int vpx_encoder_encode(EncoderHandle state, byte* nv12, long timestamp, uint duration);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint vpx_encoder_next(EncoderHandle state, out nuint size, out long timestamp, out int keyframe);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void vpx_encoder_destroy(nint state);
}
