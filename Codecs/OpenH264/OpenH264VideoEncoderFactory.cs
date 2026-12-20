using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.OpenH264;

internal sealed class OpenH264VideoEncoderFactory : IVideoEncoderFactory
{
    public string Identifier => "openh264";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsLinux() && codec == VideoStreamCodec.H264AnnexB;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (settings.Width is < 16 or > 4096 || settings.Height is < 16 or > 4096 ||
            ((settings.Width | settings.Height) & 1) != 0 || settings.FrameRate is < 1 or > 60)
            throw new NotSupportedException("OpenH264 requires even NV12 dimensions (16–4096) and 1–60 fps.");
        if (settings.H264Profile is not (null or 66 or 77 or 100) ||
            settings.H264Level is { } requestedLevel && !VideoEncoderOptions.SupportsLevel(requestedLevel))
            throw new NotSupportedException("Unsupported OpenH264 profile or level.");
        if (settings.GopSize is 0 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(settings.GopSize));
        try { return new Encoder(settings); }
        catch (EntryPointNotFoundException error) when (settings.H264Level != null)
        {
            throw new NotSupportedException("Rebuild libhkopenh264 for explicit AVC levels.", error);
        }
        catch (EntryPointNotFoundException error) when (settings.FrameRate > 30 || settings.H264Profile is 77 or 100)
        {
            if (settings.FrameRate != 60 || settings.H264Profile is 77 or 100)
                throw new NotSupportedException("Rebuild libhkopenh264 for Main, High and 31–59 fps.", error);

            var slower = settings with { FrameRate = 30, Bitrate = settings.Bitrate / 2, GopSize = settings.GopSize ?? 120 };
            if (slower.Bitrate < 1) throw new ArgumentOutOfRangeException(nameof(settings.Bitrate));
            return new DoubleRateEncoder(new Encoder(slower));
        }
    }

    // Only the legacy bridge needs the half-speed codec clock for 60 fps Baseline.
    private sealed class DoubleRateEncoder(IVideoEncoder inner) : IVideoEncoder
    {
        public byte[]? ReadSequenceHeader() => inner.ReadSequenceHeader();
        public void RequestKeyFrame() => inner.RequestKeyFrame();
        public int SetTargetBitrate(int bitrate)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 2);
            return checked(inner.SetTargetBitrate(bitrate / 2) * 2);
        }
        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
        {
            var result = inner.Encode(nv12, checked(time * 2), checked(duration * 2));
            if (result.Count == 0) return [];
            return [result.Single() with { Timestamp = time, DecodeTimestamp = time }];
        }
        public IReadOnlyList<EncodedSample> Drain() => inner.Drain();
        public void Dispose() => inner.Dispose();
    }

    private sealed unsafe class Encoder : IVideoEncoder, IBufferedVideoEncoder
    {
        private readonly EncoderHandle handle;
        private readonly int frameBytes;
        private bool drained;
        private bool forceIdr;

        public Encoder(VideoEncoderSettings settings)
        {
            frameBytes = settings.Width * settings.Height * 3 / 2;
            uint gop = settings.GopSize ?? (uint)(2 * settings.FrameRate);
            handle = settings.H264Level is { } level
                ? CreateNativeV3(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, gop, settings.H264Profile ?? 66, (int)level)
                : settings.FrameRate > 30 || settings.H264Profile is 77 or 100
                    ? CreateNativeV2(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, gop, settings.H264Profile ?? 66)
                    : CreateNative(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, gop);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                if (settings.H264Level != null)
                    throw new NotSupportedException("OpenH264 could not negotiate the requested AVC level.");
                throw new InvalidOperationException("OpenH264 could not initialize the requested encoder.");
            }
        }

        private void EnsureActive()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("The OpenH264 encoder has already been drained.");
        }

        public byte[] ReadSequenceHeader()
        {
            EnsureActive();
            EncodedPacketWriter writer = default;
            Read(default, 0, ref writer);
            return writer.Single?.Data ?? [];
        }

        public unsafe IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeInto(nv12, time, duration, ref writer);
            return writer.Owned;
        }

        public unsafe void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer)
        {
            EnsureActive();
            if (nv12.Length != frameBytes)
                throw new ArgumentException("Expected one tightly packed NV12 frame.", nameof(nv12));
            if (Read(nv12, time, ref writer)) forceIdr = false;
        }

        private bool Read(ReadOnlySpan<byte> pixels, long time, ref EncodedPacketWriter writer)
        {
            fixed (byte* input = pixels)
            {
                int length = EncodeNative(handle, input, pixels.Length, time / TimeSpan.TicksPerMillisecond,
                    forceIdr ? 1 : 0, out byte* data, out int idr);
                if (length < 0) throw new InvalidOperationException("OpenH264 encoding failed.");
                if (length != 0) writer.Add(new ReadOnlySpan<byte>(data, length), time, time, idr != 0);
                GC.KeepAlive(handle);
                return length != 0 && idr != 0;
            }
        }

        public void RequestKeyFrame()
        {
            EnsureActive();
            forceIdr = true;
        }

        public int SetTargetBitrate(int bitrate)
        {
            EnsureActive();
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
            int applied = ChangeBitrate(handle, bitrate);
            if (applied <= 0) throw new InvalidOperationException("OpenH264 rejected the bitrate change.");
            return applied;
        }

        public IReadOnlyList<EncodedSample> Drain()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            drained = true;
            return []; // Single-layer real-time OpenH264 has no reordered frames.
        }

        public void Dispose() => handle.Dispose();
    }

    private sealed class EncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private EncoderHandle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            DestroyNative(handle);
            return true;
        }
    }

    private const string Library = "hkopenh264";

    [DllImport(Library, EntryPoint = "hk_openh264_encoder_create")]
    private static extern EncoderHandle CreateNative(int width, int height, int fps, int bitrate, uint gop);

    [DllImport(Library, EntryPoint = "hk_openh264_encoder_create_v2")]
    private static extern EncoderHandle CreateNativeV2(int width, int height, int fps, int bitrate, uint gop, int profile);

    [DllImport(Library, EntryPoint = "hk_openh264_encoder_create_v3")]
    private static extern EncoderHandle CreateNativeV3(int width, int height, int fps, int bitrate, uint gop, int profile, int level);

    [DllImport(Library, EntryPoint = "hk_openh264_encoder_destroy")]
    private static extern void DestroyNative(nint encoder);

    [DllImport(Library, EntryPoint = "hk_openh264_encoder_bitrate")]
    private static extern int ChangeBitrate(EncoderHandle encoder, int bitrate);

    [DllImport(Library, EntryPoint = "hk_openh264_encode")]
    private static extern unsafe int EncodeNative(EncoderHandle encoder, byte* pixels, int length,
        long milliseconds, int forceIdr, out byte* data, out int key);
}
