using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

#if HK_AOM
namespace HaishinKit.Codecs.Aom;
#else
namespace HaishinKit.Codecs;
#endif

internal sealed unsafe class LinuxVideo : IVideoEncoderFactory, IVideoDecoderFactory
{
    // The two packages share the bridge ABI, not a native library. Studio and
    // earlier SDK builds still ship the combined Linux / AV1-only macOS hkvideo.
#if HK_AOM
    private const VideoStreamCodec Format = VideoStreamCodec.Av1;
    private const string Library = "hkvideo_av1";
#else
    private const VideoStreamCodec Format = VideoStreamCodec.HevcAnnexB;
    private const string Library = "hkvideo_hevc";
#endif
    static LinuxVideo()
    {
        NativeLibrary.SetDllImportResolver(typeof(LinuxVideo).Assembly, static (name, assembly, searchPath) =>
        {
            if (name != Library) return 0;
            return NativeLibrary.TryLoad(Library, assembly, searchPath, out var handle)
                ? handle : NativeLibrary.Load("hkvideo", assembly, searchPath);
        });
    }

    internal static bool HasExport(string symbol)
    {
        var assembly = typeof(LinuxVideo).Assembly;
        if (!NativeLibrary.TryLoad(Library, assembly, null, out var lib) &&
            !NativeLibrary.TryLoad("hkvideo", assembly, null, out lib)) return false;
        try { return NativeLibrary.TryGetExport(lib, symbol, out _); }
        finally { NativeLibrary.Free(lib); }
    }

    public static readonly LinuxVideo Instance = new();
    public string Identifier => OperatingSystem.IsMacOS() ? "macos-software" : "linux-software";
    public IReadOnlyCollection<VideoStreamCodec> Codecs { get; } = [Format];

