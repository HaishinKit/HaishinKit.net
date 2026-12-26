using HaishinKit.Interop.Windows;
using HaishinKit.Mixer.Graphics;
using System.Diagnostics;
using System.Runtime.InteropServices;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

/// <summary>Hardware H.264 or HEVC encoding from D3D11 textures.</summary>
/// <remarks>For NV12 memory, select the NVENC factory through the video codec registry.</remarks>
public sealed partial class MediaFoundationDxgiVideoCodec : IDisposable, IVideoEncoder
{
    private const uint NeedInput = 601;
    private const uint HaveOutput = 602;
    private const uint DrainComplete = 603;
    private static readonly Guid EventGenerator = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
    private readonly DxgiVideoDevice? device;
    private readonly ComObject? manager;
    private readonly ComObject transform;
    private readonly ComObject events;
    private readonly int frameBytes;
    private readonly int width, height;
    private readonly HevcHlgSamples? hlgSamples;
    private readonly bool preserveInputTimeline;
    private long? firstInputTime, timestampOffset;
    private int inputCredits;
    private MfVideoInput input;

    public MediaFoundationDxgiVideoCodec(DxgiVideoDevice device) : this(device, hevc: false) { }

    public MediaFoundationDxgiVideoCodec(DxgiVideoDevice device, bool hevc)
        : this(device ?? throw new ArgumentNullException(nameof(device)), hevc, MediaFoundationVideoCodec.Width, MediaFoundationVideoCodec.Height,
            MediaFoundationVideoCodec.FrameRate, 1_800_000) { }

    /// <summary>Creates a texture encoder for an explicitly configured even NV12 size.</summary>
    public MediaFoundationDxgiVideoCodec(DxgiVideoDevice device, bool hevc, VideoEncoderSettings settings)
        : this(device ?? throw new ArgumentNullException(nameof(device)), hevc, Validate(hevc, settings),
            settings.Height, settings.FrameRate, settings.Bitrate, settings.GopSize,
            h264Profile: settings.H264Profile, h264Level: settings.H264Level, maxBFrames: settings.MaxBFrames) { }

