using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using HaishinKit.Mixer.Screens;

namespace RtmpMonitor;

internal sealed class FramePresenter : IDisposable
{
    WriteableBitmap? bitmap;
    byte[] pixels = [];
    public bool HasSignal => pixels.Where((_, n) => n % 4 == 0).Any(p => p > 150);
    public void Dispose()
    {
        bitmap?.Dispose();
        bitmap = null;
        pixels = [];
    }

    public WriteableBitmap Render(ScreenFrame frame)
    {
        int w = frame.Width, h = frame.Height;
        if (bitmap?.PixelSize != new PixelSize(w,h))
        {
            bitmap?.Dispose();
            bitmap = new WriteableBitmap(new(w,h),new(96,96),PixelFormat.Bgra8888,AlphaFormat.Opaque);
            pixels = new byte[w*h*4];
        }
        ConvertNv12(frame.Pixels.Span,w,h,pixels);
        using (var fb = bitmap.Lock())
            for (int y=0; y<h; y++) Marshal.Copy(pixels,y*w*4,fb.Address+y*fb.RowBytes,w*4);
        return bitmap;
    }

    static void ConvertNv12(ReadOnlySpan<byte> src,int w,int h,Span<byte> dst)
    {
        static byte Clip(int x) => (byte)Math.Clamp((x+128)>>8,0,255);
        for (int y=0,i=0;y<h;y++)
            for (int x=0;x<w;x++,i++)
            {
                int offset = w*h+(y/2)*w+(x&~1);
                int u = src[offset]-128, v = src[offset+1]-128, l = 298*(src[i]-16);
                dst[i*4] = Clip(l+516*u);
                dst[i*4+1] = Clip(l-100*u-208*v);
                dst[i*4+2] = Clip(l+409*v);
                dst[i*4+3] = 255;
            }
    }
}
