using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Codecs.MediaFoundation;
using System.Runtime.InteropServices;

namespace HaishinKit.Interop.MediaFoundation;

internal static unsafe partial class Mf
{
    private static readonly Guid VideoEncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid AsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private static readonly Guid D3dAware = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    private static readonly Guid ShutdownInterface = new("97ec2ea4-0e42-4937-97ac-9d6d328824e1");
    private static readonly Guid TransformClsid = new("6821c42b-65a4-4e82-99bc-9a88205ecd0c");
    private static readonly Guid NvidiaH264Encoder = new("60f44560-5a20-4857-bfef-d29773cb8040");
    private static readonly Guid NvidiaHevcEncoder = new("966f107c-8ea2-425d-b822-e4a71bef01d7");

    [StructLayout(LayoutKind.Sequential)]
    private record struct RegisterType(Guid Major, Guid Subtype);

    [DllImport("mfplat.dll")]
    private static extern int MFTEnumEx(Guid category, uint flags, in RegisterType input,
        in RegisterType output, out nint activations, out uint count);

    [DllImport("mfplat.dll", EntryPoint = "MFTEnumEx")]
    private static extern int EnumerateVideoEncoders(Guid category, uint flags, nint input,
        in RegisterType output, out nint activations, out uint count);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateDXGISurfaceBuffer(in Guid riid, nint surface,
        uint subresource, int bottomUp, out nint buffer);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateDXGIDeviceManager(out uint token, out nint manager);

