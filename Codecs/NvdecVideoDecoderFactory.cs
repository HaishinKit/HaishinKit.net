using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs;

/// <summary>
/// Opt-in Windows and Linux NVDEC on the selected CUDA device. Accepts progressive 4:2:0, 8-bit SDR or 10-bit limited-range BT.2020 HLG access units.
/// Device capabilities are probed at registration selection. Dimensions are checked on sequence headers.
/// </summary>
public sealed unsafe class NvdecVideoDecoderFactory(bool hlg) : IVideoDecoderFactory
{
    /// <summary>Use 8-bit SDR decoding by default. Pass hlg: true for P010 HEVC or AV1.</summary>
    public NvdecVideoDecoderFactory() : this(false) { }

    internal int MaximumRetainedBytes { get; init; }
#if WINDOWS
    internal DxgiVideoDevice? Device { get; init; }
#endif

    public string Identifier => hlg ? "nvdec-hlg" : "nvdec";

    public IReadOnlyCollection<VideoStreamCodec> Codecs =>
        hlg ? [VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1]
            : [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1];

    public bool IsAvailable(VideoStreamCodec codec)
    {
        using var probe = Open(codec, hlg, probe: true);
        return probe != null;
    }

#if !WINDOWS
    // Open locks the CUDA preference. Older bridges can still decode to host memory on the default GPU.
    internal static bool HasPlaybackBridge() =>
        NativeBridgeProbe.Inspect(Library, typeof(NvdecVideoDecoderFactory).Assembly, static bridge =>
            bridge.HasExports(nameof(hk_nvdec_create), nameof(hk_nvdec_destroy),
                nameof(hk_nvdec_push), nameof(hk_nvdec_next)) &&
            (GpuVideoDevices.Preference is not { } binding ||
                binding.HasCudaIdentity && bridge.HasExports("hk_cuda_select_adapter")));
#endif

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (MaximumRetainedBytes == 0) return new Decoder(codec, output, hlg);
        return GpuPlaybackDecoderFactory.CreatePlayback(output,
            (gpu, host) => (new Decoder(codec, host, hlg, this, gpu), GpuPlaybackDecoderFactory.MaximumPictures),
            MaximumRetainedBytes);
    }

    private static Handle? Open(VideoStreamCodec codec, bool hlg, bool probe = false)
    {
        int format = codec switch
        {
            VideoStreamCodec.H264AnnexB when !hlg => 0,
            VideoStreamCodec.HevcAnnexB => 1,
            VideoStreamCodec.Av1 => 2,
            _ => -1
        };
#if WINDOWS
        if (!OperatingSystem.IsWindows() || format < 0) return null;
#else
        if (!OperatingSystem.IsLinux() || format < 0) return null;
#endif
        try
        {
            if (GpuVideoDevices.CudaBindingError is { } error)
            {
                if (probe) return null;
                throw new NotSupportedException("NVDEC could not bind the selected GPU through hkvideo_hw.", error);
            }
            var handle = hlg ? hk_nvdec_create_hlg(format) : hk_nvdec_create(format);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            if (!probe) throw new NotSupportedException("NVDEC requires the hkvideo_hw bridge.", ex);
            return null;
        }
    }

    private sealed class Decoder(VideoStreamCodec codec, VideoDecoderOutput output, bool hlg,
        NvdecVideoDecoderFactory? playback = null, GpuVideoDecoderOutput? gpu = null) : IVideoDecoder
    {
        private Handle handle = CreateHandle(codec, hlg);
        private readonly AutomaticVideoDecoder.HostOutput host = new(output);
        private bool drained;
        private DecodedFrameDuration duration;

        private static Handle CreateHandle(VideoStreamCodec codec, bool hlg) => Open(codec, hlg) ??
            throw new NotSupportedException($"NVDEC could not open {codec}. Check hkvideo_hw and the NVIDIA driver.");

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            var next = CreateHandle(codec, hlg);
            handle.Dispose();
            handle = next;
            duration = default;
            drained = false;
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("Reset the drained decoder first.");
            if (data.IsEmpty) throw new ArgumentException("Expected an access unit.", nameof(data));
            Process(data, presentationTime.Ticks);
        }

        public void Drain()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) return;
            if (processing) throw new InvalidOperationException("Nested NVDEC input is unsupported.");
            drained = true;
            Process(default, 0);
        }

        // cuvidParseVideoData can synchronously produce several pictures, particularly
        // on drain. Keep user callbacks outside CUDA, with the same order as hk_nvdec_next.
        private readonly GpuVideoFrame?[]? pending = gpu == null ? null : new GpuVideoFrame?[32];
        private int pendingBytes;
        private bool processing;
        private long retryAt;
        private ExceptionDispatchInfo? failure;

        [UnmanagedCallersOnly]
        private static int Transfer(nint user, Frame* f, nint source, int index)
        {
            var decoder = (Decoder)GCHandle.FromIntPtr(user).Target!;
            try { return decoder.TryCopy(*f, source, index) ? 1 : 0; }
            catch (Exception error)
            {
                // Never unwind a managed exception through the native parser.
                if (!GpuVideoCapabilities.Recoverable(error)) decoder.failure = ExceptionDispatchInfo.Capture(error);
                decoder.retryAt = Environment.TickCount64 + 1000;
                return 0;
            }
        }

        private bool TryCopy(Frame frame, nint source, int index)
        {
            if (retryAt > Environment.TickCount64 || failure != null ||
                (uint)index >= GpuPlaybackDecoderFactory.MaximumPictures || pending![index] != null) return false;
            int bytes = Nv12Size.ByteCount(frame.Width, frame.Height) * (hlg ? 2 : 1);
            if (pendingBytes != 0 && pendingBytes > playback!.MaximumRetainedBytes - bytes) return false;
            var result = Copy(frame, source);
            if (result == null)
            {
                retryAt = Environment.TickCount64 + 1000;
                return false;
            }
            pending[index] = result;
            pendingBytes += result.ByteCount;
            return true;
        }

