using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Reusable SDR BGRA8 texture for a same-adapter D3D11 consumer.</summary>
/// <remarks>Use one presenter per in-flight slot. Do not render again or dispose until
/// the consumer has finished reading. The shared handle is borrowed, never CloseHandle it.
/// Render and dispose on a single consumer thread, outside the mixer callback.</remarks>
public sealed class DxgiBgraPreview : IDisposable
{
    private DxgiVideoDevice? owner;
    private ComObject? texture, view;
    private nint handle;
    private bool disposed;

    /// <summary>Returns a legacy IDXGIResource shared handle for OpenSharedResource.
    /// Recreates the target on device or size changes. The source remains caller-owned.</summary>
    public nint Render(DxgiVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(disposed, this);
        ObjectDisposedException.ThrowIf(frame.Pointer == 0, frame);
        if (owner != frame.Owner || Width != frame.Width || Height != frame.Height)
        {
            var next = frame.Owner.CreateBgraTarget(frame.Width, frame.Height);
            view?.Dispose();
            texture?.Dispose();
            (texture, view, handle) = next;
            (owner, Width, Height) = (frame.Owner, frame.Width, frame.Height);
        }
        UsedGpuCopy = owner.DrawBgra(frame, view!.Pointer);
        return handle;
    }

    public int Width { get; private set; }
    public int Height { get; private set; }
    public ulong AdapterLuid => owner?.AdapterLuid ?? 0;
    /// <summary>True when the source needed a GPU-local copy before shader sampling.</summary>
    public bool UsedGpuCopy { get; private set; }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        view?.Dispose();
        texture?.Dispose();
        owner = null;
    }
}

public sealed unsafe partial class DxgiVideoDevice
{
    /// <summary>Request shader-readable textures for preview. Defaults to the encoder's normal bindings.</summary>
    public bool PreferShaderResourceTextures { get; init; }

    private ComObject AllocateVideoTexture(TextureDescription desc)
    {
        if (PreferShaderResourceTextures)
        {
            var readable = desc;
            // D3D11_BIND_VIDEO_ENCODER resources cannot be bound as shader inputs.
            readable.BindFlags = (desc.BindFlags & ~VideoEncoderBind) | ShaderResourceBind;
            try { return AllocateTexture(readable); }
            catch (ArgumentException) { } // Fall back to a local GPU copy for unsupported views.
        }
        return AllocateTexture(desc);
    }

