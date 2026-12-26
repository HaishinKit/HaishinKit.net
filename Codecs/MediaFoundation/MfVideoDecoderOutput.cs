using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Interop.Windows;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Codecs.MediaFoundation;

// Snapshot the negotiated layout for one ProcessOutput call. A stream change
// invalidates the coded size, stride and display aperture together.
internal readonly record struct MfVideoDecoderOutput(int Width, int Height, int Stride, bool IsP010,
    (int Left, int Top, int Width, int Height) Crop, AutomaticVideoDecoder.HostOutput? Host)
{
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid P010 = new("30313050-0000-0010-8000-00aa00389b71");

    internal static unsafe void Set(nint transform, bool p010, bool requireDecoderSamples,
        out int width, out int height, out int stride, Action<nint>? readColor = null)
    {
        for (uint i = 0; ; i++)
        {
            nint pointer;
            ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)ComInterop.Slot(transform, 14))(transform, 0, i, &pointer));
            using var type = new ComObject(pointer);
            Guid key = Subtype, subtype;
            ComInterop.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)ComInterop.Slot(pointer, 10))(pointer, &key, &subtype));
            if (subtype != (p010 ? P010 : Nv12))
                continue;
            Mf.SetType(transform, pointer, input: false);
            // Recheck after each stream change. A D3D manager alone does not
            // rule out a transform that requires caller-owned host memory.
            if (requireDecoderSamples) Mf.RequireDecoderSamples(transform);
            key = FrameSize;
            ulong size;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)ComInterop.Slot(pointer, 8))(pointer, &key, &size);
            width = hr < 0 ? 0 : (int)(size >> 32);
            height = hr < 0 ? 0 : (int)(size & uint.MaxValue);
            key = DefaultStride;
            uint value;
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)ComInterop.Slot(pointer, 7))(pointer, &key, &value);
            stride = hr < 0 ? width * (p010 ? 2 : 1) : (int)value;
            readColor?.Invoke(pointer);
            return;
        }
    }

    // IMFMediaBuffer.Lock owns the source until Unlock. Copy just the displayed
    // rows to the final playback buffer, even when the coded picture is padded.
    internal byte[] Pack(ReadOnlySpan<byte> frame, bool dxgi)
    {
        int sampleBytes = IsP010 ? 2 : 1;
        int rowBytes = checked(Width * sampleBytes);
        int stride = Stride;
        bool validSize = Width > 0 && Height > 0 && ((Width | Height) & 1) == 0;
        // Lock can return contiguous rows even for a padded DXGI texture.
        // Keep the NV12 size check's argument and overflow errors on that path.
        if (dxgi && (IsP010 ? validSize && (long)Width * Height * 3 == frame.Length
                            : frame.Length == Nv12Size.ByteCount(Width, Height)))
            stride = rowBytes;
        if (!validSize || stride < rowBytes || stride * (Height + Height / 2L) > frame.Length)
            throw new InvalidDataException($"Unexpected {(IsP010 ? "video" : "NV12")} dimensions: {Width}x{Height}, stride {stride}, {frame.Length} bytes.");

        var (left, top, width, height) = Crop;
        if (left < 0 || top < 0 || width <= 0 || height <= 0 || ((left | top | width | height) & 1) != 0 ||
            left > Width - width || top > Height - height)
            throw new InvalidDataException("Invalid decoder display aperture.");

        int bytes = width * sampleBytes;
        int rows = height + height / 2;
        byte[] packed = Host.GetValueOrDefault().Rent(checked(bytes * rows));
        if (stride == bytes && height == Height)
            frame[..packed.Length].CopyTo(packed);
        else
        {
            // UV follows the coded luma plane, not the visible rectangle.
            for (int y = 0; y < rows; y++)
            {
                int row = y < height ? top + y : Height + top / 2 + (y - height);
                frame.Slice(row * stride + left * sampleBytes, bytes).CopyTo(packed.AsSpan(y * bytes));
            }
        }
        return packed;
    }
}