#if WINDOWS
        private GpuVideoFrame? Copy(Frame frame, nint source)
        {
            var device = playback!.Device!;
            var result = device.CopyPacked(frame.Width, frame.Height, hlg, source, hk_nvdec_copy_dxgi);
            if (result is not DxgiNv12Frame nv12 || (frame.Full == 0 && frame.Matrix != 1)) return result;
            using (nv12) return device.TryNormalize(nv12, frame.Full != 0, frame.Matrix == 1);
        }

        [DllImport(Library)] private static extern int hk_nvdec_copy_dxgi(nint source, nint texture);
#else
        private Writer? writer;
        private (int Width, int Height) writerSize;

        private GpuVideoFrame? Copy(Frame frame, nint source)
        {
            if (writer == null || writer.IsClosed || writer.IsInvalid || writerSize != (frame.Width, frame.Height))
            {
                writer?.Dispose();
                DmaBufFrame.RequireBridge();
                writer = hk_va_writer_create(frame.Width, frame.Height, hlg ? 1 : 0);
                if (writer.IsInvalid) return null;
                writerSize = (frame.Width, frame.Height);
            }
            var image = hk_va_writer_fill(writer, &Fill, source, frame.Full, frame.Matrix == 1 ? 1 : 0, out var layout);
            return DmaBufFrame.TryAdopt(image, layout);
        }

        [UnmanagedCallersOnly]
        private static int Fill(nint source, DmaBufLayout* layout, int fd, int uvFd, ulong uvModifier)
        {
            try
            {
                return hk_nvdec_copy_dmabuf(source, layout->SurfaceWidth, layout->SurfaceHeight, fd, uvFd,
                    layout->YOffset, layout->YStride, layout->UVOffset, layout->UVStride, layout->Modifier, uvModifier);
            }
            catch (Exception) { return 0; } // Optional EGL support, never throw across the VA bridge.
        }

        private sealed class Writer() : SafeHandleZeroOrMinusOneIsInvalid(true)
        {
            protected override bool ReleaseHandle() { hk_va_writer_release(handle); return true; }
        }

        [DllImport("hkvaapi")] private static extern Writer hk_va_writer_create(int width, int height, int hlg);
        [DllImport("hkvaapi")] private static extern void hk_va_writer_release(nint writer);
        [DllImport("hkvaapi")] private static extern DmaBufFrame.Handle hk_va_writer_fill(Writer writer,
            delegate* unmanaged<nint, DmaBufLayout*, int, int, ulong, int> fill, nint source,
            int full, int bt709, out DmaBufLayout layout);
        [DllImport(Library)] private static extern int hk_nvdec_copy_dmabuf(nint source, int surfaceWidth,
            int surfaceHeight, int fd, int uvFd, uint yOffset, uint yPitch, uint uvOffset, uint uvPitch,
            ulong modifier, ulong uvModifier);
