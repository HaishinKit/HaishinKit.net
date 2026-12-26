using System.Runtime.InteropServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.Linux;

/// <summary>Opt-in VA-API decoding on the selected render node for progressive 4:2:0, 8-bit SDR or 10-bit limited-range BT.2020 HLG video.</summary>
/// <remarks>Checks decoder and VLD profile availability. Exact sequence support depends on the driver.
/// Use CodecCapabilities.CreateHardwareDecoderRegistry to require this route even if probing fails.</remarks>
public sealed unsafe class VaapiVideoDecoderFactory(bool hlg) : IVideoDecoderFactory
{
    /// <summary>Use 8-bit SDR decoding by default. Pass hlg: true for P010 HEVC or AV1.</summary>
    public VaapiVideoDecoderFactory() : this(false) { }

    public string Identifier => hlg ? "vaapi-hlg" : "vaapi";
    public IReadOnlyCollection<VideoStreamCodec> Codecs =>
        hlg ? [VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1]
            : [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1];

    public bool IsAvailable(VideoStreamCodec codec)
    {
        try
        {
            using var probe = Open(codec, hlg);
            return true;
        }
        catch (NotSupportedException) { return false; }
    }

    // Open configures the process-wide render node. Until it is bound, check the
    // preferred node and the readback ABI shared by both legacy and DMA-BUF playback.
    internal static bool IsPlaybackAvailable(VideoStreamCodec codec) =>
        CanOpenPlayback() && (!VaapiDevice.IsBound || new VaapiVideoDecoderFactory().IsAvailable(codec));

    internal static bool CanOpenPlayback()
    {
        string path = VaapiDevice.PreferredNode;
        int number = VaapiDevice.NodeNumber(path);
        return number >= 0 && File.Exists(path) && HasPlaybackBridge(number);
    }

