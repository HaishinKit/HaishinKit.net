using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Graphics;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs;

// NVENC and VA-API own the input state, including failed flushes. Wrappers
// must check it before opening a probe or reporting an incompatible image.
internal interface INativeHardwareEncoder : IVideoEncoder
{
    void Check(bool allowDrained = false);
}

// Synchronous hkvideo_hw bridge for Linux VA-API and Windows/Linux NVENC.
// The public factories restrict platform and codec selection before calling us.
internal static class NativeHardwareVideoEncoder
{
    internal static bool IsAvailable(string backend, VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        using var probe = Open(backend, codec, settings, out _);
        return probe != null;
    }

    internal static IVideoEncoder Create(string backend, VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        var handle = Open(backend, codec, settings, out var libraryError) ??
            throw new NotSupportedException($"{backend} could not open {codec}. Check hkvideo_hw and the GPU driver.", libraryError);
#if !WINDOWS
        if (backend == "nvenc")
            return new DmaBufEncoder(handle, settings.Width, settings.Height, settings.MaxBFrames != 0);
#endif
        return new Encoder(handle, settings.Width * settings.Height * 3 / 2, settings.MaxBFrames != 0);
    }

    internal static INativeHardwareEncoder CreateNvencHlg(VideoStreamCodec codec, VideoEncoderSettings s)
    {
        if (codec is not (VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1) ||
            s.Width is < 16 or > 8192 || s.Height is < 16 or > 8192 || ((s.Width | s.Height) & 1) != 0 ||
            s.FrameRate is < 1 or > 240 || s.Bitrate <= 0 || s.GopSize is 0 or > int.MaxValue ||
            s.MaxBFrames != 0 || s.H264Profile != null || s.H264Level != null)
            throw new NotSupportedException("Unsupported NVENC Main10 HLG codec or settings.");
        try
        {
            if (GpuVideoDevices.CudaBindingError is { } error)
                throw new NotSupportedException("NVENC could not bind the selected GPU through hkvideo_hw.", error);
            bool hevc = codec == VideoStreamCodec.HevcAnnexB;
            var settings = new Settings(hevc ? 1 : 2, s.Width, s.Height, s.FrameRate, s.Bitrate,
                (int)(s.GopSize ?? (uint)(2 * s.FrameRate)));
            var handle = hevc ? hk_nvenc_create_hevc_hlg(settings) : hk_nvenc_create_av1_hlg(settings);
#if !WINDOWS
            if (!handle.IsInvalid)
                return new DmaBufEncoder(handle, s.Width, s.Height, reordered: false, hlg: codec);
#else
            if (!handle.IsInvalid) return new Encoder(handle, s.Width * s.Height * 3, reordered: false, hlg: codec);
#endif
            handle.Dispose();
            throw new NotSupportedException($"NVENC could not open {codec} Main10 HLG on the selected CUDA device.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NotSupportedException($"NVENC {codec} Main10 HLG requires an updated hkvideo_hw bridge.", ex);
        }
    }

    private static Handle? Open(string backend, VideoStreamCodec codec, VideoEncoderSettings s, out Exception? libraryError)
    {
        libraryError = null;
        if (s.Width is < 16 or > 16384 || s.Height is < 16 or > 16384 || ((s.Width | s.Height) & 1) != 0 ||
            s.FrameRate is < 1 or > 1000 || s.Bitrate <= 0 || s.GopSize is 0 or > int.MaxValue) return null;
        bool overrides = s.H264Profile != null || s.H264Level != null || s.MaxBFrames != 0;
        if (overrides && (backend != "nvenc" || codec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB) ||
            CodecCapabilities.GetVideoEncoderOptions(codec, backend)?.SupportsOverrides(s) != true))
            return null;
        int format = codec switch
        {
            VideoStreamCodec.H264AnnexB => 0,
            VideoStreamCodec.HevcAnnexB => 1,
            VideoStreamCodec.Av1 => 2,
            _ => throw new NotSupportedException($"Unknown hardware codec {codec}.")
        };
        try
        {
            if (backend == "nvenc" && GpuVideoDevices.CudaBindingError is { } error)
            {
                libraryError = error;
                return null;
            }
            var settings = new Settings(format, s.Width, s.Height, s.FrameRate, s.Bitrate,
                (int)(s.GopSize ?? (uint)(2 * s.FrameRate)));
            var handle = codec switch
            {
                VideoStreamCodec.H264AnnexB when overrides =>
                    hk_nvenc_create_avc(settings, s.H264Profile ?? 0, s.H264Level ?? 0, s.MaxBFrames),
                VideoStreamCodec.HevcAnnexB when overrides => hk_nvenc_create_hevc(settings, s.MaxBFrames),
                _ => hk_hw_create(backend == "nvenc" ? 0 : 1, settings)
            };
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            libraryError = ex;
            return null;
        }
    }

#if WINDOWS
    [DllImport(Library)]
    private static extern Handle hk_nvenc_create_dxgi(nint device, Settings settings, int profile, uint level, int bFrames, int hlg);

