using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using System.Text;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

// Unpacks exact NV12 or P010 bytes from an R32 texture into D3D11 plane views.
internal sealed unsafe class DxgiNv12Unpacker : IDisposable
{
    private static readonly Guid Device3 = new("a05c8c37-d2c6-4732-b3a0-9ce0b0dc9ae6");
    private readonly ComObject device3;
    private readonly ComObject luma;
    private readonly ComObject chroma;
    private readonly bool p010;

    private const string Shader = """
        Texture2D<uint> Packed : register(t0);
        RWTexture2D<uint> Luma : register(u0);
        RWTexture2D<uint2> Chroma : register(u1);

        uint ReadSample(uint x, uint y)
        {
            #ifdef P010
            uint packed = Packed.Load(int3(x >> 1, y, 0));
            return (packed >> (16 * (x & 1))) & 65535;
            #else
            uint packed = Packed.Load(int3(x >> 2, y, 0));
            return (packed >> (8 * (x & 3))) & 255;
            #endif
        }

        [numthreads(16, 16, 1)]
        void CopyLuma(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            Luma.GetDimensions(width, height);
            if (id.x < width && id.y < height)
                Luma[id.xy] = ReadSample(id.x, id.y);
        }

        [numthreads(16, 16, 1)]
        void CopyChroma(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            Chroma.GetDimensions(width, height);
            if (id.x < width && id.y < height)
                Chroma[id.xy] = uint2(ReadSample(id.x * 2, id.y + height * 2),
                                      ReadSample(id.x * 2 + 1, id.y + height * 2));
        }
        """;

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte* source, nuint size, string name, nint defines, nint include,
        string entry, string target, uint flags, uint effectsFlags, out nint code, out nint errors);

    [StructLayout(LayoutKind.Sequential)]
    private struct PlaneView
    {
        public uint Format, Dimension, Mip, Plane, Unused1, Unused2;
    }

    public DxgiNv12Unpacker(nint device, bool p010 = false)
    {
        this.p010 = p010;
        string source = p010 ? "#define P010 1\n" + Shader : Shader;
        device3 = Query(device, Device3);
        try
        {
            luma = CreateShader(device, "CopyLuma", source);
            chroma = CreateShader(device, "CopyChroma", source);
        }
        catch
        {
            luma?.Dispose();
            device3.Dispose();
            throw;
        }
    }

    internal static ComObject CreateShader(nint device, string entry, string shaderSource = Shader)
    {
        byte[] source = Encoding.UTF8.GetBytes(shaderSource);
        fixed (byte* data = source)
        {
            int status = D3DCompile(data, (nuint)source.Length, "NV12 DXGI compute", 0, 0, entry, "cs_5_0",
                0x8000, 0, out nint blob, out nint errors);
            using var compiled = new ComObject(blob);
            using var diagnostics = new ComObject(errors);
            if (status < 0 && errors != 0)
            {
                nint text = ((delegate* unmanaged[Stdcall]<nint, nint>)Slot(errors, 3))(errors);
                throw new InvalidOperationException(Marshal.PtrToStringAnsi(text));
            }
            DxgiVideoDevice.CheckResourceCreation(status);
            nint shaderBytes = ((delegate* unmanaged[Stdcall]<nint, nint>)Slot(blob, 3))(blob);
            nuint shaderSize = ((delegate* unmanaged[Stdcall]<nint, nuint>)Slot(blob, 4))(blob);
            nint shader;
            DxgiVideoDevice.CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)Slot(device, 18))(
                device, shaderBytes, shaderSize, 0, &shader));
            return new ComObject(shader);
        }
    }

    internal ComObject CreateInputPlane(nint input, uint plane, uint format)
    {
        // D3D11_SHADER_RESOURCE_VIEW_DESC1 with D3D11_SRV_DIMENSION_TEXTURE2D.
        uint* description = stackalloc uint[7] { format, 4, 0, 1, plane, 0, 0 };
        nint d = device3.Pointer, view;
        DxgiVideoDevice.CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, nint, uint*, nint*, int>)Slot(d, 57))(
            d, input, description, &view));
        return new ComObject(view);
    }

    internal ComObject CreatePlane(nint output, uint plane, uint format)
    {
        var description = new PlaneView { Format = format, Dimension = 4, Plane = plane };
        nint view;
        nint d = device3.Pointer;
        DxgiVideoDevice.CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, nint, PlaneView*, nint*, int>)Slot(d, 58))(
            d, output, &description, &view));
        return new ComObject(view);
    }

    public void Record(nint device, nint context, nint packed, nint output, int width, int height)
    {
        nint resource;
        DxgiVideoDevice.CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)Slot(device, 7))(
            device, packed, 0, &resource));
        using var input = new ComObject(resource);
        using ComObject y = CreatePlane(output, 0, p010 ? 57u : 62u); // R16_UINT or R8_UINT
        using ComObject uv = CreatePlane(output, 1, p010 ? 36u : 50u); // R16G16_UINT or R8G8_UINT
        var setInputs = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(context, 67);
        var setOutputs = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(context, 68);
        var setShader = (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Slot(context, 69);
        var dispatch = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Slot(context, 41);
        nint empty = 0;
        setInputs(context, 0, 1, &resource);
        nint target = y.Pointer;
        setOutputs(context, 0, 1, &target, null);
        setShader(context, luma.Pointer, 0, 0);
        dispatch(context, (uint)(width + 15) / 16, (uint)(height + 15) / 16, 1);
        setOutputs(context, 0, 1, &empty, null);
        target = uv.Pointer;
        setOutputs(context, 1, 1, &target, null);
        setShader(context, chroma.Pointer, 0, 0);
        dispatch(context, (uint)(width / 2 + 15) / 16, (uint)(height / 2 + 15) / 16, 1);
        setOutputs(context, 1, 1, &empty, null);
        setInputs(context, 0, 1, &empty);
        setShader(context, 0, 0, 0);
    }

    public void Dispose()
    {
        chroma.Dispose();
        luma.Dispose();
        device3.Dispose();
    }
}
