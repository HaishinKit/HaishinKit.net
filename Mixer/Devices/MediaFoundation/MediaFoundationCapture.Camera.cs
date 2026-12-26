using HaishinKit.Interop.Windows;
using HaishinKit.Interop.MediaFoundation;
using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Devices.MediaFoundation;

internal static unsafe partial class MediaFoundationCapture
{
    private static readonly Guid SourceReaderEx = new("7b981cf0-560e-4116-9875-b099895f23d7");
    private static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MinimumRate = new("d2e7558c-dc1f-403f-9a72-d28bb1eb3b5e");
    private static readonly Guid MaximumRate = new("e3371d41-b4cf-4a05-bd4e-20b88bb2c4d6");

    private static void ReadCameraSamples(nint reader, uint stream, Action<nint> receive, Action formatChanged,
        CancellationTokenSource interrupt, CancellationToken cancellation, TimeProvider clock)
    {
        var deadline = new CaptureReadDeadline(clock, cancellation, interrupt.Cancel);
        try
        {
            deadline.Arm(false);
            ReadSamples(reader, stream, sample =>
            {
                switch (deadline.CheckArrival())
                {
                    case CaptureReadDeadline.Arrival.Interrupted:
                        throw new OperationCanceledException(interrupt.Token);
                    case CaptureReadDeadline.Arrival.Late:
                        throw CameraFrameTimeout.Failure(deadline.Received);
                }
                receive(sample);
                deadline.Arm(true);
            }, cancellation, formatChanged, interrupt.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or COMException)
        {
            // Shutdown can end the loop normally or interrupt a reader operation.
            if (!deadline.Expired) throw;
        }
        finally { deadline.Dispose(); }
        cancellation.ThrowIfCancellationRequested();
        if (deadline.Expired) throw CameraFrameTimeout.Failure(deadline.Received);
    }

    private static bool TryCameraMode(nint reader, uint stream, nint rgb,
        (int Width, int Height, int FrameRate) request, CancellationToken cancellation)
    {
        // SetNativeMediaType selects the device format. Setting only the output type
        // can instead cause a video processor to resize the camera's default mode.
        if (Marshal.QueryInterface(reader, in SourceReaderEx, out nint extended) < 0) return false;
        using var owner = new ComObject(extended);
        return TryNativeCameraMode(extended, stream, rgb, request, cancellation);
    }

    private static bool TryNativeCameraMode(nint reader, uint stream, nint rgb,
        (int Width, int Height, int FrameRate) request, CancellationToken cancellation)
    {
        // GetNativeMediaType returns a copy. Keep the initial mode available if
        // none of the preferred native subtypes can be converted to RGB32.
        using var original = NativeType(reader, stream, uint.MaxValue); // MF_SOURCE_READER_CURRENT_TYPE_INDEX
        if (original is null) return false;
        var candidates = new List<(long Distance, double RateError, ulong OverrideRate, uint Index)>();
        for (uint index = 0; ; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            using var type = NativeType(reader, stream, index);
            if (type is null) break;
            ulong size = ReadPair(type.Pointer, FrameSize);
            long width = (uint)(size >> 32), height = (uint)size;
            if (width is < 2 or > 8192 || height is < 2 or > 8192 || ((width | height) & 1) != 0)
                continue;
            long distance = Math.Abs(width - request.Width) + Math.Abs(height - request.Height);
            double rate = Rate(ReadPair(type.Pointer, FrameRate));
            candidates.Add((distance, rate > 0 ? Math.Abs(rate - request.FrameRate) : double.PositiveInfinity, 0, index));
            // Keep the advertised rate as a fallback. Preserve the exact rational
            // endpoints when the device cannot reach the requested integer FPS.
            ulong minimum = ReadPair(type.Pointer, MinimumRate);
            ulong maximum = ReadPair(type.Pointer, MaximumRate);
            if (Rate(minimum) <= 0 || Rate(maximum) < Rate(minimum)) continue;
            ulong preferred = request.FrameRate < Rate(minimum) ? minimum :
                request.FrameRate > Rate(maximum) ? maximum : ((ulong)request.FrameRate << 32) | 1;
            if (Rate(preferred) != rate)
                candidates.Add((distance, Math.Abs(Rate(preferred) - request.FrameRate), preferred, index));
        }

        candidates.Sort(); // Nearest dimensions, then FPS. Prefer an unmodified type on ties.
        bool changed = false;
        foreach (var candidate in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            using var type = NativeType(reader, stream, candidate.Index);
            if (type is null) continue;
            if (candidate.OverrideRate != 0 && !TrySetFrameRate(type.Pointer, candidate.OverrideRate)) continue;
            if (!SetNativeType(reader, stream, type.Pointer)) continue;
            changed = true;
            if (TrySetType(reader, stream, rgb) >= 0) return true;
        }
        if (changed && !SetNativeType(reader, stream, original.Pointer))
            TrySetType(reader, stream, original.Pointer); // Try the base reader before the default RGB32 request.
        return false;
    }

    private static ComObject? NativeType(nint reader, uint stream, uint index)
    {
        nint type = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)ComInterop.Slot(reader, 5))(
            reader, stream, index, &type);
        return hr < 0 || type == 0 ? null : new ComObject(type);
    }

    private static bool SetNativeType(nint reader, uint stream, nint type)
    {
        uint flags;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint*, int>)ComInterop.Slot(reader, 13))(
            reader, stream, type, &flags) >= 0;
    }

    private static bool TrySetFrameRate(nint type, ulong ratio)
    {
        // IMFAttributes::SetUINT64. A rejected attribute only rules out this override.
        Guid key = FrameRate;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)ComInterop.Slot(type, 22))(
            type, &key, ratio) >= 0;
    }

    private static ulong ReadPair(nint type, Guid key)
    {
        ulong value;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)ComInterop.Slot(type, 8))(
            type, &key, &value) >= 0 ? value : 0;
    }

    private static double Rate(ulong pair) =>
        (uint)pair == 0 ? 0 : (pair >> 32) / (double)(uint)pair;
}