    internal static ComObject CreateDxgiDeviceManager(DxgiVideoDevice device)
    {
        using var retained = device.RetainDevice();
        Check(MFCreateDXGIDeviceManager(out uint token, out nint pointer));
        var manager = new ComObject(pointer);
        try
        {
            // IMFDXGIDeviceManager.ResetDevice
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Slot(pointer, 7))(pointer, retained.Pointer, token));
            return manager;
        }
        catch
        {
            manager.Dispose();
            throw;
        }
    }

    internal static ComObject CreateHardwareVideoTransform(nint manager, bool hevc,
        int width = MediaFoundationVideoCodec.Width, int height = MediaFoundationVideoCodec.Height,
        int frameRate = MediaFoundationVideoCodec.FrameRate, int bitrate = 1_800_000, uint? gopSize = null, bool hlg = false,
        int? h264Profile = null, uint? h264Level = null, int maxBFrames = 0)
    {
        var video = new Guid("73646976-0000-0010-8000-00aa00389b71");
        var nv12 = new Guid("3231564e-0000-0010-8000-00aa00389b71");
        var subtype = new Guid(hevc ? "43564548-0000-0010-8000-00aa00389b71" : "34363248-0000-0010-8000-00aa00389b71");
        var input = new RegisterType(video, nv12);
        var output = new RegisterType(video, subtype);
        // Main10-capable hardware MFTs may only advertise NV12 during enumeration.
        // Test P010 during negotiation, including on non-NVIDIA devices.
        nint registrations;
        uint count;
        Check(hlg
            ? EnumerateVideoEncoders(VideoEncoderCategory, 0x44, 0, in output, out registrations, out count)
            : MFTEnumEx(VideoEncoderCategory, 0x44, in input, in output, out registrations, out count));
        Exception? lastError = null;
        try
        {
            var transforms = new ReadOnlySpan<nint>((void*)registrations, (int)count);
            foreach (nint activation in transforms)
            {
                ComObject? transform = null;
                try
                {
                    if (manager == 0 && !hlg)
                    {
                        Guid key = TransformClsid;
                        Guid clsid;
                        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(activation, 10))(activation, &key, &clsid));
                        if (clsid != (hevc ? NvidiaHevcEncoder : NvidiaH264Encoder))
                            continue;
                    }
                    Guid iid = TransformInterface;
                    nint pointer;
                    // IMFActivate extends IMFAttributes. ActivateObject follows the inherited methods.
                    Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(activation, 33))(activation, &iid, &pointer));
                    transform = new ComObject(pointer);
                    nint attributes;
                    Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(pointer, 8))(pointer, &attributes));
                    using var properties = new ComObject(attributes);
                    SetUInt32(attributes, AsyncUnlock, 1);
                    if (manager != 0)
                    {
                        SetVideoDeviceManager(pointer, manager, attributes);
                    }
                    MediaFoundationVideoCodec.Configure(pointer, hevc, width: width, height: height,
                        frameRate: frameRate, bitrate: bitrate, gopSize: gopSize, hlg: hlg,
                        h264Profile: h264Profile, level: h264Level, maxBFrames: maxBFrames);
                    ComObject configured = transform;
                    transform = null;
                    return configured;
                }
                catch (Exception error) when (error is COMException or NotSupportedException ||
                    (hlg && error is ArgumentException or UnauthorizedAccessException or InvalidCastException))
                {
                    lastError = error;
                }
                finally
                {
                    if (transform is not null)
                    {
                        try { ShutdownTransform(transform.Pointer); }
                        finally { transform.Dispose(); }
                    }
                }
            }
        }
        finally
        {
            for (int index = 0; index < count; index++)
                Release(((nint*)registrations)[index]);
            Marshal.FreeCoTaskMem(registrations);
        }
        if (hlg)
            throw new NotSupportedException("No Media Foundation hardware encoder accepted HEVC Main10 and P010 HLG.", lastError);
        string encoder = manager == 0 ? "NVIDIA NVENC" : "D3D11-aware hardware";
        throw new NotSupportedException($"No {encoder} {(hevc ? "HEVC" : "H.264")} encoder accepted the NV12 input.", lastError);
    }

    internal static void SetVideoDeviceManager(nint transform, nint manager, nint attributes = 0)
    {
        nint owned = 0;
        if (attributes == 0)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(transform, 8))(transform, &owned));
            attributes = owned;
        }
        using var properties = new ScopedReference(owned);
        Guid aware = D3dAware;
        uint supported;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Slot(attributes, 7))(attributes, &aware, &supported));
        if (supported == 0)
            throw new NotSupportedException("The transform is not D3D11-aware.");
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nuint, int>)Slot(transform, 23))(transform, 2, (nuint)manager));
    }

    internal static DxgiNv12Frame? PullDxgi(nint transform, DxgiVideoDevice device,
        (int Left, int Top, int Width, int Height) crop, bool allowHost, out byte[]? host,
        out long timestamp, out long duration) =>
        (DxgiNv12Frame?)PullTexture(transform, device, crop, allowHost, false, out host, out timestamp, out duration);

    internal static DxgiP010Frame? PullP010(nint transform, DxgiVideoDevice device, int width, int height,
        bool allowHost, out byte[]? host, out long timestamp, out long duration) =>
        (DxgiP010Frame?)PullTexture(transform, device, (0, 0, width, height), allowHost, true,
            out host, out timestamp, out duration);

    private static DxgiVideoFrame? PullTexture(nint transform, DxgiVideoDevice device,
        (int Left, int Top, int Width, int Height) crop, bool allowHost, bool p010, out byte[]? host,
        out long timestamp, out long duration)
    {
        host = null;
        timestamp = duration = 0;
        using var requested = allowHost ? PrepareOutputSample(transform) : default;
        var output = new OutputBuffer { Sample = requested.Pointer };
        uint status;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, OutputBuffer*, uint*, int>)Slot(transform, 25))(
            transform, 0, 1, &output, &status);
        Release(output.Events);
        using var provided = new ScopedReference(output.Sample != requested.Pointer ? output.Sample : 0);
        if (hr == unchecked((int)0xC00D6D72)) return null;
        Check(hr);
        if (output.Sample == 0) throw new InvalidDataException("The decoder did not supply a texture.");
        long time, period;
        Check(((delegate* unmanaged[Stdcall]<nint, long*, int>)Slot(output.Sample, 35))(output.Sample, &time));
        timestamp = time;
        duration = ((delegate* unmanaged[Stdcall]<nint, long*, int>)Slot(output.Sample, 37))(output.Sample, &period) < 0 ||
            period <= 0 ? 333333 : period;
        if (output.Sample == requested.Pointer)
        {
            host = ReadPacket(output.Sample).Data;
            return null;
        }
        nint buffer;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(output.Sample, 40))(output.Sample, 0, &buffer));
        using var reference = new ScopedReference(buffer);
        try { return CopyDxgiBuffer(device, buffer, crop, p010); }
        catch (Exception error) when (allowHost && error is InvalidCastException or NotSupportedException
            or COMException or ArgumentException or UnauthorizedAccessException)
        {
            // A D3D-aware transform can still provide system-memory samples, or
            // the device can decline encoder-bound texture copies. Read this sample
            // before releasing it instead of pulling a second picture.
            host = ReadPacket(output.Sample).Data;
            return null;
        }
    }

    private static DxgiVideoFrame CopyDxgiBuffer(DxgiVideoDevice device, nint buffer,
        (int Left, int Top, int Width, int Height) crop, bool p010)
    {
        using var dxgi = Query(buffer, new Guid("e7174cfa-1c9e-48b1-8866-626226bfc258")); // IMFDXGIBuffer
        nint texture;
        Guid iid = DxgiVideoDevice.TextureInterface;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(dxgi.Pointer, 3))(dxgi.Pointer, &iid, &texture));
        using var source = new ScopedReference(texture);
        uint index;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(dxgi.Pointer, 4))(dxgi.Pointer, &index));
        // The MFT may immediately recycle this array slice after we release the sample.
        return device.CopyDecodedTexture(texture, index, p010, crop);
    }

    internal static void ShutdownTransform(nint transform)
    {
        try
        {
            using ComObject shutdown = Query(transform, ShutdownInterface);
            ((delegate* unmanaged[Stdcall]<nint, int>)Slot(shutdown.Pointer, 3))(shutdown.Pointer);
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { }
    }

    internal static uint? ReadEvent(nint generator)
    {
        nint message;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(generator, 3))(generator, 1, &message);
        if (hr == unchecked((int)0xC00D3E80)) // MF_E_NO_EVENTS_AVAILABLE
            return null;
        Check(hr);
        using var owned = new ScopedReference(message);
        uint type;
        int status;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(message, 33))(message, &type));
        Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(message, 35))(message, &status));
        Check(status);
        return type;
    }

    private static void AddSurface(nint packet, DxgiVideoFrame frame)
    {
        Check(MFCreateDXGISurfaceBuffer(in DxgiVideoDevice.TextureInterface, frame.Pointer, 0, 0, out nint pointer));
        using var buffer = new ScopedReference(pointer);
        uint bytes = (uint)frame.ByteCount;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(pointer, 6))(pointer, bytes));
        AddBuffer(packet, pointer);
    }

    internal static void ProbeP010Input(DxgiVideoDevice device, int width, int height)
    {
        using var frame = device.CreateP010Probe(width, height);
        using var sample = new ScopedReference(CreateSamplePointer());
        AddSurface(sample.Pointer, frame);
    }

    internal static void PushSurface(nint transform, DxgiVideoFrame frame, long timestamp, long duration)
    {
        using var sample = new ScopedReference(CreateSamplePointer());
        nint packet = sample.Pointer;
        AddSurface(packet, frame);
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(packet, 36))(packet, timestamp));
        Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(packet, 38))(packet, duration));
        Check(((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Slot(transform, 24))(transform, 0, packet, 0));
    }

    internal static void RefreshOutputType(nint transform)
    {
        nint selected;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Slot(transform, 14))(transform, 0, 0, &selected));
        using var type = new ScopedReference(selected);
        SetType(transform, type.Pointer, input: false);
    }
}
