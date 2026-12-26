using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Screens;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class HlgP010Decoder : IVideoDecoder
{
    private readonly GpuVideoDecoderOutput? output;
    private readonly AutomaticVideoDecoder.HostOutput? host;
    private readonly DxgiVideoDevice? device, ownedDevice;
    private readonly bool av1, requireMediaFoundation;
    private bool av1Configured;
    private readonly MediaFoundationRuntime? runtime;
    private ComObject? video, manager;
    private DecodedFrameDuration frameDuration;
    private MfVideoDecoderInput input;
    private IVideoDecoder? fallback;
    private static readonly NvdecVideoDecoderFactory Nvdec = new(hlg: true);

    // Some Windows installations have no HEVC extension. NVDEC returns
    // packed P010 via host memory, so upload once for DXGI consumers.
    private void OpenDecoder()
    {
        if (av1)
        {
            // An explicit AV1 selection must not switch to NVDEC or a host-only transform.
            video = Mf.CreateAv1DxgiDecoder(Configure, p010: true);
            return;
        }
        try { video = Mf.CreateP010HevcDecoder(Configure); }
        catch (NotSupportedException) when (device != null && !requireMediaFoundation && Nvdec.IsAvailable(VideoStreamCodec.HevcAnnexB))
        {
            fallback = Nvdec.Create(VideoStreamCodec.HevcAnnexB, (frame, pts, duration) =>
            {
                using var image = device.UploadP010(frame.Width, frame.Height, frame.Pixels.Span);
                output!(image, pts, duration);
            });
        }
    }

    // Host HEVC is the last RTMP candidate after DXGI and NVDEC.
    internal HlgP010Decoder(VideoDecoderOutput host)
    {
        this.host = new(host);
        runtime = new();
        try { OpenDecoder(); }
        catch { Dispose(); throw; }
    }

    // Only VideoCodec.CreateGpuDecoder permits the legacy HEVC-to-DXGI upload.
    // RTMP opens each hardware backend separately so startup can replay the keyframe.
    internal HlgP010Decoder(DxgiVideoDevice? device, GpuVideoDecoderOutput output, VideoDecoderOutput? host,
        VideoStreamCodec? requiredMediaFoundationCodec = null)
    {
        if (requiredMediaFoundationCodec is not (null or VideoStreamCodec.Av1 or VideoStreamCodec.HevcAnnexB))
            throw new NotSupportedException("DXGI HLG decoding requires HEVC or AV1 Main10.");
        requireMediaFoundation = requiredMediaFoundationCodec.HasValue;
        if (!requireMediaFoundation) ArgumentNullException.ThrowIfNull(device);
        av1 = requiredMediaFoundationCodec == VideoStreamCodec.Av1;
        this.output = output ?? throw new ArgumentNullException(nameof(output));
        this.host = host == null ? null : new(host);
        runtime = new();
        try
        {
            this.device = device ?? (ownedDevice = new DxgiVideoDevice());
            manager = Mf.CreateDxgiDeviceManager(this.device);
            OpenDecoder();
        }
        catch { Dispose(); throw; }
    }

    private int width, height, stride;
    private bool colorChecked;
    private static readonly Guid Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid TransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    private static readonly Guid Primaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    private static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid NominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");

    internal static bool IsHostSupported()
    {
        try
        {
            using var probe = new HlgP010Decoder(static (_, _, _) => { });
            return true;
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return false;
        }
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
    {
        input.EnsureActive(this);
        if (video == null && fallback == null) OpenDecoder();
        if (fallback != null) { fallback.Push(data, pts, dts); return; }
        if (av1) ValidateAv1(data);
        else if (requireMediaFoundation) HevcHlgSps.Validate(data);
        Mf.Push(video!.Pointer, data, pts.Ticks, DecodedFrameDuration.NominalTicks, dts?.Ticks);
        ReadFrames();
    }

    private void ValidateAv1(ReadOnlySpan<byte> data)
    {
        // P010 alone does not imply 10-bit BT.2020 HLG. Validate the in-band
        // sequence on startup and on changes, independently of RTMP metadata.
        var sequence = Av1HardwareFormat.Sequence(data, out _);
        if (av1Configured && sequence.IsEmpty) return;
        av1Configured = false;
        Av1HardwareFormat.Parse(sequence, hlg: true);
        av1Configured = true;
    }

    public void Drain()
    {
        if (!input.BeginDrain(video, this)) return;
        if (fallback != null)
        {
            // The callback can reset and open another transform before Drain returns.
            fallback.Drain();
            return;
        }
        if (video != null) ReadFrames();
    }

    private void ReadFrames()
    {
        var active = video;
        while (active != null && ReferenceEquals(active, video))
        {
            byte[]? pixels;
            long timestamp, duration;
            DxgiVideoFrame? image;
            try { image = Mf.PullVideo(active.Pointer, device, Layout(), out pixels, out timestamp, out duration); }
            catch (COMException error) when (error.HResult == unchecked((int)0xc00d6d61))
            {
                SetVideoOutput(active.Pointer);
                image = Mf.PullVideo(active.Pointer, device, Layout(), out pixels, out timestamp, out duration);
            }
            if (image == null && pixels == null) return;
            using (image)
            {
                if (!colorChecked) CheckHlgColor();
                var pts = TimeSpan.FromTicks(timestamp);
                if (image != null) output!(image, pts, frameDuration.Next(pts, sampleTicks: duration));
                else
                {
                    var picture = new ScreenFrame(pixels!, width, height)
                        { Format = VideoLayerFormat.P010HlgBt2020 };
                    host!.Value.Deliver(picture, pts, frameDuration.Next(pts, sampleTicks: duration));
                }
            }
        }
    }

    private void Configure(nint transform)
    {
        if (manager != null) Mf.SetVideoDeviceManager(transform, manager.Pointer);
        using var type = Mf.CreateType();
        MfMediaType.SetFormat(type.Pointer, 0x73646976, av1 ? Mf.Av1Subtype : 0x43564548u);
        if (!av1) Mf.SetUInt32(type.Pointer, Profile, 2); // HEVC Main10 only
        Mf.SetType(transform, type.Pointer, input: true);
        SetVideoOutput(transform);
        Mf.Message(transform, 0x10000000);
        Mf.Message(transform, 0x10000003);
    }

    private MfVideoDecoderOutput Layout() =>
        new(width, height, stride, true, (0, 0, width, height), host);

    private void SetVideoOutput(nint transform)
    {
        MfVideoDecoderOutput.Set(transform, p010: true, requireMediaFoundation, out width, out height, out stride);
        colorChecked = false;
    }

    private unsafe void CheckHlgColor()
    {
        using var type = Mf.GetOutputType(video!.Pointer);
        if (!Matches(TransferFunction, 16) || !Matches(Primaries, 9) || !Matches(YuvMatrix, 4) || !Matches(NominalRange, 2))
            throw new NotSupportedException("The decoder did not report limited-range BT.2020 HLG.");
        colorChecked = true;

        bool Matches(Guid key, uint expected)
        {
            uint actual;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)ComInterop.Slot(type.Pointer, 7))(
                type.Pointer, &key, &actual);
            // Some AV1 MFTs omit metadata. The validated sequence is authoritative
            // in that case, but never accept an explicitly conflicting output type.
            const int attributeNotFound = unchecked((int)0xc00d36e6);
            return hr >= 0 ? actual == expected : av1 && av1Configured && hr == attributeNotFound;
        }
    }

    public void Reset()
    {
        input.Reset(this);
        ReleaseDecoder();
    }

    private void ReleaseDecoder()
    {
        using var previous = fallback;
        fallback = null;
        av1Configured = false;
        colorChecked = false;
        frameDuration = default;
        var active = video;
        video = null;
        if (active != null)
            using (active) Mf.ShutdownTransform(active.Pointer);
    }

    public void Dispose()
    {
        if (!input.TryDispose()) return;
        using (runtime)
        using (ownedDevice)
        using (manager)
            ReleaseDecoder();
    }
}
