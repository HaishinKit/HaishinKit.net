using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Codecs.OpenH264;

/// <summary>Decodes one Annex B access unit at a time using the system OpenH264 library.</summary>
internal sealed unsafe class OpenH264Decoder(HaishinKit.Playback.DecodedMediaPlayback? receiver = null) : IDisposable
{
    private const string Library = "hkopenh264";
    private const int MaximumDimension = 4096;
    private DecoderHandle? decoder;
    private AvcParameterSets avc;
    private bool drained, disposed;

    // Use the same P/Invoke resolver as playback, including application-provided libraries.
    internal static bool IsAvailable()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            using var probe = Create();
            return true;
        }
        catch (Exception error) when (AutomaticVideoDecoder.Unavailable(error)) { return false; }
    }

    public (ScreenFrame Frame, TimeSpan Position)? Decode(ReadOnlySpan<byte> data, TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (drained) throw new InvalidOperationException("Reset the drained decoder before providing input.");
        var unit = avc.Observe(data, scanToEnd: true);
        if (decoder is null)
        {
            if (!unit.HasIdr || !avc.HasBothFor(unit)) return null;
            data = avc.Restore(data, unit);
        }

        var active = decoder ??= Create();
        NativeFrame frame;
        int result;
        fixed (byte* input = data)
            result = DecodeNative(active, input, data.Length, unchecked((ulong)position.Ticks), out frame);
        return CopyFrame(active, result, frame);
    }

    internal void Drain(Action<ScreenFrame, TimeSpan> output)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (drained) return;
        // End input before native calls or callbacks, even while waiting for an IDR.
        drained = true;
        if (decoder is not { } active)
            return;
        bool first = true;
        // A synchronous output callback can reset or dispose this decoder.
        while (!active.IsClosed)
        {
            int result = DrainNative(active, first ? 1 : 0, out NativeFrame frame);
            if (CopyFrame(active, result, frame) is not { } decoded)
                return;
            first = false;
            output(decoded.Frame, decoded.Position);
        }
    }

    private (ScreenFrame Frame, TimeSpan Position)? CopyFrame(DecoderHandle active, int result, NativeFrame frame)
    {
        if (result == 0)
            return null;

        int width = frame.Width, height = frame.Height;
        if (result < 0 || width is <= 0 or > MaximumDimension || height is <= 0 or > MaximumDimension ||
            ((width | height) & 1) != 0 || frame.YStride < width || frame.UvStride < width / 2)
            throw new InvalidDataException("Unsupported H.264 decoded frame layout.");

        int length = Nv12Size.ByteCount(width, height);
        byte[] pixels = receiver?.RentPicture(length) ?? new byte[length];
        for (int row = 0; row < height; row++)
            new ReadOnlySpan<byte>(frame.Y + (nint)row * frame.YStride, width).CopyTo(pixels.AsSpan(row * width));

        int ySize = width * height;
        for (int row = 0; row < height / 2; row++)
        {
            var u = new ReadOnlySpan<byte>(frame.U + (nint)row * frame.UvStride, width / 2);
            var v = new ReadOnlySpan<byte>(frame.V + (nint)row * frame.UvStride, width / 2);
            Span<byte> uv = pixels.AsSpan(ySize + row * width, width);
            for (int col = 0; col < u.Length; col++)
            {
                uv[col * 2] = u[col];
                uv[col * 2 + 1] = v[col];
            }
        }

        GC.KeepAlive(active);
        return (new ScreenFrame(pixels, width, height), TimeSpan.FromTicks(unchecked((long)frame.Timestamp)));
    }

    private static DecoderHandle Create()
    {
        DecoderHandle handle = CreateNative();
        if (!handle.IsInvalid)
            return handle;
        handle.Dispose();
        throw new InvalidOperationException("Unable to initialize OpenH264.");
    }

    internal void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ReleaseDecoder();
        drained = false;
    }

    private void ReleaseDecoder()
    {
        var active = decoder;
        decoder = null;
        active?.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        avc = default;
        ReleaseDecoder();
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeFrame
    {
        internal readonly byte* Y;
        internal readonly byte* U;
        internal readonly byte* V;
        internal readonly int Width;
        internal readonly int Height;
        internal readonly int YStride;
        internal readonly int UvStride;
        internal readonly ulong Timestamp;
    }

    private sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private DecoderHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            DestroyNative(handle);
            return true;
        }
    }

    [DllImport(Library, EntryPoint = "hk_openh264_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern DecoderHandle CreateNative();

    [DllImport(Library, EntryPoint = "hk_openh264_decode", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DecodeNative(DecoderHandle handle, byte* data, int length, ulong position, out NativeFrame frame);

    [DllImport(Library, EntryPoint = "hk_openh264_drain", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DrainNative(DecoderHandle handle, int first, out NativeFrame frame);

    [DllImport(Library, EntryPoint = "hk_openh264_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void DestroyNative(nint handle);
}