    private static int Validate(bool hevc, VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Width <= 0 || settings.Height <= 0 || ((settings.Width | settings.Height) & 1) != 0 ||
            settings.FrameRate <= 0 || settings.Bitrate <= 0)
            throw new ArgumentOutOfRangeException(nameof(settings));
        var codec = hevc ? Streaming.VideoStreamCodec.HevcAnnexB : Streaming.VideoStreamCodec.H264AnnexB;
        if (CodecCapabilities.GetVideoEncoderOptions(codec)?.SupportsOverrides(settings) != true)
            throw new NotSupportedException("Unsupported DXGI encoder profile, level, B-frame or GOP settings.");
        return settings.Width;
    }

    internal static MediaFoundationDxgiVideoCodec CreateNvenc(bool hevc, VideoEncoderSettings settings)
    {
        var (width, height, frameRate, bitrate) = settings;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bitrate);
        if ((width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width), "NV12 requires an even width.");
        if ((height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(height), "NV12 requires an even height.");
        return new(null, hevc, width, height, frameRate, bitrate, settings.GopSize,
            h264Profile: settings.H264Profile, h264Level: settings.H264Level);
    }

    internal static MediaFoundationDxgiVideoCodec CreateHlg(VideoEncoderSettings settings, DxgiVideoDevice? device = null) =>
        new(device, true, settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, settings.GopSize, hlg: true);

    private MediaFoundationDxgiVideoCodec(DxgiVideoDevice? device, bool hevc, int width, int height, int frameRate, int bitrate,
        uint? gopSize = null, bool hlg = false, int? h264Profile = null, uint? h264Level = null, int maxBFrames = 0)
    {
        preserveInputTimeline = maxBFrames > 0;
        this.device = device;
        this.width = width;
        this.height = height;
        frameBytes = checked(width * height * 3 / (hlg ? 1 : 2));
        if (device != null)
        {
            manager = Mf.CreateDxgiDeviceManager(device);
        }
        try
        {
            transform = Mf.CreateHardwareVideoTransform(manager?.Pointer ?? 0, hevc, width, height, frameRate,
                bitrate, gopSize, hlg, h264Profile, h264Level, maxBFrames);
            if (hlg) hlgSamples = new(() => MediaFoundationVideoCodec.ReadSequenceHeader(transform.Pointer));
            events = ComInterop.Query(transform.Pointer, EventGenerator);
            Mf.Message(transform.Pointer, 0x10000000);
            Mf.Message(transform.Pointer, 0x10000003);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    int IVideoEncoder.SetTargetBitrate(int bitrate)
    {
        input.EnsureActive(transform.Pointer, this);
        MediaFoundationVideoCodec.SetTargetBitrate(transform.Pointer, bitrate);
        return bitrate;
    }

    void IVideoEncoder.RequestKeyFrame()
    {
        input.EnsureActive(transform.Pointer, this);
        MediaFoundationVideoCodec.RequestKeyFrame(transform.Pointer);
    }

    // HLG parameter sets are validated and supplied in-band with the first keyframe.
    public byte[]? ReadSequenceHeader()
    {
        ObjectDisposedException.ThrowIf(transform.Pointer == 0, this);
        return hlgSamples == null ? MediaFoundationVideoCodec.ReadSequenceHeader(transform.Pointer) : null;
    }

    public IReadOnlyList<EncodedSample> Encode(DxgiNv12Frame frame, long time, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(frame, time, duration, ref writer);
        return writer.Owned;
    }

    internal void EncodeInto(DxgiVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
    {
        input.EnsureActive(transform.Pointer, this);
        if (!CanEncode(frame))
            throw new ArgumentException($"Expected a live {width}x{height} texture matching the encoder format on this device.", nameof(frame));
        WaitForInput(ref writer);
        Mf.PushSurface(transform.Pointer, frame, time, duration);
        // A reordered hardware MFT may shift both clocks and return the first
        // picture only during drain. Share its epoch across all output events.
        if (preserveInputTimeline) firstInputTime ??= time;
        ReadAfterInput(ref writer);
    }

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
    {
        EncodedPacketWriter writer = default;
        EncodeInto(nv12, time, duration, ref writer);
        return writer.Owned;
    }

    internal void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer)
    {
        input.EnsureActive(transform.Pointer, this);
        if (device is not null)
        {
            using DxgiVideoFrame frame = hlgSamples == null ?
                device.UploadNv12(width, height, nv12) : device.UploadP010(width, height, nv12);
            EncodeInto(frame, time, duration, ref writer);
            return;
        }
        if (nv12.Length != frameBytes)
            throw new ArgumentException(hlgSamples == null
                ? "Expected a complete NV12 frame in memory." : "Expected a complete P010 frame in memory.", nameof(nv12));
        WaitForInput(ref writer);
        Mf.Push(transform.Pointer, nv12, time, duration);
        ReadAfterInput(ref writer);
    }

    // One batch may contain output for earlier inputs as well as the frame just submitted.
    private void WaitForInput(ref EncodedPacketWriter writer)
    {
        if (inputCredits != 0) return;
        long start = Stopwatch.GetTimestamp();
        while (inputCredits == 0)
            Dispatch(WaitForEvent(start), ref writer);
    }

    private void ReadAfterInput(ref EncodedPacketWriter writer)
    {
        inputCredits--;
        while (Mf.ReadEvent(events.Pointer) is uint type)
            Dispatch(type, ref writer);
    }

    /// <summary>Ends input and returns the remaining packets once. Further calls return an empty list.</summary>
    /// <remarks>Dispose the encoder after a drain failure. Input stays closed even when the transform fails.</remarks>
    public IReadOnlyList<EncodedSample> Drain()
    {
        if (!input.BeginDrain(transform.Pointer, this)) return [];
        EncodedPacketWriter writer = default;
        long start = Stopwatch.GetTimestamp();
        uint type;
        while ((type = WaitForEvent(start)) != DrainComplete)
            Dispatch(type, ref writer);
        return writer.Owned;
    }

    private uint WaitForEvent(long start)
    {
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
        {
            if (Mf.ReadEvent(events.Pointer) is uint type)
                return type;
            Thread.Sleep(1);
        }
        throw new TimeoutException("The hardware encoder did not signal progress.");
    }

    private void Dispatch(uint type, ref EncodedPacketWriter writer)
    {
        if (type == NeedInput)
        {
            inputCredits++;
            return;
        }
        if (type != HaveOutput)
            return;
        try
        {
            // Query the sequence header only after the native output buffer is unlocked.
            if (hlgSamples != null && writer.Buffer == null)
            {
                if (Mf.Pull(transform.Pointer) is { } packet && hlgSamples.Process(packet) is { } picture)
                    writer.AddOwned(picture);
                return;
            }
            if (Mf.PullInto(transform.Pointer, ref writer, firstInputTime, ref timestampOffset) && hlgSamples != null)
                hlgSamples.ProcessLast(writer.Buffer!);
        }
        catch (COMException error) when (error.HResult == unchecked((int)0xC00D6D61))
        {
            if (hlgSamples != null)
                throw new NotSupportedException("The HEVC encoder changed its negotiated HLG format.", error);
            Mf.RefreshOutputType(transform.Pointer);
        }
    }

    public void Dispose()
    {
        if (transform is { Pointer: not 0 })
            Mf.ShutdownTransform(transform.Pointer);
        events?.Dispose();
        transform?.Dispose();
        manager?.Dispose();
    }
}