    [DllImport(Library)]
    private static extern unsafe int hk_nvenc_encode_dxgi(Handle encoder, nint texture, int force, long pts,
        out byte* output, out int key, out long outputPts);

    internal static INativeHardwareEncoder? TryCreateDxgi(DxgiVideoDevice device, VideoEncoderSettings s, VideoStreamCodec codec, bool hlg)
    {
        if (device.DevicePointer == 0 || s.GopSize is > int.MaxValue ||
            (hlg ? CodecCapabilities.GetHlgVideoEncoderOptions(codec, "nvenc") :
                CodecCapabilities.GetVideoEncoderOptions(codec, "nvenc"))?.SupportsOverrides(s) != true) return null;
        int format = codec switch
        {
            VideoStreamCodec.H264AnnexB => 0,
            VideoStreamCodec.HevcAnnexB => 1,
            VideoStreamCodec.Av1 => 2,
            _ => throw new NotSupportedException()
        };
        var settings = new Settings(format, s.Width, s.Height, s.FrameRate, s.Bitrate,
            (int)(s.GopSize ?? (uint)(2 * s.FrameRate)));
        try
        {
            using var retained = device.RetainDevice();
            var handle = hk_nvenc_create_dxgi(retained.Pointer, settings, s.H264Profile ?? 0,
                s.H264Level ?? 0, s.MaxBFrames, hlg ? 1 : 0);
            if (!handle.IsInvalid) return new DxgiEncoder(handle, device, s.Width, s.Height, hlg, codec, s.MaxBFrames > 0);
            handle.Dispose();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Older and non-NVIDIA installations still use the Media Foundation path.
        }
        return null;
    }

    private sealed class DxgiEncoder(Handle handle, DxgiVideoDevice device, int width, int height,
        bool main10, VideoStreamCodec codec, bool reordered)
        : Encoder(handle, width * height * 3 / (main10 ? 1 : 2), reordered, main10 ? codec : null),
          IGpuVideoEncoder, IBufferedGpuVideoEncoder
    {
        public bool CanEncode(GpuVideoFrame frame) =>
            Active && frame is DxgiVideoFrame image && image.IsOnDevice(device) && image.Width == width &&
            image.Height == height && (main10 ? image is DxgiP010Frame : image is DxgiNv12Frame);

        public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeGpuInto(frame, time, duration, ref writer);
            return writer.Owned;
        }

        public unsafe void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            if (!CanEncode(frame))
            {
                Check();
                throw new ArgumentException("Expected a matching DXGI texture.", nameof(frame));
            }
            Submit(null, time, ref writer, ((DxgiVideoFrame)frame).Pointer);
            GC.KeepAlive(frame);
        }

        public override void EncodeInto(ReadOnlySpan<byte> pixels, long time, long duration, ref EncodedPacketWriter writer)
        {
            Check();
            using DxgiVideoFrame frame = main10 ? device.UploadP010(width, height, pixels) :
                device.UploadNv12(width, height, pixels);
            EncodeGpuInto(frame, time, duration, ref writer);
        }
    }
