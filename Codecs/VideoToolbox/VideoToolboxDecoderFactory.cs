using HaishinKit.Mixer.Graphics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.VideoToolbox;

internal sealed class VideoToolboxDecoderFactory(bool requireHardware = false) : IVideoDecoderFactory
{
    private const string Library = "hkvt";
    public string Identifier => requireHardware ? "video-toolbox-hardware" : "video-toolbox";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1];
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.Av1
        ? VideoToolboxAv1Decoder.IsHardwareSupported : Codecs.Contains(codec) && IsLibraryAvailable();

    private static bool HasDecoderExports(NativeBridgeProbe bridge) => bridge.HasExports(
        "hk_vt_decoder_destroy", "hk_vt_decoder_push", "hk_vt_decoder_drain", "hk_vt_decoder_next", "hk_vt_free");

    internal static Exception? ProbeAv1()
    {
        if (!OperatingSystem.IsMacOS()) return new PlatformNotSupportedException();
        return NativeBridgeProbe.Inspect<Exception?>(Library, typeof(VideoToolboxDecoderFactory).Assembly, static bridge =>
        {
            if (!bridge.IsLoaded) return new DllNotFoundException("AV1 hardware playback requires libhkvt.dylib.");
            if (!bridge.HasExports("hk_vt_decoder_av1_supported", "hk_vt_decoder_create_av1") || !HasDecoderExports(bridge))
                return new EntryPointNotFoundException("The VideoToolbox bridge is missing AV1 decoder exports.");
            return Av1SupportedNative() == 1 ? null : new NotSupportedException("Hardware AV1 decoding is unavailable.");
        });
    }

    internal static bool IsLibraryAvailable() => OperatingSystem.IsMacOS() &&
        NativeBridgeProbe.Inspect(Library, typeof(VideoToolboxDecoderFactory).Assembly,
            static bridge => bridge.HasExports("hk_vt_decoder_create") && HasDecoderExports(bridge));

    private static bool HasSurfaceExports(NativeBridgeProbe bridge) =>
        bridge.HasExports("hk_vt_decoder_next_surface") && AppleVideoFrame.HasPlaybackSupport(bridge);

    internal static bool CanOutputSurfaces() =>
        NativeBridgeProbe.Inspect(Library, typeof(VideoToolboxDecoderFactory).Assembly, HasSurfaceExports);

    internal static bool IsHardwarePlaybackAvailable(VideoStreamCodec codec, bool surfaces) =>
        NativeBridgeProbe.Inspect(Library, typeof(VideoToolboxDecoderFactory).Assembly, bridge =>
        {
            if (!HasDecoderExports(bridge) || !bridge.HasExports("hk_vt_decoder_create_hardware")) return false;
            if (surfaces && !HasSurfaceExports(bridge)) return false;
            // For AVC/HEVC this queries VTIsHardwareDecodeSupported. The session opens on Push.
            using var probe = new Decoder(codec, null, hardware: true);
            return true;
        });

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        codec == VideoStreamCodec.Av1 ? new VideoToolboxAv1Decoder(output, requireHardware: true) : new Decoder(codec, output, hardware: requireHardware);

    internal static IVideoDecoder CreateAv1(Av1HardwareFormat format, bool hlg,
        VideoDecoderOutput? output, GpuVideoDecoderOutput? gpuOutput, Action commit) =>
        new Decoder(VideoStreamCodec.Av1, output, hlg, format, hardware: true, gpuOutput: gpuOutput, commit: commit);

    internal static IVideoDecoder CreateHlg(VideoDecoderOutput output, bool hardware = false) =>
        new Decoder(VideoStreamCodec.HevcAnnexB, output, hlg: true, hardware: hardware);

    internal static IVideoDecoder CreateGpu(VideoStreamCodec codec, GpuVideoDecoderOutput output, bool hlg = false,
        VideoDecoderOutput? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!AppleVideoFrame.IsSupported) throw new NotSupportedException("The IOSurface bridge is unavailable.");
        if (codec == VideoStreamCodec.Av1)
            return new VideoToolboxAv1Decoder(fallback, hlg, requireHardware: true, gpuOutput: output);
        if (codec != VideoStreamCodec.HevcAnnexB && (hlg || codec != VideoStreamCodec.H264AnnexB))
            throw new NotSupportedException("VideoToolbox GPU decoding requires H.264 SDR, HEVC or AV1.");
        return new Decoder(codec, fallback, hlg, hardware: true, gpuOutput: output);
    }

    private sealed unsafe class Decoder(VideoStreamCodec codec, VideoDecoderOutput? output, bool hlg = false,
        Av1HardwareFormat? av1 = null, bool hardware = false, GpuVideoDecoderOutput? gpuOutput = null,
        Action? commit = null) : IVideoDecoder
    {
        private DecoderHandle handle = Open(codec, hlg, av1, hardware);
        private readonly AutomaticVideoDecoder.HostOutput host = new(output);
        private bool drained;
        private DecodedFrameDuration frameDuration;

        private static DecoderHandle Open(VideoStreamCodec codec, bool hlg, Av1HardwareFormat? av1, bool hardware)
        {
            // AV1 opens a session immediately. AVC and HEVC first consume stream headers in Push.
            if (av1 != null) GpuVideoDevices.Bind();
            var result = new DecoderHandle(av1 != null
                ? CreateAv1Native(av1.Config, av1.Config.Length, av1.Width, av1.Height, av1.Matrix, hlg ? 1 : 0)
                : hlg && hardware ? CreateHlgHardwareNative()
                : hardware ? CreateHardwareNative(codec == VideoStreamCodec.HevcAnnexB ? 1 : 0)
                : hlg ? CreateHlgNative() : CreateNative(codec == VideoStreamCodec.HevcAnnexB ? 1 : 0));
            if (hardware && result.IsInvalid) { result.Dispose(); throw new NotSupportedException("Hardware video decoding is unavailable."); }
            if (result.IsInvalid) { result.Dispose(); throw new InvalidOperationException("Unable to create the VideoToolbox decoder."); }
            return result;
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("Reset the drained decoder before providing input.");
            if (data.IsEmpty) throw new ArgumentException("Expected one video access unit.", nameof(data));
            GpuVideoDevices.Bind();
            var current = handle;
            fixed (byte* input = data)
                Check(PushNative(current, input, data.Length, presentationTime.Ticks, (decodeTime ?? presentationTime).Ticks));
            Emit(current);
        }

        public void Drain()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) return;
            drained = true;
            var current = handle;
            Check(DrainNative(current));
            Emit(current);
        }

        private void Emit(DecoderHandle current)
        {
            // Output is synchronous and may dispose/reset this decoder. Never reuse an old handle afterwards.
            while (!current.IsClosed && ReferenceEquals(current, handle))
            {
                if (gpuOutput != null)
                {
                    int status = EmitSurface(current, gpuOutput);
                    if (status == 0) return;
                    if (status == 1) continue;
                    // The bridge kept this decoded frame for the regular NV12 color conversion.
                    if (output == null) throw new NotSupportedException("VideoToolbox could not export the decoded surface.");
                }
                int result = NextNative(current, out nint pixels, out int length, out int width, out int height,
                    out long pts, out long duration, out int fullRange, out int bt709);
                if (result == 0) return;
                if (result != 1) { Check(result); throw new InvalidDataException("Unexpected VideoToolbox frame result."); }
                byte[] data;
                try
                {
                    if (width is < 2 or > 8192 || height is < 2 or > 8192 || ((width | height) & 1) != 0 ||
                        pixels == 0 || length != checked(width * height * 3 / (hlg ? 1 : 2)) || duration <= 0)
                        throw new InvalidDataException("Invalid VideoToolbox frame layout.");
                    data = host.Rent(length);
                    new ReadOnlySpan<byte>((void*)pixels, length).CopyTo(data);
                }
                finally { if (pixels != 0) FreeNative(pixels); }
                if (!hlg) Nv12Color.ToLimitedBt601(data, width, width * height, fullRange != 0, bt709 != 0);
                var frame = new ScreenFrame(data, width, height);
                if (hlg) frame = frame with { Format = VideoLayerFormat.P010HlgBt2020 };
                var time = TimeSpan.FromTicks(pts);
                var period = frameDuration.Next(time, fallbackTicks: duration);
                commit?.Invoke();
                host.Deliver(frame, time, period);
            }
        }

        private int EmitSurface(DecoderHandle current, GpuVideoDecoderOutput callback)
        {
            int result = NextSurfaceNative(current, out nint image, out int width, out int height,
                out long pts, out long duration);
            if (result is 0 or 2) return result;
            if (result != 1) { Check(result); throw new InvalidDataException("Unexpected VideoToolbox surface result."); }
            using var frame = new AppleVideoFrame(image, width, height,
                hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601);
            var time = TimeSpan.FromTicks(pts);
            var period = frameDuration.Next(time, fallbackTicks: duration);
            commit?.Invoke();
            callback(frame, time, period);
            return 1;
        }

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            var replacement = Open(codec, hlg, av1, hardware);
            handle.Dispose();
            handle = replacement;
            drained = false;
            frameDuration = default;
        }

        public void Dispose() => handle.Dispose();
    }

    private static void Check(int status)
    {
        if (status == -2) throw new NotSupportedException("Unsupported VideoToolbox frame. Expected SDR NV12 or explicitly requested limited-range BT.2020 HLG Main10.");
        if (status != 0) throw new InvalidDataException($"VideoToolbox decoding failed with OSStatus {status}.");
    }

    private sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DecoderHandle(nint handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() { DestroyNative(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "hk_vt_decoder_create_hardware")]
    private static extern nint CreateHardwareNative(int hevc);
    [DllImport(Library, EntryPoint = "hk_vt_decoder_create")]
    private static extern nint CreateNative(int hevc);
    [DllImport(Library, EntryPoint = "hk_vt_decoder_create_hlg")]
    private static extern nint CreateHlgNative();
    [DllImport(Library, EntryPoint = "hk_vt_decoder_create_hlg_hardware")]
    private static extern nint CreateHlgHardwareNative();
    [DllImport(Library, EntryPoint = "hk_vt_decoder_av1_supported")]
    private static extern int Av1SupportedNative();
    [DllImport(Library, EntryPoint = "hk_vt_decoder_create_av1")]
    private static extern nint CreateAv1Native(byte[] config, int length, int width, int height, int matrix, int hlg);
    [DllImport(Library, EntryPoint = "hk_vt_decoder_destroy")]
    private static extern void DestroyNative(nint handle);
    [DllImport(Library, EntryPoint = "hk_vt_decoder_push")]
    private static extern unsafe int PushNative(DecoderHandle handle, byte* input, int length, long pts, long dts);
    [DllImport(Library, EntryPoint = "hk_vt_decoder_drain")]
    private static extern int DrainNative(DecoderHandle handle);
    [DllImport(Library, EntryPoint = "hk_vt_decoder_next_surface")]
    private static extern int NextSurfaceNative(DecoderHandle handle, out nint image, out int width,
        out int height, out long pts, out long duration);
    [DllImport(Library, EntryPoint = "hk_vt_decoder_next")]
    private static extern int NextNative(DecoderHandle handle, out nint pixels, out int length, out int width,
        out int height, out long pts, out long duration, out int fullRange, out int bt709);
    [DllImport(Library, EntryPoint = "hk_vt_free")]
    private static extern void FreeNative(nint pixels);
}
