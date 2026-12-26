using HaishinKit.Interop.Windows;
using HaishinKit.Codecs;
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Devices.MediaFoundation;

/// <summary>Enumerates and reads Windows Media Foundation capture devices.</summary>
/// <remarks>Call on a COM MTA thread. UI callers can enumerate with Task.Run and run capture on a dedicated worker.</remarks>
internal static unsafe partial class MediaFoundationCapture
{
    private static readonly Guid SourceType = new("c60ac5fe-252a-478f-a0ef-bc8fa5f7cad3");
    private static readonly Guid CameraType = new("8ac3587a-4ae7-42d8-99e0-0a6013eef90f");
    private static readonly Guid MicrophoneType = new("14dd9a1c-7cff-41be-b1b9-ba1ac6ecb571");
    private static readonly Guid CameraId = new("58f0aad8-22bf-4f8a-bb3d-d2c4978c6e2f");
    private static readonly Guid MicrophoneId = new("30da9258-feb9-47a7-a453-763a7a8e1c5f");
    private static readonly Guid FriendlyName = new("60d0e559-52f8-4fa2-bbce-acdb34a8ec01");
    private static readonly Guid AdvancedVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid AudioResampler = new("f447b69e-1884-4a7e-8055-346f74d6edb3");

    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out nint attributes, uint capacity);
    [DllImport("mf.dll")] private static extern int MFEnumDeviceSources(nint attributes, out nint* devices, out uint count);
    [DllImport("mf.dll")] private static extern int MFCreateDeviceSource(nint attributes, out nint source);
    [DllImport("mfreadwrite.dll")] private static extern int MFCreateSourceReaderFromMediaSource(nint source, nint attributes, out nint reader);
    [DllImport("mfplat.dll")] private static extern int MFGetStrideForBitmapInfoHeader(uint format, uint width, out int stride);

    private const string Prefix = "mf:";
    private const string Backend = "Media Foundation";

    internal static void Discover(EndpointDiscovery scan)
    {
        scan.Probe(Backend, () =>
        {
            using var runtime = new MediaFoundationRuntime();
            foreach (var kind in new[] { MediaDeviceKind.Camera, MediaDeviceKind.Microphone })
                scan.Probe(Backend, () => Enumerate(kind, scan), kind);
        }, MediaDeviceKind.Camera, MediaDeviceKind.Microphone);
    }

    private static void Enumerate(MediaDeviceKind kind, EndpointDiscovery scan)
    {
        bool video = kind == MediaDeviceKind.Camera;
        using var attributes = CreateAttributes();
        Mf.SetGuid(attributes.Pointer, SourceType, video ? CameraType : MicrophoneType);
        ComInterop.Check(MFEnumDeviceSources(attributes.Pointer, out nint* devices, out uint count));
        try
        {
            for (uint index = 0; index < count; index++)
            {
                nint device = devices[index];
                scan.Probe(Backend, () =>
                {
                    string? id = ReadString(device, video ? CameraId : MicrophoneId);
                    scan.AddWindowsEndpoint(Backend, kind, Prefix, id, () => ReadString(device, FriendlyName));
                }, kind);
            }
        }
        finally
        {
            for (uint index = 0; index < count; index++)
                ComInterop.Release(devices[index]);
            Marshal.FreeCoTaskMem((nint)devices);
        }
    }

    internal static void ReadCamera(MediaDevice device, Action<ScreenFrame> receive, CancellationToken cancellation,
        (int Width, int Height, int FrameRate) request)
    {
        // A synchronous ReadSample can block. Expiry interrupts it through the same
        // MTA source shutdown as a requested stop, without abandoning the reader.
        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Read(device, (reader, stream) =>
        {
            using var output = Mf.CreateType();
            MfMediaType.SetFormat(output.Pointer, 0x73646976, 22); // vids, RGB32
            if (!TryCameraMode(reader, stream, output.Pointer, request, cancellation))
                SetType(reader, stream, output.Pointer);
            var (width, height, stride) = ReadVideoFormat(reader, stream);
            ReadCameraSamples(reader, stream, sample =>
            {
                var frame = ReadCameraBuffer(sample, width, height, stride);
                cancellation.ThrowIfCancellationRequested();
                receive(frame);
            }, () => (width, height, stride) = ReadVideoFormat(reader, stream), interrupt, cancellation, TimeProvider.System);
        }, cancellation, shutdownSignal: interrupt.Token);
    }

    private static (int Width, int Height, int Stride) ReadVideoFormat(nint reader, uint stream)
    {
        using var current = GetType(reader, stream);
        ulong size;
        Guid key = FrameSize;
        ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)ComInterop.Slot(current.Pointer, 8))(
            current.Pointer, &key, &size));
        int width = checked((int)(size >> 32));
        int height = checked((int)(size & uint.MaxValue));
        int stride;
        if (TryReadUInt32(current.Pointer, DefaultStride, out uint value))
            stride = unchecked((int)value);
        else
            ComInterop.Check(MFGetStrideForBitmapInfoHeader(22, (uint)width, out stride));
        return (width, height, stride);
    }

    internal static void ReadMicrophone(MediaDevice device, Action<ReadOnlySpan<short>> receive, CancellationToken cancellation)
    {
        // Device sessions deliver 48 kHz stereo. Managed tracks convert to the mixer rate.
        const uint sampleRate = 48_000;
        const uint channelCount = 2;
        using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        Read(device, (reader, stream) =>
        {
            using var native = GetType(reader, stream);
            using var pcm = MfMediaType.CreatePcmType(ReadUInt32(native.Pointer, MfMediaType.SampleRate),
                ReadUInt32(native.Pointer, MfMediaType.ChannelCount));
            // Some endpoints expose only their native (often floating-point) format to the reader.
            bool pcmAccepted = TrySetType(reader, stream, pcm.Pointer) >= 0;
            using var actual = GetType(reader, stream);
            uint rate = ReadUInt32(actual.Pointer, MfMediaType.SampleRate);
            uint channels = ReadUInt32(actual.Pointer, MfMediaType.ChannelCount);
            if (pcmAccepted && rate == sampleRate && channels == channelCount)
            {
                ReadPcm(reader, stream, receive, cancellation, interrupt);
                return;
            }
            using var resampler = Mf.CreateTransform(AudioResampler);
            using var stereo = MfMediaType.CreatePcmType(sampleRate, channelCount);
            Mf.SetType(resampler.Pointer, actual.Pointer, input: true);
            Mf.SetType(resampler.Pointer, stereo.Pointer, input: false);
            Mf.Message(resampler.Pointer, 0x10000000); // MFT_MESSAGE_NOTIFY_BEGIN_STREAMING
            Mf.Message(resampler.Pointer, 0x10000003); // MFT_MESSAGE_NOTIFY_START_OF_STREAM
            uint align = ReadUInt32(actual.Pointer, MfMediaType.BlockAlign);
            ReadPcm(reader, stream, receive, cancellation, interrupt, resampler.Pointer, align, rate);
        }, cancellation, shutdownSignal: interrupt.Token);
    }

    private static void ReadPcm(nint reader, uint stream, Action<ReadOnlySpan<short>> receive,
        CancellationToken cancellation, CancellationTokenSource interrupt, nint resampler = 0, uint align = 0, uint rate = 0)
    {
        // Only delivered PCM counts. Stream ticks and samples buffered by the
        // resampler must not extend the deadline for a blocked ReadSample.
        var packets = new EncodedPacketBuffer();
        MicrophoneTimeout.ReadCore(receive, cancellation, deliver =>
        {
            ReadSamples(reader, stream, sample =>
            {
                EncodedPacketWriter writer = new(packets);
                long? offset = null;
                Mf.ReadPacketInto(sample, ref writer, null, ref offset);
                var packet = packets.TakeSingle(MicrophoneTimeout.MaximumRetainedBytes);
                if (resampler == 0)
                {
                    deliver(MemoryMarshal.Cast<byte, short>(packet.Data.Span));
                    return;
                }
                // Push copies into an independent native sample. Reuse the input slot
                // for each output only after Push and the previous callback return.
                long frames = packet.Data.Length / align;
                Mf.Push(resampler, packet.Data.Span, packet.PresentationTime.Ticks, frames * 10_000_000 / rate);
                while (Mf.PullInto(resampler, ref writer, null, ref offset, minimumBufferBytes: 8192))
                {
                    var converted = packets.TakeSingle(MicrophoneTimeout.MaximumRetainedBytes);
                    deliver(MemoryMarshal.Cast<byte, short>(converted.Data.Span));
                }
            }, cancellation, interrupt: interrupt.Token);
        }, interrupt.Cancel, TimeProvider.System, static pcm => !pcm.IsEmpty);
    }

    private static void Read(MediaDevice device, Action<nint, uint> read, CancellationToken cancellation,
        CancellationToken shutdownSignal)
    {
        if (!device.Id.StartsWith(Prefix, StringComparison.Ordinal) || device.Id.Length == Prefix.Length)
            throw new ArgumentException("Choose a device from MediaDevices.ListDevices().", nameof(device));
        bool video = device.Kind == MediaDeviceKind.Camera;
        using var runtime = new MediaFoundationRuntime();
        using var attributes = CreateAttributes();
        Mf.SetGuid(attributes.Pointer, SourceType, video ? CameraType : MicrophoneType);
        Guid id = video ? CameraId : MicrophoneId;
        fixed (char* value = device.Id[Prefix.Length..])
            ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, char*, int>)ComInterop.Slot(attributes.Pointer, 25))(
                attributes.Pointer, &id, value));
        cancellation.ThrowIfCancellationRequested();
        ComInterop.Check(MFCreateDeviceSource(attributes.Pointer, out nint source));
        using var sourceOwner = new ComObject(source);
        try
        {
            cancellation.ThrowIfCancellationRequested();

            // A microphone usually returns the active ReadSample promptly. Give it time to exit
            // on its own thread before calling Shutdown concurrently with the source reader.
            using var delayedInterrupt = video ? null : new CancellationTokenSource();
            using var scheduleInterrupt = delayedInterrupt is null ? default :
                shutdownSignal.Register(() => delayedInterrupt.CancelAfter(TimeSpan.FromMilliseconds(250)));
            var interrupt = delayedInterrupt?.Token ?? shutdownSignal;
            using var registration = interrupt.Register(() =>
            {
                int result = ComInterop.CoInitializeEx(0, 0);
                try { Shutdown(source); }
                finally { if (result >= 0) ComInterop.CoUninitialize(); }
            });
            using var readerAttributes = CreateAttributes();
            if (video)
                Mf.SetUInt32(readerAttributes.Pointer, AdvancedVideoProcessing, 1);
            ComInterop.Check(MFCreateSourceReaderFromMediaSource(source, readerAttributes.Pointer, out nint reader));
            using var readerOwner = new ComObject(reader);
            uint stream = video ? 0xffff_fffc : 0xffff_fffd;
            try
            {
                read(reader, stream);
                cancellation.ThrowIfCancellationRequested();
            }
            finally
            {
                // Finish any concurrent shutdown before releasing the reader and source.
                scheduleInterrupt.Dispose();
                registration.Dispose();
            }
        }
        catch (COMException) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellation);
        }
        finally { Shutdown(source); }
    }

    private static ScreenFrame ReadCameraBuffer(nint sample, int width, int height, int stride)
    {
        nint pointer;
        ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)ComInterop.Slot(sample, 41))(sample, &pointer));
        using var buffer = new ComObject(pointer);
        byte* bytes;
        uint length;
        ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)ComInterop.Slot(pointer, 3))(
            pointer, &bytes, null, &length));
        try { return ConvertCameraFrame(new ReadOnlySpan<byte>(bytes, checked((int)length)), width, height, stride); }
        finally { ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, int>)ComInterop.Slot(pointer, 4))(pointer)); }
    }

    private static ScreenFrame ConvertCameraFrame(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        byte[] nv12 = new byte[Nv12Size.ByteCount(width, height)];
        if (stride < 0)
        {
            // Bottom-up RGB32, possibly with padding at the end of each row.
            int row = checked(width * 4);
            int pitch = checked(-stride);
            if (pitch < row || (long)(height - 1) * pitch + row > pixels.Length)
                throw new ArgumentException("The RGB32 buffer or stride is too small.", nameof(pixels));
            ScreenFrame.CopyOpaqueBgra32ToNv12Core(pixels, width, height, stride, nv12);
        }
        else
            ScreenFrame.CopyOpaqueBgra32ToNv12(pixels, width, height, stride, nv12);
        return new ScreenFrame(nv12, width, height);
    }

    private static void ReadSamples(nint reader, uint stream, Action<nint> receive, CancellationToken cancellation,
        Action? formatChanged = null, CancellationToken interrupt = default)
    {
        while (!cancellation.IsCancellationRequested && !interrupt.IsCancellationRequested)
        {
            uint flags;
            nint sample = 0; // Never reuse the last pointer if shutdown interrupts ReadSample.
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, nint*, int>)ComInterop.Slot(reader, 9))(
                reader, stream, 0, null, &flags, null, &sample);
            using var packet = new Mf.ScopedReference(sample);
            // CancelAsync marks the session before notifying the linked shutdown token.
            cancellation.ThrowIfCancellationRequested();
            interrupt.ThrowIfCancellationRequested();
            ComInterop.Check(hr);
            if ((flags & 3) != 0)
                throw new InvalidOperationException("The capture device stopped delivering samples.");
            if ((flags & 0x20) != 0)
            {
                if (formatChanged is null)
                    throw new InvalidOperationException("The capture device changed its output format.");
                formatChanged();
            }
            if (sample != 0)
                receive(sample);
        }
    }

    private static void Shutdown(nint source) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)ComInterop.Slot(source, 12))(source);

    private static ComObject CreateAttributes()
    {
        ComInterop.Check(MFCreateAttributes(out nint attributes, 2));
        return new ComObject(attributes);
    }

    private static ComObject GetType(nint reader, uint stream)
    {
        nint type;
        ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)ComInterop.Slot(reader, 6))(reader, stream, &type));
        return new ComObject(type);
    }

    private static void SetType(nint reader, uint stream, nint type) =>
        ComInterop.Check(TrySetType(reader, stream, type));

    private static int TrySetType(nint reader, uint stream, nint type) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)ComInterop.Slot(reader, 7))(reader, stream, 0, type);

    private static string? ReadString(nint attributes, Guid key)
    {
        char* text;
        uint length;
        const int AttributeNotFound = unchecked((int)0xc00d36e6);
        int result = ((delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint*, int>)ComInterop.Slot(attributes, 13))(
            attributes, &key, &text, &length);
        if (result == AttributeNotFound)
            return null;
        ComInterop.Check(result);
        try { return new string(text, 0, checked((int)length)); }
        finally { Marshal.FreeCoTaskMem((nint)text); }
    }

    private static bool TryReadUInt32(nint type, Guid key, out uint value)
    {
        uint result;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)ComInterop.Slot(type, 7))(type, &key, &result);
        value = result;
        return hr >= 0;
    }

    private static uint ReadUInt32(nint type, Guid key)
    {
        uint result;
        ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)ComInterop.Slot(type, 7))(type, &key, &result));
        return result;
    }
}
