using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Playback;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class H264PlaybackDecoder(DecodedMediaPlayback? playback, bool waitingForIdr = false, bool hevc = false,
    VideoDecoderOutput? output = null, DxgiVideoDevice? device = null, GpuVideoDecoderOutput? gpuOutput = null,
    bool av1 = false, bool requireDecoderSamples = false) : IDisposable
{
    private readonly AutomaticVideoDecoder.HostOutput? host = output == null ? null : new(output);
    private bool IsAvc => !hevc && !av1;
    private readonly AvcDisplayCrop displayCrop = new();
    private MfVideoDecoderInput input;
    private ComObject? video, manager;
    private int width, height, stride;
    private DecodedFrameDuration frameDuration;
    private MfNv12Color color;
    private AvcParameterSets avc;
    private static readonly Guid VideoClass = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");

    private static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid VideoNominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan presentationOffset = default, TimeSpan? dts = null, bool observeBeforePresentationOffset = false)
    {
        input.EnsureActive(this);
        if (IsAvc)
        {
            var unit = avc.Observe(data);
            if (waitingForIdr)
            {
                if (!unit.HasIdr) return;
                data = avc.Restore(data, unit);
                waitingForIdr = false;
            }
            displayCrop.Observe(data);
        }
        if (video is null) Initialize();
        Mf.Push(video!.Pointer, data, pts.Ticks, DecodedFrameDuration.NominalTicks, dts?.Ticks);
        QueueOutput(presentationOffset, observeBeforePresentationOffset);
    }

    internal void Initialize()
    {
        input.EnsureActive(this);
        if (video is not null)
            return;
        try
        {
            if (device != null) manager = Mf.CreateDxgiDeviceManager(device);
            if (av1)
            {
                if (manager == null) throw new NotSupportedException("AV1 requires a D3D11 device.");
                video = Mf.CreateAv1DxgiDecoder(Configure);
                return;
            }
            video = hevc ? Mf.CreateHevcPlaybackTransform() : Mf.CreateTransform(VideoClass);
            Configure(video.Pointer);
        }
        catch
        {
            ReleaseTransform();
            throw;
        }
    }

    private void Configure(nint transform)
    {
        if (manager != null) Mf.SetVideoDeviceManager(transform, manager.Pointer);
        using var type = Mf.CreateType();
        MfMediaType.SetFormat(type.Pointer, 0x73646976, av1 ? Mf.Av1Subtype : hevc ? 0x43564548u : 0x34363248u);
        Mf.SetType(transform, type.Pointer, input: true);
        SetVideoOutput(transform);
        Mf.Message(transform, 0x10000000);
        Mf.Message(transform, 0x10000003);
    }

    public void Drain()
    {
        if (input.BeginDrain(video, this) && video != null)
            QueueOutput(TimeSpan.Zero);
    }

    private void QueueOutput(TimeSpan presentationOffset, bool observeBeforePresentationOffset = false)
    {
        // Either callback can reset, replace or dispose this transform.
        var active = video;
        while (active != null && ReferenceEquals(active, video))
        {
            DxgiVideoFrame? image;
            byte[]? pixels;
            long timestamp, duration;
            var layout = Layout();
            try { image = Mf.PullVideo(active.Pointer, device, layout, out pixels, out timestamp, out duration); }
            catch (COMException error) when (error.HResult == unchecked((int)0xc00d6d61))
            {
                SetVideoOutput(active.Pointer);
                layout = Layout();
                image = Mf.PullVideo(active.Pointer, device, layout, out pixels, out timestamp, out duration);
            }
            if (image == null && pixels == null) return;
            using (image)
            {
                var decodedPts = TimeSpan.FromTicks(timestamp);
                var time = decodedPts + presentationOffset;
                var period = frameDuration.Next(decodedPts, sampleTicks: duration);
                if (image != null)
                    color.Deliver(image, time, period, gpuOutput!, host);
                else
                {
                    var picture = color.Normalize(pixels!, layout.Crop.Width, layout.Crop.Height);
                    if (host is { } destination) destination.Deliver(picture, time, period);
                    else playback!.AddVideo(time, period, picture, observeBeforePresentationOffset ? decodedPts : null);
                }
            }
        }
    }

    private MfVideoDecoderOutput Layout() =>
        new(width, height, stride, false, displayCrop.DisplayRectangle(width, height), host);

    private void SetVideoOutput(nint transform) =>
        MfVideoDecoderOutput.Set(transform, p010: false, av1 || requireDecoderSamples, out width, out height, out stride,
            hevc || gpuOutput != null ? ReadColor : null);

    private void ReadColor(nint pointer) =>
        color = MfNv12Color.FromMediaType(ReadUInt32(pointer, YuvMatrix), ReadUInt32(pointer, VideoNominalRange),
            requireDirect: device != null && host == null);

    private static unsafe uint ReadUInt32(nint attributes, Guid key)
    {
        uint value;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)ComInterop.Slot(attributes, 7))(attributes, &key, &value) < 0
            ? 0 : value;
    }

    public void Reset(bool requireIdr = true)
    {
        input.Reset(this);
        ReleaseTransform();
        waitingForIdr = requireIdr && IsAvc;
        displayCrop.Reset();
        if (!requireIdr) avc = default;
    }

    private void ReleaseTransform()
    {
        var active = video;
        var deviceManager = manager;
        video = null;
        manager = null;
        frameDuration = default;
        // Only the AV1 activation detaches the transform and transfers shutdown
        // responsibility to us. Keep its device manager alive through shutdown.
        using (deviceManager)
        using (active)
            if (av1 && active != null) Mf.ShutdownTransform(active.Pointer);
    }

    public void Dispose()
    {
        if (input.TryDispose()) ReleaseTransform();
    }
}
