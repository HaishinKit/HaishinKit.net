using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;

// Single-threaded, single-slot FFI fixture. Keep the borrowed handle alive until
// the consumer has finished. The package itself has no dependency on Dart.
internal static class Probe
{
    static DxgiVideoDevice? device;
    static DxgiBgraPreview? preview;

    [UnmanagedCallersOnly(EntryPoint = "preview_render")]
    static nint Render(int mode)
    {
        try
        {
            device ??= new DxgiVideoDevice { PreferShaderResourceTextures = true };
            preview ??= new DxgiBgraPreview();
            const int w = 640, h = 360, size = w * h;
            // Synthetic input only. A real producer supplies a retained decoder or mixer image.
            if (mode == 0)
            {
                var bytes = new byte[size * 3 / 2];
                bytes.AsSpan(0, size).Fill(81);
                for (int i = size; i < bytes.Length; i += 2) { bytes[i] = 90; bytes[i+1] = 240; }
                using var red = device.UploadNv12(w, h, bytes);
                return preview.Render(red);
            }
            var hdr = new byte[size * 3];
            var words = MemoryMarshal.Cast<byte, ushort>(hdr.AsSpan());
            words[..size].Fill((ushort)((mode == 1 ? 64 : 940) << 6));
            words[size..].Fill(512 << 6);
            using var gray = device.UploadP010(w, h, hdr);
            return preview.Render(gray);
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 0; }
    }

    [UnmanagedCallersOnly(EntryPoint = "preview_close")]
    static void Close()
    {
        preview?.Dispose();
        preview = null;
        device?.Dispose();
        device = null;
    }
}