#else
    [DllImport(Library)]
    private static extern int hk_nvenc_prepare_dmabuf(Handle encoder, int width, int height, int p010,
        int surfaceWidth, int surfaceHeight, int fd, int uvFd, uint yOffset,
        uint yPitch, uint uvOffset, uint uvPitch, ulong modifier, ulong uvModifier);

    [DllImport(Library)]
    private static extern unsafe int hk_nvenc_encode_dmabuf(Handle encoder, int force, long pts,
        out byte* output, out int key);

    [DllImport(Library)]
    private static extern unsafe int hk_nvenc_encode_dmabuf_pts(Handle encoder, int force, long pts,
        out byte* output, out int key, out long outputPts);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseDescriptor(int fd);

    // Prepare the next slot before committing the encoder so an unsupported
    // DRM modifier can still request normal readback without losing queued PTS.
    private sealed class DmaBufEncoder(Handle handle, int width, int height, bool reordered, VideoStreamCodec? hlg = null)
        : Encoder(handle, width * height * 3 / (hlg.HasValue ? 1 : 2), reordered, hlg),
          IGpuVideoEncoder, IBufferedGpuVideoEncoder
    {
        private DmaBufFrame? prepared;
        private long retryAt;

        public bool CanEncode(GpuVideoFrame frame)
        {
            if (!Active || frame is not DmaBufFrame image || image.Image.IsClosed || image.Width != width ||
                image.Height != height || image.Format != (IsHlg ? Mixer.Video.VideoLayerFormat.P010HlgBt2020 :
                    Mixer.Video.VideoLayerFormat.Nv12Bt601) || Environment.TickCount64 < retryAt) return false;
            if (ReferenceEquals(prepared, image)) return true;
            prepared = null;
            var layout = image.Layout;
            // Keep the descriptors scoped to this synchronous copy without
            // allocating managed SafeFileHandle wrappers on the frame path.
            int y = -1, uv = -1;
            try
            {
                y = image.DuplicateDescriptor(0);
                uv = image.UVObject.HasValue ? image.DuplicateDescriptor(1) : y;
                if (y >= 0 && uv >= 0 && hk_nvenc_prepare_dmabuf(NativeHandle, width, height, IsHlg ? 1 : 0,
                    layout.SurfaceWidth, layout.SurfaceHeight, y, uv, layout.YOffset, layout.YStride,
                    layout.UVOffset, layout.UVStride, layout.Modifier, image.UVObject?.Modifier ?? layout.Modifier) == 1)
                {
                    prepared = image;
                    return true;
                }
            }
            catch (EntryPointNotFoundException)
            {
                retryAt = long.MaxValue;
                return false;
            }
            finally
            {
                if (uv >= 0 && uv != y) CloseDescriptor(uv);
                if (y >= 0) CloseDescriptor(y);
            }
            retryAt = Environment.TickCount64 + 1000;
            return false;
        }

        public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeGpuInto(frame, time, duration, ref writer);
            return writer.Owned;
        }

        public unsafe void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            if (!CanEncode(frame))
            {
                Check();
                throw new NotSupportedException("NVENC could not import the DMA-BUF.");
            }
            prepared = null;
            Submit(null, time, ref writer, 1);
        }

        public override void EncodeInto(ReadOnlySpan<byte> pixels, long time, long duration, ref EncodedPacketWriter writer)
        {
            prepared = null;
            base.EncodeInto(pixels, time, duration, ref writer);
        }
    }
