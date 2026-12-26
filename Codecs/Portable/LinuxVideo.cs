using System.Runtime.InteropServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

#if HK_AOM
namespace HaishinKit.Codecs.Aom;
#else
namespace HaishinKit.Codecs;
#endif

internal sealed unsafe partial class LinuxVideo : IVideoDecoderFactory
{
#if HK_AOM
    private const VideoStreamCodec Format = VideoStreamCodec.Av1;
    private const string Library = "hkvideo_av1";
    static LinuxVideo()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(LinuxVideo).Assembly, static (name, assembly, searchPath) =>
                name == Library ? NativeBridgeProbe.LoadOrZero(name, assembly, searchPath, LegacyName) : 0);
        }
        catch (InvalidOperationException)
        {
            // An application resolver already owns this assembly, including any legacy mapping.
        }
    }
#else
    private const VideoStreamCodec Format = VideoStreamCodec.HevcAnnexB;
    private const string Library = "hkde265";
#endif

    private static string? LegacyName => OperatingSystem.IsMacOS() && Format == VideoStreamCodec.Av1 ? "hkvideo" : null;

    internal static bool HasExport(string symbol) => NativeBridgeProbe.Inspect(Library,
        typeof(LinuxVideo).Assembly, bridge => bridge.HasExports(symbol), legacyName: LegacyName);

    public static readonly LinuxVideo Instance = new();
    public string Identifier => OperatingSystem.IsMacOS() ? "macos-software" : "linux-software";
    public IReadOnlyCollection<VideoStreamCodec> Codecs { get; } = [Format];

    private static bool Supports(VideoStreamCodec codec) =>
        codec == Format && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() && codec == VideoStreamCodec.Av1);

    public bool IsAvailable(VideoStreamCodec codec) => Supports(codec) && HasExport(nameof(hk_video_decoder));
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => new Decoder(codec, output);

    internal sealed class Decoder(VideoStreamCodec codec, VideoDecoderOutput output, bool hlg = false) : IVideoDecoder
    {
        private readonly SoftwareSdrOutput sdr = hlg ? default : new(output);
        private readonly P010Hlg p010 = hlg ? new(output) : default;
        private DecoderHandle handle = Open(codec, hlg);
        private SoftwareDecoderInput input;
        private DecodedFrameDuration duration;

        private static DecoderHandle Open(VideoStreamCodec codec, bool hlg)
        {
            var result = hlg ? hk_video_hevc_hlg_decoder() : hk_video_decoder(codec == VideoStreamCodec.Av1 ? 1 : 0);
            if (result.IsInvalid) throw new InvalidOperationException("Unable to start the portable video decoder.");
            return result;
        }

        public void Reset()
        {
            input.EnsureOpen(this);
            var next = Open(codec, hlg);
            handle.Dispose();
            handle = next;
            duration = default;
            input = default;
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            input.EnsureActive(this);
            if (data.IsEmpty) throw new ArgumentException("Expected an access unit.", nameof(data));
            if (hlg) HevcHlgSps.Validate(data);
            Process(data, presentationTime.Ticks);
        }

        public void Drain()
        {
            if (input.BeginDrain(this)) Process(default, 0);
        }

        private void Process(ReadOnlySpan<byte> data, long ticks)
        {
            var current = handle;
            fixed (byte* packet = data)
                if (hk_video_push(current, packet, data.Length, ticks) != 0)
                    throw new InvalidDataException("Video decoder rejected the access unit.");
            while (!current.IsClosed)
            {
                int status = hk_video_next(current, out var f);
                if (status == 0) return;
                if (status < 0 || f.Y == null || f.U == null || f.V == null ||
                    !SupportsLayout(codec, hlg, f.Width, f.Height, f.YStride, f.UStride, f.VStride) ||
                    (!hlg && f.Matrix is not (1 or 2 or 5 or 6)))
                    throw new NotSupportedException(hlg
                        ? "Expected limited-range BT.2020 HLG HEVC Main10 4:2:0."
                        : "Expected an 8-bit SDR 4:2:0 frame with BT.601, BT.709 or unspecified matrix.");
                var frame = Pack(f);
                GC.KeepAlive(current);
                var pts = TimeSpan.FromTicks(f.Pts);
                (hlg ? p010.Deliver : sdr.Deliver)(frame, pts, duration.Next(pts));
            }
        }

        private static bool SupportsLayout(VideoStreamCodec codec, bool hlg, int width, int height,
            int yStride, int uStride, int vStride)
        {
            if (width is < 2 or > 8192 || height is < 2 or > 8192) return false;
            if ((codec != VideoStreamCodec.Av1 || hlg) && ((width | height) & 1) != 0) return false;
            // AV1 I420 includes a chroma sample for an unpaired last luma column.
            int yBytes = hlg ? 2 * width : width;
            int uvBytes = hlg ? width : (width + 1) / 2;
            return yStride >= yBytes && uStride >= uvBytes && vStride >= uvBytes;
        }

        private ScreenFrame Pack(Frame f)
        {
            byte** planes = stackalloc byte*[] { f.Y, f.U, f.V };
            int* strides = stackalloc int[] { f.YStride, f.UStride, f.VStride };
            return hlg
                ? p010.Pack420(f.Width, f.Height, planes, strides)
                : sdr.Pack420(f.Width, f.Height, planes, strides, f.Full != 0, f.Matrix == 1);
        }

        public void Dispose()
        {
            if (input.TryDispose()) handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Frame
    {
        public byte* Y, U, V;
        public int YStride, UStride, VStride, Width, Height, Full, Matrix;
        public long Pts;
    }
    private sealed class DecoderHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_video_decoder_close(handle); return true; }
    }

    [DllImport(Library)] private static extern DecoderHandle hk_video_hevc_hlg_decoder();
    [DllImport(Library)] private static extern DecoderHandle hk_video_decoder(int av1);
    [DllImport(Library)] private static extern void hk_video_decoder_close(nint handle);
    [DllImport(Library)] private static extern int hk_video_push(DecoderHandle handle, byte* src, int length, long pts);
    [DllImport(Library)] private static extern int hk_video_next(DecoderHandle handle, out Frame frame);
}
