using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace HaishinKit.Codecs.Linux;

// Optional libavcodec VA-API bridge for HEVC, AV1 and H.264 controls absent from hkvideo_hw.
internal sealed unsafe class VaapiVideoEncoder : INativeHardwareEncoder, IBufferedVideoEncoder, IGpuVideoEncoder, IBufferedGpuVideoEncoder
{
    private readonly VideoStreamCodec codec;
    private readonly bool hlg;
    private VideoEncoderSettings settings;
    private Handle handle;
    private bool drained, force;
    private IReadOnlyList<EncodedSample>? pending;
    private byte[]? sdrAv1Config;

    private VaapiVideoEncoder(VideoStreamCodec codec, VideoEncoderSettings settings, bool hlg = false)
    {
        this.codec = codec;
        this.settings = settings;
        this.hlg = hlg;
        handle = Open(codec, settings, hlg);
    }

    internal static INativeHardwareEncoder CreateHlg(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        new VaapiVideoEncoder(codec, settings, hlg: true);

    internal static bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        try
        {
            using var probe = new VaapiVideoEncoder(codec, settings);
            return settings.MaxBFrames == 0 || probe.CheckReordering();
        }
        catch (Exception error) when (error is NotSupportedException or IOException) { return false; }
    }

    internal static IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (settings.MaxBFrames > 0)
        {
            using var trial = new VaapiVideoEncoder(codec, settings);
            if (!trial.CheckReordering())
                throw new NotSupportedException($"VA-API did not produce reordered {codec} pictures.");
        }
        return new VaapiVideoEncoder(codec, settings);
    }

    // Some drivers accept max_b_frames at open but silently encode only P pictures.
    // Verify actual output order on a disposable session before accepting the request.
    private bool CheckReordering()
    {
        var frame = new byte[settings.Width * settings.Height * 3 / 2];
        frame.AsSpan(0, settings.Width * settings.Height).Fill(16);
        frame.AsSpan(settings.Width * settings.Height).Fill(128);
        long duration = TimeSpan.TicksPerSecond / settings.FrameRate;
        var times = new List<long>();
        for (int i = 0; i < settings.MaxBFrames + 2; ++i)
            foreach (var packet in Encode(frame, i * duration, duration)) times.Add(packet.Timestamp);
        foreach (var packet in Drain()) times.Add(packet.Timestamp);
        return times.Count == settings.MaxBFrames + 2 && !times.SequenceEqual(times.Order());
    }

    // H.264 Annex A, Table A-1. With an explicit level some drivers merely
    // write the requested IDC to the SPS without checking geometry or target bitrate.
    private static bool FitsLevel(VideoEncoderSettings s, uint level)
    {
        var (maxFrame, maxRate, maxBr) = level switch
        {
            10 => (99, 1485, 64),
            11 => (396, 3000, 192),
            12 => (396, 6000, 384),
            13 => (396, 11880, 768),
            20 => (396, 11880, 2000),
            21 => (792, 19800, 4000),
            22 => (1620, 20250, 4000),
            30 => (1620, 40500, 10000),
            31 => (3600, 108000, 14000),
            32 => (5120, 216000, 20000),
            40 => (8192, 245760, 20000),
            41 => (8192, 245760, 50000),
            42 => (8704, 522240, 50000),
            50 => (22080, 589824, 135000),
            51 => (36864, 983040, 240000),
            52 => (36864, 2073600, 240000),
            _ => (0, 0, 0)
        };
        // Allow the higher VCL rate only when High is explicitly selected.
        if (s.Bitrate > maxBr * (s.H264Profile == 100 ? 1250 : 1000)) return false;
        int columns = (s.Width + 15) / 16, rows = (s.Height + 15) / 16;
        int count = columns * rows;
        return count <= maxFrame && count * s.FrameRate <= maxRate &&
            columns * columns <= 8 * maxFrame && rows * rows <= 8 * maxFrame;
    }

    private static Handle Open(VideoStreamCodec codec, VideoEncoderSettings s, bool hlg)
    {
        if (!OperatingSystem.IsLinux() || codec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1) ||
            (hlg && codec == VideoStreamCodec.H264AnnexB) ||
            (hlg || codec == VideoStreamCodec.Av1) && s.MaxBFrames != 0 ||
            s.Width is < 16 or > 8192 || s.Height is < 16 or > 8192 || ((s.Width | s.Height) & 1) != 0 ||
            s.FrameRate is < 1 or > 240 || s.Bitrate <= 0 || s.GopSize is 0 or > int.MaxValue ||
            s.MaxBFrames is < 0 or > 16 || s.H264Profile is not (null or 66 or 77 or 100) ||
            s.H264Level is { } level && !FitsLevel(s, level) ||
            codec != VideoStreamCodec.H264AnnexB && (s.H264Profile != null || s.H264Level != null))
            throw new NotSupportedException("Unsupported VA-API settings.");
        int gop = (int)(s.GopSize ?? (uint)(2 * s.FrameRate));
        if (s.MaxBFrames > 0 && (s.H264Profile == 66 || gop < 3))
            throw new NotSupportedException("VA-API B-frames require Main or High profile and a GOP of at least three.");
        try
        {
            VaapiDevice.Configure();
            var handle = codec switch
            {
                VideoStreamCodec.Av1 => hk_va_encoder_open_av1(s.Width, s.Height, s.FrameRate, s.Bitrate, gop, hlg ? 1 : 0),
                VideoStreamCodec.HevcAnnexB when hlg => hk_va_encoder_open_hevc_hlg(s.Width, s.Height, s.FrameRate, s.Bitrate, gop),
                _ => hk_va_encoder_open(codec == VideoStreamCodec.H264AnnexB ? 0 : 1,
                    s.Width, s.Height, s.FrameRate, s.Bitrate, gop, s.H264Profile ?? 0, (int)(s.H264Level ?? 0), s.MaxBFrames)
            };
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            throw VaapiDevice.Unavailable($"VA-API could not open {codec} on {VaapiDevice.RenderNode}.");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NotSupportedException("This VA-API encoder configuration requires the hkvaapi bridge.", e);
        }
    }

    public void Check(bool allowDrained = false)
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed, this);
        if (drained && !allowDrained) throw new InvalidOperationException("The VA-API encoder has been drained.");
    }

    public byte[]? ReadSequenceHeader() { Check(); return null; } // In-band Annex B parameters or AV1 sequence header OBU.
    public void RequestKeyFrame() { Check(); force = true; }

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(nv12, time, duration, ref writer);
        return writer.Owned;
    }

    public void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer)
    {
        Check();
        if (nv12.Length != settings.Width * settings.Height * 3 / (hlg ? 1 : 2))
            throw new ArgumentException(hlg ? "Expected a tightly packed P010 frame."
                : "Expected a tightly packed NV12 frame.", nameof(nv12));
        fixed (byte* frame = nv12)
            if (hk_va_encoder_send(handle, frame, nv12.Length, time, force ? 1 : 0) < 0)
                throw new IOException("VA-API failed to submit a frame.");
        force = false;
        Receive(ref writer);
    }

    public bool CanEncode(GpuVideoFrame frame) =>
        !drained && !handle.IsClosed && frame is DmaBufFrame dma && !dma.Image.IsClosed &&
        frame.Width == settings.Width && frame.Height == settings.Height &&
        frame.Format == (hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601) &&
        TryImport(dma);

    bool TryImport(DmaBufFrame dma)
    {
        if (hk_va_encoder_prepare_gpu(handle, dma.Image) == 0) return true;
        VaapiDevice.Report(dma.UVObject.HasValue ? "VA-API encoder rejected separate DMA-BUF plane objects."
            : "VA-API encoder rejected the DMA-BUF layout or modifier.");
        return false;
    }

    public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeGpuInto(frame, time, duration, ref writer);
        return writer.Owned;
    }

    public void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
    {
        Check();
        if (!CanEncode(frame)) throw new NotSupportedException("Incompatible VA-API GPU frame.");
        if (hk_va_encoder_send_gpu(handle, ((DmaBufFrame)frame).Image, time, force ? 1 : 0) < 0)
            throw new IOException("VA-API failed to submit a DMA-BUF frame.");
        force = false;
        Receive(ref writer);
    }

    private void Receive(ref EncodedPacketWriter writer)
    {
        if (pending is { } delayed)
        {
            pending = null;
            foreach (var packet in delayed)
                writer.Add(packet.Data, packet.Timestamp, packet.DecodeTimestamp, packet.IsKeyFrame);
        }
        while (true)
        {
            int size = hk_va_encoder_receive(handle, out byte* data, out long pts, out int key);
            if (size == 0) return;
            if (size < 0 || data == null || pts == long.MinValue)
                throw new IOException("VA-API failed to return an encoded packet.");
            var packet = new ReadOnlySpan<byte>(data, size);
            if (hlg && codec == VideoStreamCodec.HevcAnnexB && key != 0) HevcHlgSps.Validate(packet, requireMain10: true);
            // Reordered RTMP and SRT sessions derive DTS on the shared mixer timeline.
            writer.Add(packet, pts, settings.MaxBFrames > 0 ? null : pts, key != 0);
            GC.KeepAlive(handle);
        }
    }

    private IReadOnlyList<EncodedSample> Flush()
    {
        if (hk_va_encoder_send(handle, null, 0, 0, 0) < 0) throw new IOException("VA-API drain failed.");
        EncodedPacketWriter writer = default;
        Receive(ref writer);
        return writer.Owned;
    }

    private static byte[] ProbeSdrAv1Config(VideoEncoderSettings candidate)
    {
        using var trial = new VaapiVideoEncoder(VideoStreamCodec.Av1, candidate);
        var size = candidate.Width * candidate.Height;
        var black = new byte[size * 3 / 2];
        black.AsSpan(0, size).Fill(16);
        black.AsSpan(size).Fill(128);
        var packets = trial.Encode(black, 0, TimeSpan.TicksPerSecond / candidate.FrameRate);
        var key = packets.Concat(trial.Drain()).FirstOrDefault(packet => packet.IsKeyFrame == true)
            ?? throw new NotSupportedException("VA-API did not produce an AV1 keyframe.");
        return Av1Configuration.FromKeyFrame(key.Data);
    }

    public int SetTargetBitrate(int bitrate)
    {
        Check();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
        if (bitrate == settings.Bitrate) return bitrate;
        // libavcodec does not guarantee runtime VA-API rate control changes. Open first
        // so a rejected request leaves the active encoder and its delayed frames intact.
        var next = settings with { Bitrate = bitrate };
        if (codec == VideoStreamCodec.Av1 && !hlg)
        {
            // RTMP keeps the original av1C. HLG checks its advertised configuration in HardwareHlgEncoderFactory.
            sdrAv1Config ??= ProbeSdrAv1Config(settings);
            if (!ProbeSdrAv1Config(next).AsSpan(0, 4).SequenceEqual(sdrAv1Config.AsSpan(0, 4)))
                throw new NotSupportedException("The requested bitrate would change the advertised AV1 format.");
        }
        var replacement = Open(codec, next, hlg);
        try { pending = Flush(); }
        catch { replacement.Dispose(); drained = true; throw; }
        handle.Dispose();
        handle = replacement;
        settings = next;
        return bitrate;
    }

    public IReadOnlyList<EncodedSample> Drain()
    {
        Check(allowDrained: true);
        if (drained) return [];
        drained = true;
        return Flush();
    }

    public void Dispose() => handle.Dispose();

    private sealed class Handle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private Handle() : base(true) { }
        protected override bool ReleaseHandle() { hk_va_encoder_close(handle); return true; }
    }

    private const string Library = "hkvaapi";
    [DllImport(Library)] private static extern Handle hk_va_encoder_open(int codec, int width, int height, int fps,
        int bitrate, int gop, int profile, int level, int bFrames);
    [DllImport(Library)] private static extern Handle hk_va_encoder_open_hevc_hlg(int width, int height, int fps,
        int bitrate, int gop);
    [DllImport(Library)] private static extern Handle hk_va_encoder_open_av1(int width, int height, int fps,
        int bitrate, int gop, int hlg);
    [DllImport(Library)] private static extern int hk_va_encoder_prepare_gpu(Handle encoder, DmaBufFrame.Handle frame);
    [DllImport(Library)] private static extern int hk_va_encoder_send_gpu(Handle encoder, DmaBufFrame.Handle frame, long pts, int force);
    [DllImport(Library)] private static extern int hk_va_encoder_send(Handle encoder, byte* data, int size, long pts, int force);
    [DllImport(Library)] private static extern int hk_va_encoder_receive(Handle encoder, out byte* data, out long pts, out int key);
    [DllImport(Library)] private static extern void hk_va_encoder_close(nint encoder);
}