#endif

    private class Encoder(Handle handle, int frameBytes, bool reordered, VideoStreamCodec? hlg = null) : INativeHardwareEncoder, IBufferedVideoEncoder
    {
        private bool drained, force;
        protected Handle NativeHandle => handle;
        protected bool IsHlg => hlg.HasValue;
        protected bool Active => !handle.IsClosed && !drained;

        public void Check(bool allowDrained = false)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained && !allowDrained) throw new InvalidOperationException("The GPU encoder is drained.");
        }

        public byte[]? ReadSequenceHeader()
        {
            Check();
            return null; // Parameter sets are repeated in-band on IDR frames.
        }

        public unsafe IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeInto(nv12, time, duration, ref writer);
            return writer.Owned;
        }

        public virtual unsafe void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer)
        {
            Check();
            if (nv12.Length != frameBytes)
                throw new ArgumentException(hlg != null ? "Expected a tightly packed P010 frame."
                    : "Expected a tightly packed NV12 frame.", nameof(nv12));
            fixed (byte* input = nv12) Submit(input, time, ref writer);
        }

        protected unsafe void Submit(byte* input, long time, ref EncodedPacketWriter writer, nint texture = 0)
        {
            bool received = Process(input, time, ref writer, texture);
            force = false;
            if (received && reordered)
                while (Process(null, 0, ref writer)) { }
        }

        // Reordered output carries NVENC's original presentation timestamp.
        // RTMP and SRT infer decode time from the configured reorder window.
        private unsafe bool Process(byte* input, long time, ref EncodedPacketWriter writer, nint texture = 0)
        {
            long pts = time;
            byte* output;
            int size, key;
#if WINDOWS
            if (texture != 0)
                size = hk_nvenc_encode_dxgi(handle, texture, force ? 1 : 0, time, out output, out key, out pts);
#else
            if (texture != 0)
                size = reordered
                    ? hk_nvenc_encode_dmabuf_pts(handle, force ? 1 : 0, time, out output, out key, out pts)
                    : hk_nvenc_encode_dmabuf(handle, force ? 1 : 0, time, out output, out key);
#endif
            else
                size = reordered
                    ? EncodeReordered(handle, input, force ? 1 : 0, time, out output, out key, out pts, drained ? 1 : 0)
                    : hk_hw_encode(handle, input, force ? 1 : 0, out output, out key);
            if (size == 0 && reordered) return false;
            if (size <= 0 || output == null) throw new InvalidOperationException("GPU encoding failed.");
            var bytes = new ReadOnlySpan<byte>(output, size);
            if (hlg == VideoStreamCodec.HevcAnnexB && key != 0) HevcHlgSps.Validate(bytes, requireMain10: true);
            writer.Add(bytes, pts, reordered ? null : time, key != 0);
            GC.KeepAlive(handle);
            return true;
        }

        public void RequestKeyFrame()
        {
            Check();
            force = true;
        }

        public int SetTargetBitrate(int bitrate)
        {
            Check();
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
            int result = hk_hw_bitrate(handle, bitrate);
            if (result <= 0) throw new InvalidOperationException("GPU encoder rejected the bitrate change.");
            return result;
        }

        public unsafe IReadOnlyList<EncodedSample> Drain()
        {
            Check(allowDrained: true);
            if (drained) return [];
            drained = true;
            if (!reordered) return [];
            EncodedPacketWriter writer = default;
            while (Process(null, 0, ref writer)) { }
            return writer.Owned;
        }

        public void Dispose() => handle.Dispose();
    }

    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private Handle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            hk_hw_destroy(handle);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Settings(int Codec, int Width, int Height, int Fps, int Bitrate, int Gop);
    private const string Library = "hkvideo_hw";
    [DllImport(Library)] private static extern Handle hk_hw_create(int backend, Settings settings);
    [DllImport(Library)] private static extern unsafe int hk_hw_encode(Handle encoder, byte* input, int force, out byte* output, out int key);
    [DllImport(Library)] private static extern Handle hk_nvenc_create_avc(Settings settings, int profile, uint level, int bFrames);
    [DllImport(Library)] private static extern Handle hk_nvenc_create_hevc(Settings settings, int bFrames);
    [DllImport(Library)] private static extern Handle hk_nvenc_create_hevc_hlg(Settings settings);
    [DllImport(Library)] private static extern Handle hk_nvenc_create_av1_hlg(Settings settings);
    [DllImport(Library, EntryPoint = "hk_nvenc_encode_avc")]
    private static extern unsafe int EncodeReordered(Handle encoder, byte* input, int force, long pts,
        out byte* output, out int key, out long outputPts, int finish);
    [DllImport(Library)] private static extern int hk_hw_bitrate(Handle encoder, int bitrate);
    [DllImport(Library)] private static extern void hk_hw_destroy(nint encoder);
}