#endif
        private int Parse(Handle current, byte* input, int length, long ticks)
        {
            if (pending != null && retryAt <= Environment.TickCount64)
            {
                var user = GCHandle.Alloc(this);
                try { return hk_nvdec_push_gpu(current, input, length, ticks, &Transfer, GCHandle.ToIntPtr(user)); }
                catch (EntryPointNotFoundException) { retryAt = long.MaxValue; } // Old bridge.
                finally { user.Free(); }
            }
            return hk_nvdec_push(current, input, length, ticks);
        }

        private void Process(ReadOnlySpan<byte> data, long ticks)
        {
            if (processing) throw new InvalidOperationException("Nested NVDEC input is unsupported.");
            processing = true;
            var current = handle;
            try
            {
                int status;
                fixed (byte* input = data) status = Parse(current, input, data.Length, ticks);
                failure?.Throw();
                if (status != 0)
                    throw new InvalidDataException(hlg ? "NVDEC requires progressive limited-range BT.2020 HLG 10-bit 4:2:0 video."
                        : "NVDEC failed. Expected progressive 8-bit SDR 4:2:0 video.");
                int index = 0;
                while (!current.IsClosed && hk_nvdec_next(current, out var f) != 0)
                {
                    if (f.Width is < 2 or > 8192 || f.Height is < 2 or > 8192 ||
                        (hlg && (f.Full != 0 || f.Matrix != 9)) || index >= 32)
                        throw new InvalidDataException("Unexpected NVDEC frame.");
                    var pts = TimeSpan.FromTicks(f.Pts);
                    if (pending?[index] is { } picture)
                    {
                        pending[index] = null;
                        using (picture) gpu!(picture, pts, duration.Next(pts));
                    }
                    else
                    {
                        if (f.Data == null) throw new InvalidDataException("Missing NVDEC frame.");
                        int size = Nv12Size.ByteCount(f.Width, f.Height) * (hlg ? 2 : 1);
                        var pixels = host.Rent(size);
                        new ReadOnlySpan<byte>(f.Data, size).CopyTo(pixels);
                        GC.KeepAlive(current);
                        if (!hlg) Nv12Color.ToLimitedBt601(pixels, f.Width, f.Width * f.Height, f.Full != 0, f.Matrix == 1);
                        var format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
                        host.Deliver(new ScreenFrame(pixels, f.Width, f.Height) { Format = format }, pts, duration.Next(pts));
                    }
                    index++;
                }
            }
            finally
            {
                processing = false;
                failure = null;
                if (pending != null && pendingBytes != 0)
                {
                    foreach (var picture in pending) picture?.Dispose();
                    Array.Clear(pending);
                    pendingBytes = 0;
                }
            }
        }

        public void Dispose()
        {
#if !WINDOWS
            writer?.Dispose();
#endif
            handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Frame
    {
        public int Width, Height, Full, Matrix;
        public long Pts;
        public byte* Data;
    }

    private sealed class Handle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_nvdec_destroy(handle); return true; }
    }

    private const string Library = "hkvideo_hw";
    [DllImport(Library)] private static extern Handle hk_nvdec_create(int codec);
    [DllImport(Library)] private static extern Handle hk_nvdec_create_hlg(int codec);
    [DllImport(Library)] private static extern void hk_nvdec_destroy(nint decoder);
    [DllImport(Library)] private static extern int hk_nvdec_push(Handle decoder, byte* input, int length, long pts);
    [DllImport(Library)] private static extern int hk_nvdec_push_gpu(Handle decoder, byte* input, int length, long pts,
        delegate* unmanaged<nint, Frame*, nint, int, int> transfer, nint user);
    [DllImport(Library)] private static extern int hk_nvdec_next(Handle decoder, out Frame frame);
}
