using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Aom;

/// <summary>Encodes packed NV12 frames as AV1 using libaom.</summary>
/// <remarks>Call Encode and Dispose serially for each encoder instance.</remarks>
internal sealed unsafe class Av1MixerVideoEncoder : IVideoEncoder, IBufferedVideoEncoder, IEncoderTargetBitrate
{
    private const string Library = NativeLibraryNames.Aom;
    private readonly EncoderHandle encoder;
    private readonly int frameBytes;
    private readonly bool hlg;
    private bool drained;

    public Av1MixerVideoEncoder(int width, int height, int frameRate, int bitrate, uint? keyframeInterval, bool hlg = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 1000);
        if ((width & 1) != 0 || (height & 1) != 0)
            throw new ArgumentException("Packed NV12 and P010 require even width and height.");
        this.hlg = hlg;
        frameBytes = checked((width * height + width * (height / 2)) * (hlg ? 2 : 1));
        int kilobits = bitrate / 1000;
        TargetBitrate = kilobits * 1000;
        int error;
        bool customInterval = keyframeInterval is { } frames && frames != (uint)frameRate * 2;
        try
        {
            encoder = hlg
                ? hk_aom_encoder_create_hlg((uint)width, (uint)height, (uint)kilobits,
                    keyframeInterval ?? (uint)frameRate * 2, out error)
                : customInterval
                ? hk_aom_encoder_create_with_keyframe_interval((uint)width, (uint)height, (uint)kilobits, keyframeInterval!.Value, out error)
                : hk_aom_encoder_create((uint)width, (uint)height, (uint)frameRate, (uint)kilobits, out error);
        }
        catch (EntryPointNotFoundException exception) when (hlg)
        {
            throw new NotSupportedException("AV1 HLG encoding requires an updated hkaom.", exception);
        }
        catch (EntryPointNotFoundException exception) when (customInterval)
        {
            throw new NotSupportedException("Configurable AV1 keyframes require an updated hkaom.", exception);
        }
        if (encoder.IsInvalid)
        {
            encoder.Dispose();
            throw new InvalidOperationException($"libaom initialization failed ({error}).");
        }
    }

    private void EnsureActive()
    {
        ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
        if (drained) throw new InvalidOperationException("The AV1 encoder has been drained.");
    }

    /// <summary>Encodes one frame. Timestamp and duration are in 100 ns ticks.</summary>
    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> frame, long timestamp, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(frame, timestamp, duration, ref writer);
        return writer.Owned;
    }

    public void EncodeInto(ReadOnlySpan<byte> frame, long timestamp, long duration, ref EncodedPacketWriter writer)
    {
        EnsureActive();
        if (frame.Length != frameBytes)
            throw new ArgumentException(hlg ? "Expected a packed P010 frame." : "Expected a packed NV12 frame.", nameof(frame));
        ArgumentOutOfRangeException.ThrowIfNegative(timestamp);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(duration);
        fixed (byte* pixels = frame)
        {
            int error = hlg
                ? hk_aom_encoder_encode_hlg(encoder, pixels, timestamp, checked((uint)duration))
                : hk_aom_encoder_encode(encoder, pixels, timestamp, checked((uint)duration));
            if (error != 0)
                throw new InvalidOperationException($"libaom encoding failed ({error}).");
        }

        nint packet = hk_aom_encoder_next(encoder, out nuint size, out long pts, out int keyframe);
        while (packet != 0)
        {
            writer.Add(new ReadOnlySpan<byte>((void*)packet, checked((int)size)), pts, key: keyframe != 0);
            packet = hk_aom_encoder_next(encoder, out size, out pts, out keyframe);
        }
        GC.KeepAlive(encoder);
    }

    public int TargetBitrate { get; private set; }

    // RTMP derives the configuration from the first keyframe emitted by libaom.
    public byte[]? ReadSequenceHeader()
    {
        ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
        return null;
    }

    // The realtime libaom configuration disables lookahead.
    public IReadOnlyList<EncodedSample> Drain()
    {
        ObjectDisposedException.ThrowIf(encoder.IsClosed, this);
        drained = true;
        return [];
    }

    public int SetTargetBitrate(int bitrate)
    {
        EnsureActive();
        int kilobits = bitrate / 1000;
        if (kilobits < 1)
            throw new NotSupportedException("The native AV1 encoder requires at least 1 kbps.");

        int error;
        try { error = hk_aom_encoder_set_target_bitrate(encoder, (uint)kilobits); }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("Live AV1 bitrate changes require an updated hkaom.", exception);
        }
        if (error != 0)
            throw new NotSupportedException($"libaom rejected the new bitrate ({error}).");

        return TargetBitrate = kilobits * 1000;
    }

    public void RequestKeyFrame()
    {
        EnsureActive();
        try { hk_aom_encoder_request_keyframe(encoder); }
        catch (EntryPointNotFoundException exception)
        {
            throw new NotSupportedException("AV1 keyframe requests require an updated hkaom.", exception);
        }
    }

    public void Dispose() => encoder.Dispose();

    private sealed class EncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public EncoderHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            hk_aom_encoder_destroy(handle);
            return true;
        }
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern EncoderHandle hk_aom_encoder_create(uint width, uint height, uint fps, uint bitrate, out int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern EncoderHandle hk_aom_encoder_create_with_keyframe_interval(
        uint width, uint height, uint bitrate, uint keyframeInterval, out int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void hk_aom_encoder_request_keyframe(EncoderHandle state);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int hk_aom_encoder_set_target_bitrate(EncoderHandle state, uint bitrate);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern EncoderHandle hk_aom_encoder_create_hlg(
        uint width, uint height, uint bitrate, uint keyframeInterval, out int error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int hk_aom_encoder_encode_hlg(EncoderHandle state, byte* p010, long timestamp, uint duration);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int hk_aom_encoder_encode(EncoderHandle state, byte* nv12, long timestamp, uint duration);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern nint hk_aom_encoder_next(EncoderHandle state, out nuint size, out long timestamp, out int keyframe);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void hk_aom_encoder_destroy(nint state);
}
