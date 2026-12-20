using System.Runtime.InteropServices;

namespace HaishinKit.Codecs.Aom;

internal static unsafe class AomDecoderNative
{
    [DllImport(NativeLibraryNames.Aom, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint hkaom_decoder_create();
    [DllImport(NativeLibraryNames.Aom, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int hkaom_decoder_push(nint state, byte* data, uint length);
    [DllImport(NativeLibraryNames.Aom, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int hkaom_decoder_next_frame(nint state, out int width, out int height, byte** planes, int* strides, out int fullRange, out int matrix);
    [DllImport(NativeLibraryNames.Aom, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void hkaom_decoder_destroy(nint state);
    [DllImport(NativeLibraryNames.Aom, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int hkaom_decoder_next_hlg_frame(nint state, out int width, out int height, byte** planes, int* strides);
}
