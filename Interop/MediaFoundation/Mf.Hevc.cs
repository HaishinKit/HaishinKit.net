using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;
using System.Runtime.InteropServices;

namespace HaishinKit.Interop.MediaFoundation;

internal static unsafe partial class Mf
{
    private static readonly Guid VideoDecoderCategory = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");

    [DllImport("mfplat.dll", EntryPoint = "MFTEnumEx")]
    private static extern int EnumerateVideoDecoders(Guid category, uint flags, in RegisterType input,
        nint output, out nint activations, out uint count);

    internal const uint Av1Subtype = 0x31305641; // MFVideoFormat_AV1 ("AV01")

    internal static ComObject CreateP010HevcDecoder(Action<nint> configure) =>
        CreateSynchronousDecoder(0x43564548, configure, "HEVC decoder accepted Main10 and P010");

    internal static ComObject CreateAv1DxgiDecoder(Action<nint> configure, bool p010 = false) =>
        CreateSynchronousDecoder(Av1Subtype, configure, p010 ? "AV1 decoder accepted D3D11 and P010"
            : "AV1 decoder accepted D3D11 and NV12");

    internal static void RequireDecoderSamples(nint transform)
    {
        OutputInfo info;
        Check(((delegate* unmanaged[Stdcall]<nint, uint, OutputInfo*, int>)Slot(transform, 7))(transform, 0, &info));
        // D3D11-aware MFTs can still require caller-allocated system memory.
        const uint providesSamples = 0x100, canProvideSamples = 0x200;
        if ((info.Flags & (providesSamples | canProvideSamples)) == 0)
            throw new NotSupportedException("The decoder requires caller-provided output samples.");
    }

    private static ComObject CreateSynchronousDecoder(uint subtype, Action<nint> configure, string requirement)
    {
        const uint synchronousSorted = 0x41; // SYNCMFT | SORTANDFILTER
        var input = new RegisterType(new("73646976-0000-0010-8000-00aa00389b71"),
            new((int)subtype, 0, 0x0010, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71));
        // Some MFTs only expose the actual output type during negotiation.
        Check(EnumerateVideoDecoders(VideoDecoderCategory, synchronousSorted, in input, 0,
            out nint registrations, out uint count));
        Exception? lastError = null;
        var activations = new ReadOnlySpan<nint>((void*)registrations, checked((int)count));
        try
        {
            foreach (nint activation in activations)
            {
                ComObject? transform = null;
                try
                {
                    Guid iid = TransformInterface;
                    nint pointer;
                    Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(activation, 33))(
                        activation, &iid, &pointer));
                    transform = new ComObject(pointer);
                    configure(pointer);
                    // DetachObject transfers shutdown responsibility from IMFActivate to the caller.
                    Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(activation, 35))(activation));
                    return transform;
                }
                catch (Exception error)
                {
                    if (transform is not null)
                    {
                        ((delegate* unmanaged[Stdcall]<nint, int>)Slot(activation, 34))(activation);
                        transform.Dispose();
                    }
                    // Marshal maps E_INVALIDARG and E_ACCESSDENIED to managed exceptions.
                    // A rejected candidate must not prevent trying another transform.
                    if (error is not (COMException or NotSupportedException or NotImplementedException or ArgumentException or InvalidCastException or UnauthorizedAccessException))
                        throw;
                    lastError = error;
                }
            }
        }
        finally
        {
            foreach (nint activation in activations)
                Release(activation);
            Marshal.FreeCoTaskMem(registrations);
        }
        throw new NotSupportedException($"No synchronous Media Foundation {requirement}.", lastError);
    }

    internal static bool HasHevcDecoder()
    {
        try
        {
            using var runtime = new MediaFoundationRuntime();
            using var decoder = CreateHevcPlaybackTransform();
            return true;
        }
        catch (Exception error) when (error is COMException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static ComObject CreateHevcPlaybackTransform()
    {
        Guid video = new("73646976-0000-0010-8000-00aa00389b71");
        var input = new RegisterType(video, new("43564548-0000-0010-8000-00aa00389b71"));
        var output = new RegisterType(video, new("3231564e-0000-0010-8000-00aa00389b71"));
        const uint SyncAndSort = 0x41;
        Check(MFTEnumEx(VideoDecoderCategory, SyncAndSort, in input, in output, out nint registrations, out uint count));

        COMException? failure = null;
        try
        {
            var activations = new ReadOnlySpan<nint>((void*)registrations, (int)count);
            foreach (nint activation in activations)
            {
                Guid iid = TransformInterface;
                nint pointer;
                try
                {
                    // IMFActivate::ActivateObject follows the inherited IMFAttributes methods.
                    Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(activation, 33))(
                        activation, &iid, &pointer));
                    return new ComObject(pointer);
                }
                catch (COMException error)
                {
                    failure = error;
                }
            }
        }
        finally
        {
            for (int index = 0; index < count; index++)
                Release(((nint*)registrations)[index]);
            Marshal.FreeCoTaskMem(registrations);
        }

        throw new NotSupportedException("Native SRT HEVC requires a registered synchronous Windows HEVC decoder with NV12 output.", failure);
    }
}
