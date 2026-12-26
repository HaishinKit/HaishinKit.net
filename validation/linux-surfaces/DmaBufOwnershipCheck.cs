using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

// Use a fresh process for each bridge so the SDK's native binding and device selection stay isolated.
static class DmaBufOwnershipCheck
{
    [DllImport("hkvaapi")] static extern nint test_image(uint uvSize);
    [DllImport("hkvaapi")] static extern int test_references();

    internal static void Run(string path, DmaBufLayout nv12, DmaBufLayout p010)
    {
        nint stub = NativeLibrary.Load(Path.GetFullPath(path));
        nint Resolve(string name, Assembly _, DllImportSearchPath? __) => name == "hkvaapi" ? stub : 0;
        NativeLibrary.SetDllImportResolver(typeof(DmaBufFrame).Assembly, Resolve);
        NativeLibrary.SetDllImportResolver(typeof(DmaBufOwnershipCheck).Assembly, Resolve);
        var adopt = typeof(DmaBufFrame).GetMethod("TryAdopt", BindingFlags.NonPublic | BindingFlags.Static)!;
        var handleType = adopt.GetParameters()[0].ParameterType;

        DmaBufFrame? Take(DmaBufLayout layout, uint uvSize = 0, VideoLayerFormat? format = null,
            (int, int)? size = null, bool invalid = false)
        {
            var image = (SafeHandle)Activator.CreateInstance(handleType, true)!;
            if (!invalid) Marshal.InitHandle(image, test_image(uvSize));
            DmaBufFrame? frame = null;
            try
            {
                frame = (DmaBufFrame?)adopt.Invoke(null, BindingFlags.DoNotWrapExceptions, null,
                    [image, layout, format, size], null);
                return frame;
            }
            finally
            {
                if (image.IsClosed != (frame == null) || test_references() != (frame == null ? 0 : 1))
                    throw new InvalidOperationException("Native image was not transferred or released immediately.");
            }
        }

        if (Take(nv12, invalid: true) != null) throw new InvalidDataException("Accepted an invalid handle.");
        if (!NativeLibrary.TryGetExport(stub, "hk_va_surface_uv_object", out _))
        {
            try { Take(p010); throw new InvalidDataException("Missing UV query error was lost."); }
            catch (EntryPointNotFoundException) { }
            Console.WriteLine("PASS: missing UV query releases the DMA-BUF image before propagating the exception.");
            return;
        }

        foreach (var packed in new[] { nv12, p010 })
        {
            var split = packed with { Size = packed.UVOffset, UVOffset = 0 };
            uint uvSize = packed.Size - packed.UVOffset;
            var other = packed.Format == nv12.Format ? p010.Format : nv12.Format;
            if (Take(packed with { Size = packed.Size - 1 }) != null || Take(split, uvSize - 1) != null ||
                Take(split, uvSize, other) != null || Take(packed, size: (packed.Width, packed.SurfaceHeight)) != null ||
                Take(packed, size: (packed.Width - 2, packed.Height)) != null)
                throw new InvalidDataException("Accepted an incompatible DMA-BUF image.");

            foreach (bool separate in new[] { false, true })
            {
                var layout = separate ? split : packed;
                DmaBufObject? uv = separate ? new(uvSize, 7) : null;
                using var frame = Take(layout, uv?.Size ?? 0, layout.Format, (layout.Width, layout.Height))
                    ?? throw new InvalidDataException("Rejected a valid DMA-BUF image.");
                using var retained = frame.Retain();
                if (test_references() != 2 || frame.Layout != layout || frame.UVObject != uv ||
                    retained.Layout != layout || retained.UVObject != uv)
                    throw new InvalidDataException("Retained image has incorrect metadata or ownership.");
                frame.Dispose();
                frame.Dispose();
                if (test_references() != 1) throw new InvalidOperationException("Released the retained image.");
                retained.Dispose();
                if (test_references() != 0) throw new InvalidOperationException("Leaked a DMA-BUF image.");
            }
        }
        Console.WriteLine("PASS: single and separate NV12/P010 objects, rejected layouts, retain and release.");
    }
}