    private static bool Supports(VideoStreamCodec codec) =>
        codec == Format && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() && codec == VideoStreamCodec.Av1);

    public bool IsAvailable(VideoStreamCodec codec) => Supports(codec) && HasExport(nameof(hk_video_decoder));
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        Supports(codec) && HasExport(nameof(hk_video_encoder));
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) => new Encoder(codec, settings);
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => new Decoder(codec, output);

    internal sealed class Encoder : IVideoEncoder, IBufferedVideoEncoder
    {
        private readonly EncoderHandle handle;
        private readonly bool hlg, reordered;
        private readonly int bytes;
        private bool drained, key;

        public Encoder(VideoStreamCodec codec, VideoEncoderSettings settings, bool hlg = false)
        {
            this.hlg = hlg;
            if (settings.Width is < 64 or > 4096 || settings.Height is < 64 or > 4096 ||
                settings.FrameRate is < 1 or > 240 || settings.Bitrate < 1000 || settings.GopSize is 0 or > int.MaxValue ||
                settings.H264Level != null || settings.H264Profile != null)
                throw new NotSupportedException("Expected 64–4096 even dimensions, 1–240 fps and at least 1 kbps.");
            bytes = Nv12Size.ByteCount(settings.Width, settings.Height);
            int gop = (int)(settings.GopSize ?? (uint)(settings.FrameRate * 2));
            reordered = settings.MaxBFrames > 0;
            if (reordered)
            {
                if (hlg || codec != VideoStreamCodec.HevcAnnexB)
                    throw new NotSupportedException("Only SDR HEVC supports B-frames in hkvideo.");
                try
                {
                    handle = hk_video_hevc_reordered_encoder(settings.Width, settings.Height, settings.FrameRate,
                        settings.Bitrate / 1000, gop, settings.MaxBFrames);
                }
                catch (EntryPointNotFoundException error)
                {
                    throw new NotSupportedException("Rebuild hkvideo for HEVC B-frames.", error);
                }
                if (handle.IsInvalid) throw new NotSupportedException("x265 rejected the requested B-frame settings.");
            }
            else if (hlg)
            {
                bytes = checked(bytes * 2);
                handle = hk_video_hevc_hlg_encoder(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate / 1000, gop);
                if (handle.IsInvalid) throw new NotSupportedException("HEVC HLG requires a compatible 10-bit x265 encoder.");
            }
            else
            {
                handle = hk_video_encoder(codec == VideoStreamCodec.Av1 ? 1 : 0, settings.Width, settings.Height,
                    settings.FrameRate, settings.Bitrate / 1000, gop);
                if (handle.IsInvalid) throw new InvalidOperationException("Unable to start the portable video encoder.");
            }
        }

        private void EnsureActive()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            if (drained) throw new InvalidOperationException("The encoder has been drained.");
        }

        public byte[]? ReadSequenceHeader() { EnsureActive(); return null; } // In-band headers.
        public void RequestKeyFrame() { EnsureActive(); key = true; }
        public int SetTargetBitrate(int bitrate)
        {
            EnsureActive();
            ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 1000);
            if (hk_video_bitrate(handle, bitrate / 1000) != 0) throw new InvalidOperationException("Bitrate change failed.");
            return bitrate / 1000 * 1000;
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
            if (nv12.Length != bytes) throw new ArgumentException(hlg
                ? "Expected a packed P010 HLG frame." : "Expected a packed NV12 frame.", nameof(nv12));
            fixed (byte* input = nv12)
            {
                if (reordered)
                    { ReadReordered(input, time, ref writer); return; }
                int size = hk_video_encode(handle, input, bytes, key ? 1 : 0, out byte* data, out int idr);
                if (size <= 0 || data == null) throw new InvalidDataException("Video encoding failed.");
                key = false;
                var packet = new ReadOnlySpan<byte>(data, size);
                if (hlg && idr != 0) HevcHlgSps.Validate(packet, requireMain10: true);
                writer.Add(packet, time, key: idr != 0);
                GC.KeepAlive(handle);
            }
        }

        private bool ReadReordered(byte* input, long time, ref EncodedPacketWriter writer)
        {
            int size = hk_video_hevc_encode_reordered(handle, input, bytes, key ? 1 : 0, time,
                out byte* data, out int idr, out long pts, out long dts);
            key = false;
            if (size == 0) return false;
            if (size < 0 || data == null) throw new InvalidDataException("HEVC encoding failed.");
            writer.Add(new ReadOnlySpan<byte>(data, size), pts, dts, idr != 0);
            GC.KeepAlive(handle);
            return true;
        }

        public IReadOnlyList<EncodedSample> Drain()
        {
            EnsureActive();
            drained = true;
            if (!reordered) return [];
            EncodedPacketWriter writer = default;
            while (ReadReordered(null, 0, ref writer)) { }
            return writer.Owned;
        }
        public void Dispose() => handle.Dispose();
    }

    internal sealed class Decoder(VideoStreamCodec codec, VideoDecoderOutput output, bool hlg = false) : IVideoDecoder
    {
        private DecoderHandle handle = Open(codec, hlg);
        private bool drained;
        private TimeSpan? previous;

        private static DecoderHandle Open(VideoStreamCodec codec, bool hlg)
        {
            var result = hlg ? hk_video_hevc_hlg_decoder() : hk_video_decoder(codec == VideoStreamCodec.Av1 ? 1 : 0);
            if (result.IsInvalid) throw new InvalidOperationException("Unable to start the portable video decoder.");
            return result;
        }

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            var next = Open(codec, hlg);
            handle.Dispose();
            handle = next;
            previous = null;
            drained = false;
        }

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            if (drained) throw new InvalidOperationException("Reset the drained decoder first.");
            if (data.IsEmpty) throw new ArgumentException("Expected an access unit.", nameof(data));
            if (hlg) HevcHlgSps.Validate(data);
            Process(data, presentationTime.Ticks);
        }

        public void Drain()
        {
            if (drained) return;
            drained = true;
            Process(default, 0);
        }

        private void Process(ReadOnlySpan<byte> data, long ticks)
        {
            var current = handle;
            fixed (byte* input = data)
                if (hk_video_push(current, input, data.Length, ticks) != 0)
                    throw new InvalidDataException("Video decoder rejected the access unit.");
            while (!current.IsClosed)
            {
                int status = hk_video_next(current, out var f);
                if (status == 0) return;
                int w = f.Width, h = f.Height;
                int rowBytes = hlg ? 2 * w : w;
                if (status < 0 || w is < 2 or > 8192 || h is < 2 or > 8192 || ((w | h) & 1) != 0 ||
                    f.Y == null || f.U == null || f.V == null ||
                    f.YStride < rowBytes || f.UStride < rowBytes/2 || f.VStride < rowBytes/2 ||
                    (!hlg && f.Matrix is not (1 or 2 or 5 or 6)))
                    throw new NotSupportedException(hlg
                        ? "Expected limited-range BT.2020 HLG HEVC Main10 4:2:0."
                        : "Expected an even 8-bit SDR 4:2:0 frame with BT.601 or BT.709 color.");
                var frame = hlg ? PackHlg(f) : PackSdr(f);
                GC.KeepAlive(current);
                var pts = TimeSpan.FromTicks(f.Pts);
                var duration = pts - previous.GetValueOrDefault(pts);
                previous = pts;
                output(frame, pts,
                    duration.Ticks is > 0 and <= 2500000 ? duration : TimeSpan.FromSeconds(1d / 30));
            }
        }

        private static ScreenFrame PackSdr(Frame f)
        {
            int w = f.Width, h = f.Height;
            byte[] pixels = new byte[Nv12Size.ByteCount(w, h)];
            for (int y = 0; y < h; y++)
                new ReadOnlySpan<byte>(f.Y + y * f.YStride, w).CopyTo(pixels.AsSpan(y * w));
            for (int y = 0; y < h/2; y++)
                for (int x = 0; x < w/2; x++)
                {
                    int i = w*h + y*w + 2*x;
                    pixels[i] = f.U[y * f.UStride + x];
                    pixels[i+1] = f.V[y * f.VStride + x];
                }
            Nv12Color.ToLimitedBt601(pixels, w, w*h, f.Full != 0, f.Matrix == 1);
            return new ScreenFrame(pixels, w, h);
        }

        // libde265 returns low-aligned planar samples with byte strides.
        // P010 stores high-aligned Y followed by interleaved UV.
        private static ScreenFrame PackHlg(Frame f)
        {
            int w = f.Width, h = f.Height;
            byte[] pixels = new byte[checked(w * h * 3)];
            var samples = MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan());
            for (int y = 0; y < h; y++)
            {
                var src = (ushort*)(f.Y + y * f.YStride);
                var row = samples.Slice(y * w, w);
                for (int x = 0; x < w; x++) row[x] = (ushort)(src[x] << 6);
            }
            for (int y = 0; y < h/2; y++)
            {
                var u = (ushort*)(f.U + y * f.UStride);
                var v = (ushort*)(f.V + y * f.VStride);
                var row = samples.Slice((h + y) * w, w);
                for (int x = 0; x < w/2; x++)
                {
                    row[2*x] = (ushort)(u[x] << 6);
                    row[2*x + 1] = (ushort)(v[x] << 6);
                }
            }
            return new ScreenFrame(pixels, w, h) { Format = VideoLayerFormat.P010HlgBt2020 };
        }

        public void Dispose() => handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Frame
    {
        public byte* Y, U, V;
        public int YStride, UStride, VStride, Width, Height, Full, Matrix;
        public long Pts;
    }
    private sealed class EncoderHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_video_encoder_close(handle); return true; }
    }
    private sealed class DecoderHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_video_decoder_close(handle); return true; }
    }

    [DllImport(Library)] private static extern EncoderHandle hk_video_encoder(int av1, int w, int h, int fps, int kbps, int gop);
    [DllImport(Library)] private static extern EncoderHandle hk_video_hevc_reordered_encoder(int w, int h, int fps, int kbps, int gop, int bframes);
    [DllImport(Library)] private static extern int hk_video_hevc_encode_reordered(EncoderHandle handle, byte* src, int length,
        int force, long time, out byte* data, out int key, out long pts, out long dts);
    [DllImport(Library)] private static extern EncoderHandle hk_video_hevc_hlg_encoder(int w, int h, int fps, int kbps, int gop);
    [DllImport(Library)] private static extern void hk_video_encoder_close(nint handle);
    [DllImport(Library)] private static extern int hk_video_bitrate(EncoderHandle handle, int kbps);
    [DllImport(Library)] private static extern int hk_video_encode(EncoderHandle handle, byte* src, int length,
        int force, out byte* data, out int key);
    [DllImport(Library)] private static extern DecoderHandle hk_video_hevc_hlg_decoder();
    [DllImport(Library)] private static extern DecoderHandle hk_video_decoder(int av1);
    [DllImport(Library)] private static extern void hk_video_decoder_close(nint handle);
    [DllImport(Library)] private static extern int hk_video_push(DecoderHandle handle, byte* src, int length, long pts);
    [DllImport(Library)] private static extern int hk_video_next(DecoderHandle handle, out Frame frame);
}