    internal static bool HasPlaybackBridge(int number) =>
        NativeBridgeProbe.Inspect(Library, typeof(VaapiVideoDecoderFactory).Assembly, bridge =>
            bridge.HasExports(nameof(hk_va_decoder_create), nameof(hk_va_decoder_destroy),
                nameof(hk_va_decoder_push), nameof(hk_va_decoder_next)) &&
            (number == 128 || bridge.HasExports("hk_va_select_render_node")));

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return new Decoder(codec, output, hlg);
    }

    /// <summary>Requires a PRIME 2 export and limited-range BT.601 or BT.2020 HLG.
    /// Use Create for streams needing color conversion, unsupported crop offsets or non-exportable surfaces.</summary>
    public IVideoDecoder CreateGpu(VideoStreamCodec codec, GpuVideoDecoderOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        DmaBufFrame.RequireBridge();
        return new Decoder(codec, null, hlg, output);
    }

    // A VA-API playback selection requires hardware decoding, not a particular
    // export layout. Older bridges continue using their original readback API.
    internal (IVideoDecoder, int) CreatePlayback(VideoStreamCodec codec, GpuVideoDecoderOutput gpu, VideoDecoderOutput output)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(output);
        try
        {
            DmaBufFrame.RequireBridge();
            try
            {
                var playback = new Decoder(codec, output, hlg, gpu, playbackPool: true);
                return (playback, GpuPlaybackDecoderFactory.MaximumPictures);
            }
            catch (NotSupportedException)
            {
                // Legacy bridge has 16 export slots. Keep four for downstream users.
                return (new Decoder(codec, output, hlg, gpu), 12);
            }
        }
        catch (NotSupportedException) { return (Create(codec, output), 1); }
    }

    static Handle Open(VideoStreamCodec codec, bool hlg, bool export = false, bool playbackPool = false)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("VA-API requires Linux.");
        int id = codec switch
        {
            VideoStreamCodec.H264AnnexB when !hlg => 0,
            VideoStreamCodec.HevcAnnexB => 1,
            VideoStreamCodec.Av1 => 2,
            _ => throw new NotSupportedException($"Unsupported VA-API codec {codec}.")
        };
        try
        {
            VaapiDevice.Configure();
            var result = playbackPool ? (hlg ? hk_va_decoder_create_playback_hlg(id) : hk_va_decoder_create_playback(id)) :
                export ? hk_va_decoder_create_surface(id, hlg ? 1 : 0) : hlg ? hk_va_decoder_create_hlg(id) : hk_va_decoder_create(id);
            if (!result.IsInvalid) return result;
            result.Dispose();
            throw VaapiDevice.Unavailable($"VA-API cannot decode {codec}. Check the driver and {VaapiDevice.RenderNode} access.");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NotSupportedException("VA-API decoding requires the hkvaapi bridge.", e);
        }
    }

    sealed class Decoder(VideoStreamCodec codec, VideoDecoderOutput? output, bool hlg, GpuVideoDecoderOutput? gpu = null,
        bool playbackPool = false) : IVideoDecoder
    {
        Handle handle = Open(codec, hlg, gpu != null, playbackPool);
        readonly AutomaticVideoDecoder.HostOutput host = new(output);
        DecodedFrameDuration duration;
        bool drained;

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            var replacement = Open(codec, hlg, gpu != null, playbackPool);
            handle.Dispose();
            handle = replacement;
            drained = false;
            duration = default;
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("Reset the drained decoder first.");
            if (data.IsEmpty) throw new ArgumentException("Expected an access unit.", nameof(data));
            Process(data, presentationTime.Ticks, decodeTime?.Ticks ?? long.MinValue);
        }

        public void Drain()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) return;
            drained = true;
            Process(default, 0, 0);
        }

        void Process(ReadOnlySpan<byte> data, long ticks, long dts)
        {
            var current = handle;
            fixed (byte* input = data)
                if (hk_va_decoder_push(current, input, data.Length, ticks, dts) != 0)
                    throw new InvalidDataException("VA-API rejected the access unit.");
            while (!current.IsClosed)
            {
                Frame f = default;
                int status;
                if (gpu != null)
                {
                    status = hk_va_decoder_next_surface(current, out var image, out var layout,
                        out long timestamp, output == null ? null : &f);
                    if (status == 1)
                    {
                        using var frame = DmaBufFrame.TryAdopt(image, layout,
                            hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601);
                        if (frame != null)
                        {
                            var time = TimeSpan.FromTicks(timestamp);
                            gpu(frame, time, duration.Next(time));
                            continue;
                        }
                    }
                    else image.Dispose();
                    if (status == 0) return;
                    if (output == null)
                        throw VaapiDevice.Unavailable("VA-API could not deliver the requested DMA-BUF format.");
                    if (status == 2 && hlg)
                        VaapiDevice.Report("VA-API used P010 readback because the surface could not be exported.");
                    if (status != 2) throw new InvalidDataException("VA-API could not decode a supported frame.");
                }
                else
                {
                    status = hk_va_decoder_next(current, out f);
                    if (status == 0) return;
                }
                int w = f.Width, h = f.Height;
                if (status < 0 || w is < 2 or > 8192 || h is < 2 or > 8192 || ((w | h) & 1) != 0 ||
                    f.Y == null || f.UV == null || (hlg && (f.Full != 0 || f.Matrix != 9)))
                    throw new InvalidDataException(hlg ? "VA-API requires progressive limited-range BT.2020 HLG 10-bit 4:2:0 video."
                        : "VA-API requires supported progressive 8-bit SDR 4:2:0 video.");
                int rowBytes = hlg ? 2 * w : w;
                if (f.YStride < rowBytes || f.UVStride < rowBytes)
                    throw new InvalidDataException("Unexpected VA-API frame stride.");
                var pixels = host.Rent(rowBytes * h * 3 / 2);
                for (int row = 0; row < h; row++)
                    new ReadOnlySpan<byte>(f.Y + (long)row * f.YStride, rowBytes).CopyTo(pixels.AsSpan(row * rowBytes));
                for (int row = 0; row < h / 2; row++)
                    new ReadOnlySpan<byte>(f.UV + (long)row * f.UVStride, rowBytes).CopyTo(pixels.AsSpan((h + row) * rowBytes));
                GC.KeepAlive(current);
                if (!hlg) Nv12Color.ToLimitedBt601(pixels, w, w * h, f.Full != 0, f.Matrix == 1);
                var pts = TimeSpan.FromTicks(f.Pts);
                var format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
                host.Deliver(new ScreenFrame(pixels, w, h) { Format = format }, pts, duration.Next(pts));
            }
        }

        public void Dispose() => handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Frame
    {
        public byte* Y, UV;
        public int YStride, UVStride, Width, Height, Full, Matrix;
        public long Pts;
    }

    sealed class Handle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_va_decoder_destroy(handle); return true; }
    }

    const string Library = "hkvaapi";
    [DllImport(Library)] static extern Handle hk_va_decoder_create_playback(int codec);
    [DllImport(Library)] static extern Handle hk_va_decoder_create_playback_hlg(int codec);
    [DllImport(Library)] static extern Handle hk_va_decoder_create_surface(int codec, int hlg);
    [DllImport(Library)] static extern Handle hk_va_decoder_create(int codec);
    [DllImport(Library)] static extern Handle hk_va_decoder_create_hlg(int codec);
    [DllImport(Library)] static extern void hk_va_decoder_destroy(nint decoder);
    [DllImport(Library)] static extern int hk_va_decoder_push(Handle decoder, byte* input, int length, long pts, long dts);
    [DllImport(Library)] static extern int hk_va_decoder_next_surface(Handle decoder, out DmaBufFrame.Handle image,
        out DmaBufLayout layout, out long timestamp, Frame* fallback);
    [DllImport(Library)] static extern int hk_va_decoder_next(Handle decoder, out Frame frame);
}
