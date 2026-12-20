using System.Runtime.InteropServices;

namespace HaishinKit.Codecs.Vpx;

internal static unsafe class VpxDecoderNative
{
    [DllImport(NativeLibraryNames.Vpx, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint hkvpx_decoder_create(int vp8);
    [DllImport(NativeLibraryNames.Vpx, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int hkvpx_decoder_push(nint state, byte* data, uint length);
    [DllImport(NativeLibraryNames.Vpx, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int hkvpx_decoder_next(nint state, out int width, out int height, byte** planes, int* strides);
    [DllImport(NativeLibraryNames.Vpx, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void hkvpx_decoder_destroy(nint state);
    [DllImport(NativeLibraryNames.Vpx, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int hkvpx_decoder_next_frame(nint state, out int width, out int height, byte** planes, int* strides, out int fullRange, out int matrix);
}