    internal (ComObject, ComObject, nint) CreateBgraTarget(int width, int height)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var desc = Description(width, height);
            desc.Format = 87; // DXGI_FORMAT_B8G8R8A8_UNORM
            desc.BindFlags = ShaderResourceBind | UnorderedAccessBind | 0x20; // RENDER_TARGET
            desc.MiscFlags = 2; // D3D11_RESOURCE_MISC_SHARED, not a keyed NT handle
            var output = AllocateTexture(desc);
            try
            {
                using var resource = Query(output.Pointer, new Guid("035f3ab4-482e-4e50-b41f-8a7f8bd8960b"));
                nint handle, uav;
                Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(resource.Pointer, 8))(resource.Pointer, &handle));
                CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)Slot(device.Pointer, 8))(
                    device.Pointer, output.Pointer, 0, &uav));
                return (output, new ComObject(uav), handle);
            }
            catch { output.Dispose(); throw; }
        }
    }

    internal bool DrawBgra(DxgiVideoFrame frame, nint output)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            unpacker ??= new DxgiNv12Unpacker(device.Pointer);
            blend ??= new DxgiBlend(device.Pointer);
            return blend.DrawBgra(this, unpacker, frame, output);
        }
    }

    private sealed partial class DxgiBlend
    {
        private ComObject? bgra, bgraHlg, completed;

        private const string BgraShader = """
            RWTexture2D<unorm float4> Display : register(u1);
            [numthreads(16, 16, 1)]
            void DisplayFrame(uint3 id : SV_DispatchThreadID)
            {
                uint2 size;
                Display.GetDimensions(size.x, size.y);
                if (any(id.xy >= size)) return;
                uint2 p = id.xy;
                uint2 c = Chroma.Load(int3(p / 2, 0));
            #ifdef HLG
                float3 rgb = ToSdr(p, (float2(c >> 6) - 512.0) / 896.0);
            #else
                float y = (float(Luma.Load(int3(p, 0))) - 16.0) / 219.0;
                float2 uv = (float2(c) - 128.0) / 224.0;
                float3 rgb = y + float3(1.402 * uv.y, -0.344136 * uv.x - 0.714136 * uv.y, 1.772 * uv.x);
            #endif
                Display[p] = float4(saturate(rgb), 1.0);
            }
            """;

        public bool DrawBgra(DxgiVideoDevice owner, DxgiNv12Unpacker unpack, DxgiVideoFrame frame, nint output)
        {
            bool hdr = frame is DxgiP010Frame;
            nint dev = owner.device.Pointer, ctx = owner.context.Pointer;
            if (hdr)
            {
                PreparePreview(owner);
                bgraHlg ??= DxgiNv12Unpacker.CreateShader(dev, "DisplayFrame", PreviewShader + "\n#define HLG\n" + BgraShader);
            }
            else bgra ??= DxgiNv12Unpacker.CreateShader(dev, "DisplayFrame", Common + "\n" + BgraShader);
            if (completed == null)
            {
                uint* desc = stackalloc uint[2] { 0, 0 }; // D3D11_QUERY_EVENT
                nint query;
                CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Slot(dev, 24))(dev, desc, &query));
                completed = new ComObject(query);
            }
            bool copy = (Describe(frame.Pointer).BindFlags & ShaderResourceBind) == 0;
            var staging = hdr ? p010 : nv12;
            using var y = copy ? null : unpack.CreateInputPlane(frame.Pointer, 0, hdr ? 57u : 62u);
            using var uv = copy ? null : unpack.CreateInputPlane(frame.Pointer, 1, hdr ? 36u : 50u);
            if (copy)
            {
                staging.Ensure(owner, unpack, frame.Width, frame.Height, frame.TextureFormat);
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, nint, void>)Slot(ctx, 46))(
                    ctx, staging.Texture!.Pointer, 0, 0, 0, 0, frame.Pointer, 0, 0);
                Interlocked.Increment(ref GpuVideoCounters.GpuCopies);
            }
            nint* inputs = stackalloc nint[2] { (y ?? staging.Y!).Pointer, (uv ?? staging.UV!).Pointer };
            nint* empty = stackalloc nint[2] { 0, 0 };
            nint table = hdr ? curves!.Pointer : 0;
            var setInputs = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(ctx, 67);
            var setOutputs = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(ctx, 68);
            var setShader = (delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Slot(ctx, 69);
            var setConstants = (delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(ctx, 71);
            setInputs(ctx, 0, 2, inputs);
            setOutputs(ctx, 1, 1, &output, null);
            setConstants(ctx, 1, 1, &table);
            setShader(ctx, (hdr ? bgraHlg : bgra)!.Pointer, 0, 0);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Slot(ctx, 41))(
                ctx, (uint)(frame.Width + 15) / 16, (uint)(frame.Height + 15) / 16, 1);
            setInputs(ctx, 0, 2, empty);
            setOutputs(ctx, 1, 1, empty, null);
            setConstants(ctx, 1, 1, empty);
            setShader(ctx, 0, 0, 0);

            // A legacy shared handle carries no fence. Only expose completed writes.
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(ctx, 28))(ctx, completed.Pointer);
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(ctx, 111))(ctx);
            long deadline = Environment.TickCount64 + 250;
            var spin = new SpinWait();
            while (true)
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, uint, int>)Slot(ctx, 29))(
                    ctx, completed.Pointer, 0, 0, 1);
                Check(hr);
                if (hr == 0) return copy;
                if (Environment.TickCount64 >= deadline) throw new TimeoutException("GPU preview did not complete.");
                spin.SpinOnce(sleep1Threshold: -1);
            }
        }
    }
}
