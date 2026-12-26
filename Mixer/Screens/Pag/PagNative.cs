using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Screens.Pag;

internal sealed class PagHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public PagHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle()
    {
        PagNative.Instance.Release(handle);
        return true;
    }
}

// Bind one libpag for both APIs. Handles and the process-wide cache belong to that library.
internal sealed class PagNative
{
    private static readonly object Gate = new();
    private static PagNative? instance;
    private readonly nint library;
    private readonly string prefix;
    private string? cacheDirectory;

    internal static PagNative Instance
    {
        get { lock (Gate) return instance ??= new PagNative(); }
    }

    private PagNative()
    {
        var assembly = typeof(PagNative).Assembly;
        // Windows SDK distributions use libpag.dll, Studio ships pag.dll.
        if (!OperatingSystem.IsWindows() || !NativeLibrary.TryLoad("pag.dll", assembly, null, out library))
            library = NativeLibrary.Load(OperatingSystem.IsWindows() ? "libpag.dll" : "pag", assembly, null);
        try
        {
            prefix = OperatingSystem.IsMacOS() && NativeLibrary.TryGetExport(library, "hks_pag_file_load", out _)
                ? "hks_" : "";
            Release = Bind<ReleaseHandle>("pag_release");
            Load = Bind<LoadFile>("pag_file_load");
            Create = Bind<CreateDecoder>("pag_decoder_create");
            Width = Bind<GetInt>("pag_decoder_get_width");
            Height = Bind<GetInt>("pag_decoder_get_height");
            FrameCount = Bind<GetInt>("pag_decoder_get_num_frames");
            FrameRate = Bind<GetFloat>("pag_decoder_get_frame_rate");
            Read = Bind<ReadFrame>("pag_decoder_read_frame");
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, prefix + name));

    // Full-resolution playback only requires the original decoder entry points.
    internal (int Width, int Height, float Rate) Composition(PagHandle file) =>
        (Bind<GetInt>("pag_composition_get_width")(file),
         Bind<GetInt>("pag_composition_get_height")(file),
         Bind<GetFloat>("pag_layer_get_frame_rate")(file));

    internal void ConfigureCache(string directory)
    {
        string path = Path.GetFullPath(directory);
        lock (Gate)
        {
            if (cacheDirectory == path) return;
            Directory.CreateDirectory(path);
            Bind<SetCacheDirectory>("pag_disk_cache_set_cache_dir")(path);
            cacheDirectory = path;
        }
    }

    internal readonly ReleaseHandle Release;
    internal readonly LoadFile Load;
    internal readonly CreateDecoder Create;
    internal readonly GetInt Width, Height, FrameCount;
    internal readonly GetFloat FrameRate;
    internal readonly ReadFrame Read;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ReleaseHandle(nint handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate PagHandle LoadFile(byte[] data, nuint size, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate PagHandle CreateDecoder(PagHandle file, float rate, float scale);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int GetInt(PagHandle handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate float GetFloat(PagHandle handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal delegate bool ReadFrame(PagHandle decoder, int index, [Out] byte[] pixels, nuint stride, int color, int alpha);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetCacheDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path);
}
