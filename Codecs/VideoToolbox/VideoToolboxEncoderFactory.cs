using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.VideoToolbox;

internal sealed class VideoToolboxEncoderFactory(bool requireHardware = false) : IVideoEncoderFactory
{
    public string Identifier => requireHardware ? "video-toolbox-hardware" : "video-toolbox";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB];

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsMacOS() && codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        CreateEncoder(codec, settings, hlg: false, requireHardware);

    internal static IVideoEncoder CreateEncoder(VideoStreamCodec codec, VideoEncoderSettings settings, bool hlg, bool hardware = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (hlg && codec != VideoStreamCodec.HevcAnnexB)
            throw new NotSupportedException("VideoToolbox HLG requires HEVC Main10.");
        if (((settings.Width | settings.Height) & 1) != 0 ||
            settings.H264Profile is not (null or 66 or 77 or 100) ||
            settings.H264Level is { } requestedLevel && !VideoEncoderOptions.SupportsLevel(requestedLevel) ||
            codec == VideoStreamCodec.HevcAnnexB && (settings.H264Profile != null || settings.H264Level != null))
            throw new NotSupportedException(hlg
                ? "VideoToolbox HLG requires even P010 dimensions without AVC profile or level options."
                : "VideoToolbox requires even NV12 dimensions and a supported AVC profile and level or HEVC Main without AVC options.");
        if (settings.GopSize is 0 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(settings.GopSize));
        return new Encoder(codec, settings, hlg, hardware);
    }

    private sealed unsafe class Encoder : IVideoEncoder, IBufferedVideoEncoder, IGpuVideoEncoder, IBufferedGpuVideoEncoder
    {
        private readonly EncoderHandle handle;
        private readonly int frameBytes;
        private readonly bool hlg, hardware;
        private readonly VideoStreamCodec codec;
        private readonly VideoEncoderSettings settings;
        private int bitrate;
        private byte[]? sequenceHeader;
        private bool encoded;
        private bool forceKey;
        private bool drained;

        public Encoder(VideoStreamCodec codec, VideoEncoderSettings settings, bool hlg = false, bool hardware = false)
        {
            this.codec = codec;
            this.settings = settings;
            bitrate = settings.Bitrate;
            this.hlg = hlg;
            this.hardware = hardware;
            frameBytes = checked(settings.Width * settings.Height * 3 / (hlg ? 1 : 2));
            try
            {
                int gop = settings.GopSize is { } size ? checked((int)size) : checked(2 * settings.FrameRate);
                GpuVideoDevices.Bind();
                int status = hlg && hardware
                    ? CreateNativeHlgHardware(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, gop, out nint native)
                    : hlg
                        ? CreateNativeHlg(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, gop, out native)
                    : settings.H264Level != null || settings.MaxBFrames > 0
                        ? CreateNativeV3(codec == VideoStreamCodec.HevcAnnexB ? 1 : 0, settings.Width, settings.Height,
                            settings.FrameRate, settings.Bitrate, gop, settings.H264Profile ?? (settings.MaxBFrames > 0 ? 77 : 66),
                            (int)(settings.H264Level ?? 0), settings.MaxBFrames, hardware ? 1 : 0, out native)
                    : hardware
                        ? CreateHardwareNative(codec == VideoStreamCodec.HevcAnnexB ? 1 : 0, settings.Width, settings.Height,
                            settings.FrameRate, settings.Bitrate, gop, settings.H264Profile ?? 66, out native)
                        : CreateNativeV2(codec == VideoStreamCodec.HevcAnnexB ? 1 : 0, settings.Width, settings.Height,
                            settings.FrameRate, settings.Bitrate, gop, settings.H264Profile ?? 66, out native);
                if (status is -12900 or -12902 && (settings.H264Level != null || settings.MaxBFrames > 0))
                    throw new NotSupportedException($"VideoToolbox rejected the requested encoding options (OSStatus {status}).");
                Check(status, "session setup");
                handle = new EncoderHandle(native);
            }
            catch (EntryPointNotFoundException error) when (hlg)
            {
                throw new NotSupportedException("Rebuild libhkvt.dylib with HEVC HLG support.", error);
            }
            catch (EntryPointNotFoundException error) when (settings.H264Level != null || settings.MaxBFrames > 0)
            {
                throw new NotSupportedException("Rebuild libhkvt.dylib for explicit AVC levels and B-frames.", error);
            }
            catch (DllNotFoundException error)
            {
                throw new NotSupportedException("The macOS VideoToolbox encoder requires libhkvt.dylib.", error);
            }
        }

        public byte[]? ReadSequenceHeader()
        {
            EnsureActive();
            if (codec != VideoStreamCodec.H264AnnexB) return null;
            if (sequenceHeader is null)
            {
                try
                {
                    // An optional header must not prevent in-band RTMP/SRT/recording startup
                    // when a second compression session is unavailable or drops its probe frame.
                    using var probe = new Encoder(codec, settings, hardware: hardware);
                    if (bitrate != settings.Bitrate) probe.SetTargetBitrate(bitrate);
                    var black = new byte[frameBytes];
                    black.AsSpan(0, settings.Width * settings.Height).Fill(16);
                    black.AsSpan(settings.Width * settings.Height).Fill(128);
                    var packets = probe.Encode(black, 0, TimeSpan.TicksPerSecond / settings.FrameRate);
                    if (settings.MaxBFrames > 0 && packets.Count == 0) packets = probe.Drain();
                    if (packets.Count == 1) sequenceHeader = ParameterSets(packets[0].Data);
                }
                catch (InvalidOperationException) { return null; }
            }
            return sequenceHeader?.ToArray();
        }

        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeInto(nv12, time, duration, ref writer);
            return writer.Owned;
        }

        public void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer)
        {
            EnsureActive();
            if (nv12.Length != frameBytes)
                throw new ArgumentException(hlg ? "Expected one tightly packed P010 frame." : "Expected one tightly packed NV12 frame.", nameof(nv12));
            fixed (byte* input = nv12)
            {
                int status = EncodeNative(handle, input, time, duration, forceKey ? 1 : 0,
                    out nint output, out int length, out int key);
                Check(status, "encode");
                Receive(output, length, key, time, ref writer);
            }
        }

        public bool CanEncode(GpuVideoFrame frame) => !drained && !handle.IsClosed &&
            frame is AppleVideoFrame apple && !apple.Image.IsClosed &&
            frame.Width == settings.Width && frame.Height == settings.Height &&
            frame.Format == (hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601);

        public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeGpuInto(frame, time, duration, ref writer);
            return writer.Owned;
        }

        public void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            EnsureActive();
            if (!CanEncode(frame)) throw new ArgumentException("Incompatible IOSurface.", nameof(frame));
            Check(EncodeSurfaceNative(handle, ((AppleVideoFrame)frame).Image, time, duration, forceKey ? 1 : 0,
                out nint output, out int length, out int key), "encode surface");
            Receive(output, length, key, time, ref writer);
        }

        private void Receive(nint output, int length, int key, long time, ref EncodedPacketWriter writer)
        {
            if (settings.MaxBFrames > 0)
            {
                forceKey = false;
                TakePackets(false, ref writer);
                return;
            }
            if (output == 0) return;
            if (key != 0) forceKey = false;
            CopyPacket(output, length, key, time, time, ref writer);
        }

        private void TakePackets(bool flush, ref EncodedPacketWriter writer)
        {
            while (true)
            {
                Check(TakeNative(handle, flush ? 1 : 0, out nint output, out int length, out int key,
                    out long pts, out long dts), "read reordered output");
                if (output == 0) return;
                CopyPacket(output, length, key, pts, dts, ref writer);
                flush = false;
            }
        }

        private void CopyPacket(nint output, int length, int key, long pts, long dts, ref EncodedPacketWriter writer)
        {
            try
            {
                var data = new ReadOnlySpan<byte>((void*)output, length);
                encoded = true;
                if (key != 0 && codec == VideoStreamCodec.H264AnnexB && ParameterSets(data, sequenceHeader) is { } parameters)
                    sequenceHeader = parameters;
                writer.Add(data, pts, dts, key != 0);
            }
            finally { FreeNative(output); }
        }

        public int SetTargetBitrate(int bitrate)
        {
            EnsureActive();
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
            Check(SetNativeBitrate(handle, bitrate), "bitrate change");
            this.bitrate = bitrate;
            if (!encoded) sequenceHeader = null;
            return bitrate;
        }

        public void RequestKeyFrame()
        {
            EnsureActive();
            forceKey = true;
        }

        public IReadOnlyList<EncodedSample> Drain()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) return [];
            drained = true;
            if (settings.MaxBFrames == 0) return [];
            EncodedPacketWriter writer = default;
            TakePackets(true, ref writer);
            return writer.Owned;
        }

        public void Dispose() => handle.Dispose();

        private static byte[]? ParameterSets(ReadOnlySpan<byte> annexB, byte[]? previous = null)
        {
            // Compare in place on repeating IDRs. Keep an independent copy only when SPS/PPS change.
            int size = 0;
            bool sps = false, pps = false, same = previous != null;
            int start = FindStartCode(annexB, 0, out int prefix);
            while (prefix != 0)
            {
                int payload = start + prefix;
                int next = FindStartCode(annexB, payload, out int nextPrefix);
                if (payload < next && (annexB[payload] & 31) is 7 or 8)
                {
                    sps |= (annexB[payload] & 31) == 7;
                    pps |= (annexB[payload] & 31) == 8;
                    int count = next - payload;
                    same = same && previous!.Length >= size + 4 + count &&
                        previous.AsSpan(size + 4, count).SequenceEqual(annexB[payload..next]);
                    size += count + 4;
                }
                start = next; prefix = nextPrefix;
            }
            if (!sps || !pps) return null;
            if (same && previous!.Length == size) return previous;
            var output = new byte[size];
            int offset = 0;
            start = FindStartCode(annexB, 0, out prefix);
            while (prefix != 0)
            {
                int payload = start + prefix;
                int next = FindStartCode(annexB, payload, out int nextPrefix);
                if (payload < next && (annexB[payload] & 31) is 7 or 8)
                {
                    output[offset + 3] = 1;
                    annexB[payload..next].CopyTo(output.AsSpan(offset + 4));
                    offset += 4 + next - payload;
                }
                start = next; prefix = nextPrefix;
            }
            return output;
        }

        private static int FindStartCode(ReadOnlySpan<byte> data, int start, out int prefix)
        {
            for (int i = start; i + 2 < data.Length; i++)
            {
                if (data[i] != 0 || data[i + 1] != 0) continue;
                if (data[i + 2] == 1) { prefix = 3; return i; }
                if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1) { prefix = 4; return i; }
            }
            prefix = 0;
            return data.Length;
        }

        private void EnsureActive()

        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained)
                throw new InvalidOperationException("The VideoToolbox encoder has already been drained.");
        }
    }

    private static void Check(int status, string operation)
    {
        if (status != 0)
            throw new InvalidOperationException($"VideoToolbox {operation} failed with OSStatus {status}.");
    }

    private sealed class EncoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public EncoderHandle(nint native) : base(ownsHandle: true) => SetHandle(native);

        protected override bool ReleaseHandle()
        {
            DestroyNative(handle);
            return true;
        }
    }

    private const string Library = "hkvt";

    [DllImport(Library, EntryPoint = "hk_vt_create_hevc_hlg")]
    private static extern int CreateNativeHlg(int width, int height, int fps, int bitrate, int gop, out nint handle);

    [DllImport(Library, EntryPoint = "hk_vt_create_hevc_hlg_hardware")]
    private static extern int CreateNativeHlgHardware(int width, int height, int fps, int bitrate, int gop, out nint handle);

    [DllImport(Library, EntryPoint = "hk_vt_create_hardware")]
    private static extern int CreateHardwareNative(int hevc, int width, int height, int fps, int bitrate, int gop, int profile, out nint handle);

    [DllImport(Library, EntryPoint = "hk_vt_create_v2")]
    private static extern int CreateNativeV2(int hevc, int width, int height, int fps, int bitrate, int gop, int profile, out nint handle);

    [DllImport(Library, EntryPoint = "hk_vt_create_v3")]
    private static extern int CreateNativeV3(int hevc, int width, int height, int fps, int bitrate, int gop, int profile,
        int level, int maxBFrames, int hardware, out nint handle);

    [DllImport(Library, EntryPoint = "hk_vt_take")]
    private static extern int TakeNative(EncoderHandle handle, int flush, out nint output, out int length, out int key,
        out long pts, out long dts);

    [DllImport(Library, EntryPoint = "hk_vt_destroy")]
    private static extern void DestroyNative(nint handle);

    [DllImport(Library, EntryPoint = "hk_vt_bitrate")]
    private static extern int SetNativeBitrate(EncoderHandle handle, int bitrate);

    [DllImport(Library, EntryPoint = "hk_vt_encode_surface")]
    private static extern int EncodeSurfaceNative(EncoderHandle handle, SafeHandle image, long pts, long duration, int forceKey,
        out nint output, out int length, out int key);

    [DllImport(Library, EntryPoint = "hk_vt_encode")]
    private static extern unsafe int EncodeNative(EncoderHandle handle, byte* input, long pts, long duration, int forceKey,
        out nint output, out int length, out int key);

    [DllImport(Library, EntryPoint = "hk_vt_free")]
    private static extern void FreeNative(nint output);
}
