using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Playback;
using HaishinKit.Mixer.Screens;
using HaishinKit.Interop.MediaFoundation;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class H264PlaybackDecoder(DecodedMediaPlayback? playback, bool waitingForIdr = false, bool hevc = false,
    VideoDecoderOutput? output = null, DxgiVideoDevice? device = null, GpuVideoDecoderOutput? gpuOutput = null,
    bool av1 = false, bool requireDecoderSamples = false) : IDisposable
{
    private readonly DecodedMediaPlayback? receiver = DecodedMediaPlayback.Receiver(output);
    private Func<int, byte[]>? rent;
    private bool IsAvc => !hevc && !av1;
    private readonly AvcDisplayCrop displayCrop = new();
    private ComObject? video, manager;
    private int width, height, stride;
    private MfNv12Color color;
    private byte[] sps = [], pps = [];
    private static readonly Guid VideoClass = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");

    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid VideoNominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    private static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan presentationOffset = default, TimeSpan? dts = null, bool observeBeforePresentationOffset = false)
    {
        bool idr = IsAvc && CacheParameterSets(data);
        if (waitingForIdr)
        {
            if (!idr)
                return;
            data = (byte[])[.. sps, .. pps, .. data];
            waitingForIdr = false;
        }
        if (IsAvc) displayCrop.Observe(data);
        Initialize();
        Mf.Push(video!.Pointer, data, pts.Ticks, 333333, dts?.Ticks);
        QueueOutput(presentationOffset, observeBeforePresentationOffset);
    }

    internal void Initialize()
    {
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
        if (video is null)
            return;
        Mf.Message(video.Pointer, 0x10000002); // Notify end of stream.
        Mf.Message(video.Pointer, 1); // Drain delayed pictures.
        QueueOutput(TimeSpan.Zero);
    }

    private void QueueOutput(TimeSpan presentationOffset, bool observeBeforePresentationOffset = false)
    {
        // Either callback can reset, replace or dispose this transform.
        var active = video;
        if (device != null)
        {
            while (active != null && ReferenceEquals(active, video))
            {
                DxgiNv12Frame? next;
                byte[]? host;
                long pts, duration;
                try
                {
                    next = Mf.PullDxgi(active.Pointer, device, displayCrop.DisplayRectangle(width, height),
                        output != null, out host, out pts, out duration);
                }
                catch (COMException error) when (error.HResult == unchecked((int)0xc00d6d61))
                {
                    SetVideoOutput(video!.Pointer);
                    next = Mf.PullDxgi(active.Pointer, device, displayCrop.DisplayRectangle(width, height),
                        output != null, out host, out pts, out duration);
                }
                var time = TimeSpan.FromTicks(pts) + presentationOffset;
                var period = TimeSpan.FromTicks(duration);
                if (next != null)
                {
                    using (next) color.Deliver(next, time, period, gpuOutput!, output);
                }
                else if (host != null) output!(HostPicture(host), time, period);
                else return;
            }
            return;
        }

        while (active != null && ReferenceEquals(active, video) && PullVideo() is { } frame)
        {
            TimeSpan decodedPts = TimeSpan.FromTicks(frame.Timestamp);
            var picture = HostPicture(frame.Data);
            var duration = TimeSpan.FromTicks(333333);
            if (receiver != null)
                receiver.AddOwnedVideo(picture, decodedPts + presentationOffset, duration);
            else if (output is not null)
                output(picture, decodedPts + presentationOffset, duration);
            else
                playback!.AddVideo(decodedPts + presentationOffset, duration, picture, observeBeforePresentationOffset ? decodedPts : null);
        }
    }

    private ScreenFrame HostPicture(byte[] data)
    {
        var picture = color.Normalize(PackVideo(data), width, height);
        return IsAvc ? displayCrop.Apply(picture) : picture;
    }

    private bool CacheParameterSets(ReadOnlySpan<byte> data)
    {
        int start = AnnexB.FindStartCode(data, 0, out int prefix);
        while (start + prefix < data.Length)
        {
            int type = data[start + prefix] & 31;
            if (type is >= 1 and <= 5)
                return type == 5;
            int next = AnnexB.FindStartCode(data, start + prefix, out int nextPrefix);
            if (type == 7)
                sps = data[start..next].ToArray();
            else if (type == 8)
                pps = data[start..next].ToArray();
            start = next;
            prefix = nextPrefix;
        }
        return false;
    }

    private EncodedSample? PullVideo()
    {
        if (receiver != null) rent ??= receiver.RentPicture;
        try { return Mf.Pull(video!.Pointer, rent: rent); }
        catch (COMException error) when (error.HResult == unchecked((int)0xc00d6d61))
        {
            SetVideoOutput(video!.Pointer);
            return Mf.Pull(video!.Pointer, rent: rent);
        }
    }

    private unsafe void SetVideoOutput(nint transform)
    {
        for (uint i = 0; ; i++)
        {
            nint pointer;
            ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)ComInterop.Slot(transform, 14))(transform, 0, i, &pointer));
            using var type = new ComObject(pointer);
            Guid key = Subtype, subtype;
            ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)ComInterop.Slot(pointer, 10))(pointer, &key, &subtype));
            if (subtype != Nv12)
                continue;
            Mf.SetType(transform, pointer, input: false);
            // Recheck after stream changes too. A D3D manager alone does not
            // rule out a transform that always requires caller-owned host memory.
            if (av1 || requireDecoderSamples) Mf.RequireDecoderSamples(transform);
            key = FrameSize;
            ulong size;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)ComInterop.Slot(pointer, 8))(pointer, &key, &size);
            width = hr < 0 ? 0 : (int)(size >> 32);
            height = hr < 0 ? 0 : (int)(size & uint.MaxValue);
            key = DefaultStride;
            uint value;
            stride = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)ComInterop.Slot(pointer, 7))(pointer, &key, &value) < 0 ? width : (int)value;
            if (hevc || gpuOutput != null)
                color = MfNv12Color.FromMediaType(ReadUInt32(pointer, YuvMatrix), ReadUInt32(pointer, VideoNominalRange),
                    requireDirect: device != null && output == null);
            return;
        }
    }

    private static unsafe uint ReadUInt32(nint attributes, Guid key)
    {
        uint value;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)ComInterop.Slot(attributes, 7))(attributes, &key, &value) < 0
            ? 0 : value;
    }

    private byte[] PackVideo(byte[] frame)
    {
        // Locking a DXGI media buffer may return a tightly packed copy even
        // when the negotiated default stride includes hardware alignment.
        if (device != null && frame.Length == HaishinKit.Mixer.Video.Nv12Size.ByteCount(width, height))
            return frame;
        if (width <= 0 || height <= 0 || ((width | height) & 1) != 0 || stride < width ||
            (long)stride * (height + height / 2) > frame.Length)
            throw new InvalidDataException($"Unexpected NV12 dimensions: {width}x{height}, stride {stride}, {frame.Length} bytes.");
        int rows = height + height / 2;
        if (stride == width && frame.Length == width * rows)
            return frame;
        byte[] packed = new byte[checked(width * rows)];
        for (int y = 0; y < rows; y++)
            frame.AsSpan(y * stride, width).CopyTo(packed.AsSpan(y * width));
        return packed;
    }


    public void Reset(bool requireIdr = true)
    {
        ReleaseTransform();
        waitingForIdr = requireIdr && IsAvc;
        displayCrop.Reset();
        if (!requireIdr)
        {
            sps = [];
            pps = [];
        }
    }

    private void ReleaseTransform()
    {
        var active = video;
        var deviceManager = manager;
        video = null;
        manager = null;
        // Only the AV1 activation detaches the transform and transfers shutdown
        // responsibility to us. Keep its device manager alive through shutdown.
        using (deviceManager)
        using (active)
            if (av1 && active != null) Mf.ShutdownTransform(active.Pointer);
    }

    public void Dispose() => ReleaseTransform();
}
