using System.Reflection;
using System.Runtime.InteropServices;

namespace HaishinKit;

// Borrowed only for the synchronous inspection. Never expose or cache the native handle.
internal readonly ref struct NativeBridgeProbe
{
    private readonly nint library;

    private NativeBridgeProbe(nint library) => this.library = library;

    internal bool IsLoaded => library != 0;

    internal bool HasExports(params ReadOnlySpan<string> symbols)
    {
        if (!IsLoaded) return false;
        foreach (string symbol in symbols)
            if (!NativeLibrary.TryGetExport(library, symbol, out _)) return false;
        return true;
    }

    // Use the importing assembly, including when the provider lives in an optional package.
    // The caller decides how to report a missing library, missing exports or a failed native call.
    internal static T Inspect<T>(string name, Assembly assembly, Func<NativeBridgeProbe, T> inspect,
        DllImportSearchPath? searchPath = null, string? legacyName = null)
    {
        nint handle = LoadOrZero(name, assembly, searchPath, legacyName);
        try { return inspect(new(handle)); }
        finally { if (handle != 0) NativeLibrary.Free(handle); }
    }

    // The caller owns the reference and must free it or transfer it to the P/Invoke runtime.
    // Try a legacy name only when the preferred library could not be loaded.
    internal static nint LoadOrZero(string name, Assembly assembly, DllImportSearchPath? searchPath, string? legacyName)
    {
        if (NativeLibrary.TryLoad(name, assembly, searchPath, out nint handle)) return handle;
        return legacyName != null && NativeLibrary.TryLoad(legacyName, assembly, searchPath, out handle) ? handle : 0;
    }
}
