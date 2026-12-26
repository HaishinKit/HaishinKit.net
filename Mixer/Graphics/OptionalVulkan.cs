using System.Diagnostics;

namespace HaishinKit.Mixer.Graphics;

// Only the optional GPU operation belongs inside a fallback filter. In particular,
// consumers of a completed frame and codec submissions must never be retried.
internal static class OptionalVulkan
{
    static Exception Cause(Exception error)
    {
        while (error is TypeInitializationException { InnerException: { } inner }) error = inner;
        return error;
    }

    internal static bool Recoverable(Exception error) =>
        GpuVideoCapabilities.Recoverable(Cause(error)) || LoaderFailure(error);

    // Silk resolves symbols lazily, including on teardown. Other failures must
    // remain visible even when the caller has already chosen the CPU path.
    internal static bool LoaderFailure(Exception error) => Cause(error) is
#if HAISHINKIT_VULKAN
        Silk.NET.Core.Loader.SymbolLoadingException or
#endif
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or FileNotFoundException;

#if HAISHINKIT_VULKAN
    internal static bool InitializationFailure(Exception error) =>
        Cause(error) is InvalidOperationException or NotSupportedException or IOException || LoaderFailure(error);

    internal static void Release(ref VulkanVideoCompositor? owner) =>
        Interlocked.Exchange(ref owner, null)?.ReleaseReference();

    internal static Exception? Dispose(IDisposable? resource)
    {
        try { resource?.Dispose(); }
        catch (Exception error) when (LoaderFailure(error))
        {
            Trace.TraceWarning("Vulkan cleanup failed: {0}", error.Message);
            return error;
        }
        return null;
    }
#endif
}
