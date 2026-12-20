using System.Diagnostics;
using HaishinKit.Mixer.Video;
#if HAISHINKIT_VULKAN
using Silk.NET.Core.Loader;
#endif

namespace HaishinKit.Mixer.Graphics;

/// <summary>Auto prefers Vulkan and falls back to CPU. Explicit modes never switch backends.</summary>
public enum VideoCompositorMode { Auto, Cpu, Vulkan }

/// <summary>Owns one NV12 canvas or HLG output backend. Dispose after the mixer or output stops.</summary>
/// <remarks>Auto retries a failed Vulkan frame on CPU and stays on CPU for the lifetime of the instance.
/// A portable build without Vulkan support still provides both CPU paths.</remarks>
public sealed class VideoCompositor : IVideoCompositor, IDisposable
{
    readonly object gate = new();
    readonly bool hlg;
    readonly Nv12Compositor cpu = new();
    bool disposed, borrowed;
    long elapsedTicks;
#if HAISHINKIT_VULKAN
    VulkanVideoCompositor? gpu;
#endif
    volatile string? deviceName = null;
    volatile string? fallbackReason;

    public VideoCompositorMode Mode { get; }
    public VideoCompositorMode ActiveMode => deviceName is null ? VideoCompositorMode.Cpu : VideoCompositorMode.Vulkan;
    /// <summary>Vulkan device for the last packed composition, or the canvas device before the first frame.</summary>
    public string? DeviceName => deviceName;
    public string? FallbackReason => fallbackReason;
    /// <summary>True when the last packed composition consumed a Vulkan AV1
    /// playback buffer on the decoder's device without a host input copy.</summary>
    public bool UsedVulkanDecoderBuffer
    {
        get
        {
#if HAISHINKIT_VULKAN
            lock (gate) return gpu?.DecoderDeviceName != null;
#else
            return false;
#endif
        }
    }

    /// <summary>Wall time of the last completed composition, including readback and any CPU retry.</summary>
    public TimeSpan LastCompositionTime => TimeSpan.FromTicks(Interlocked.Read(ref elapsedTicks));

    /// <summary>Creates an NV12 compositor for injection into MediaMixer.</summary>
    public VideoCompositor(VideoCompositorMode mode = VideoCompositorMode.Auto) : this(mode, false) { }

    /// <summary>Creates a compositor for use with ComposeHlg and a packed P010 destination.</summary>
    public static VideoCompositor CreateHlg(VideoCompositorMode mode = VideoCompositorMode.Auto) => new(mode, true);

    internal VideoCompositor(VideoCompositorMode mode, bool hlg, bool enableVulkan = true)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Mode = mode;
        this.hlg = hlg;
#if !WINDOWS
        allowNativeVulkan = enableVulkan;
#endif
        if (mode == VideoCompositorMode.Cpu || (!enableVulkan && mode == VideoCompositorMode.Auto)) return;
#if HAISHINKIT_VULKAN
        try
        {
            gpu = hlg ? VulkanVideoCompositor.CreateHlg() : new VulkanVideoCompositor();
            deviceName = gpu.DeviceName;
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or IOException
            or TypeInitializationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or SymbolLoadingException)
        {
            if (mode == VideoCompositorMode.Vulkan)
                throw new NotSupportedException("Vulkan composition could not be initialized.", error);
            fallbackReason = error.Message;
        }
#else
        const string unavailable = "This SDK build does not include Vulkan composition.";
        if (mode == VideoCompositorMode.Vulkan) throw new NotSupportedException(unavailable);
        fallbackReason = unavailable;
#endif
    }

    /// <summary>Compose an owned NV12 or HLG P010 Vulkan buffer for a Vulkan Video encoder. A null result
    /// requests normal packed composition. The caller must dispose a successful result.</summary>
    public GpuVideoFrame? TryComposeVulkanFrame(int width, int height, ReadOnlySpan<VideoLayer> layers)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowed) throw new InvalidOperationException("A compositor surface is still in use.");
#if HAISHINKIT_VULKAN
            if (gpu != null)
            {
                var start = Stopwatch.GetTimestamp();
                try
                {
                    var frame = gpu.ComposeFrame(width, height, layers);
                    if (frame == null) return null;
                    deviceName = gpu.DecoderDeviceName ?? gpu.DeviceName;
                    Interlocked.Exchange(ref elapsedTicks, Stopwatch.GetElapsedTime(start).Ticks);
                    return frame;
                }
                catch (Exception error) when (error is SymbolLoadingException || GpuVideoCapabilities.Recoverable(error))
                {
                    // Normal composition will validate the scene and apply the caller's fallback policy.
                }
            }
#endif
            return null;
        }
    }

    /// <summary>Compose native layers into NV12 or, for CreateHlg, P010 without reading any input back. A null result requests
    /// normal composition. A successful caller owns the returned frame.</summary>
    public GpuVideoFrame? TryComposeGpu(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowed) throw new InvalidOperationException("A compositor surface is still in use.");
            if (Mode != VideoCompositorMode.Auto) return null;
            var result = ComposeNative(width, height, layers, this);
#if !WINDOWS
            usedVulkanDmaBuf = result != null && vpp?.UsedVulkan == true;
#endif
            return result;
        }
    }

#if !WINDOWS
    readonly bool allowNativeVulkan;
    volatile bool usedVulkanDmaBuf;
    /// <summary>True when the latest TryComposeGpu call used Vulkan to compose into a Linux DMA-BUF.</summary>
    public bool UsedVulkanDmaBuf => usedVulkanDmaBuf;
    DmaBufVideoCompositor? vpp;
    (int Width, int Height) vppSize;

    // A failed context is cached for this canvas. Check before allocating VA upload pools.
    internal bool PrepareLinuxComposition(int width, int height, bool requiresCompute)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowed) throw new InvalidOperationException("A compositor surface is still in use.");
            return GetVpp(width, height) is { } context && (!requiresCompute || context.SupportsCompute);
        }
    }

    DmaBufVideoCompositor? GetVpp(int width, int height)
    {
        if (vppSize != (width, height))
        {
            vpp?.Dispose();
            vpp = null;
            vppSize = (width, height);
            vpp = new DmaBufVideoCompositor(width, height,
                hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601, allowNativeVulkan);
        }
        return vpp;
    }
#endif

    internal static GpuVideoFrame? ComposeNative(int width, int height, ReadOnlySpan<GpuVideoLayer> layers,
        VideoCompositor? owner = null)
    {
        bool hlg = owner?.hlg == true;
        try
        {
            if (!GpuVideoCapabilities.CanCompose(width, height, layers, hlg)) return null;
#if WINDOWS
            return hlg ? DxgiP010Frame.Compose(width, height, layers) : DxgiNv12Frame.Compose(width, height, layers);
#else
            if (OperatingSystem.IsMacOS())
                return hlg ? AppleVideoFrame.ComposeHlg(width, height, layers) : AppleVideoFrame.Compose(width, height, layers);
            if (owner == null)
            {
                using var oneShot = new DmaBufVideoCompositor(width, height);
                return oneShot.TryCompose(layers);
            }
            return owner.GetVpp(width, height)?.TryCompose(layers);
#endif
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error))
        {
            // No output was notified. The caller can still use the original layers.
            return null;
        }
    }

    public void Compose(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination)
    {
        if (hlg) throw new InvalidOperationException("Use ComposeHlg for a P010 compositor.");
        ComposeCore(width, height, layers, destination, null);
    }

    public void ComposeHlg(int width, int height, ReadOnlySpan<VideoLayer> layers, byte[] destination)
    {
        if (!hlg) throw new InvalidOperationException("Use CreateHlg to create a P010 compositor.");
        ArgumentNullException.ThrowIfNull(destination);
        ComposeCore(width, height, layers, destination, destination);
    }

    /// <summary>Uses a fenced GPU mapping when available or renders into the supplied CPU fallback.</summary>
    /// <remarks>Consume the frame synchronously. Concurrent renders during a borrow are rejected.
    /// The callback runs outside the compositor lock and its exceptions never trigger a CPU retry.</remarks>
    public void ComposeSurface<T>(int width, int height, ReadOnlySpan<VideoLayer> layers, byte[] fallback,
        T state, Action<T, VideoSurface> consume)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        ArgumentNullException.ThrowIfNull(consume);
        var data = ComposeCore(width, height, layers, fallback, hlg ? fallback : null, borrow: true);
        try
        {
            var storage = ActiveMode == VideoCompositorMode.Vulkan ? VideoSurfaceStorage.VulkanMapped : VideoSurfaceStorage.Cpu;
            consume(state, new VideoSurface(width, height, hlg, data, storage));
        }
        finally
        {
            lock (gate)
            {
                borrowed = false;
#if HAISHINKIT_VULKAN
                if (disposed) ReleaseGpu();
#endif
            }
        }
    }

    internal bool IsHlg => hlg;

    ReadOnlySpan<byte> ComposeCore(int width, int height, ReadOnlySpan<VideoLayer> layers,
        Span<byte> destination, byte[]? p010, bool borrow = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowed) throw new InvalidOperationException("The previous video surface is still in use.");
            long start = Stopwatch.GetTimestamp();
            ReadOnlySpan<byte> result = destination;
#if HAISHINKIT_VULKAN
            if (gpu != null)
            {
                try
                {
                    if (borrow) result = gpu.ComposeMapped(width, height, layers, destination);
                    else if (hlg) gpu.ComposeHlg(width, height, layers, destination);
                    else gpu.Compose(width, height, layers, destination);
                    deviceName = gpu.DecoderDeviceName ?? gpu.DeviceName;
                }
                catch (Exception error) when (error is SymbolLoadingException ||
                    (Mode == VideoCompositorMode.Auto &&
                     error is InvalidOperationException or NotSupportedException or ArgumentException or OverflowException))
                {
                    // Silk.NET also resolves functions lazily on the first dispatch.
                    if (Mode == VideoCompositorMode.Vulkan)
                        throw new NotSupportedException("A required Vulkan composition function is missing.", error);
                    // Invalid caller buffers must not disable a working GPU. Check these only on failure.
                    if (destination.Length != checked(Nv12Size.ByteCount(width, height) * (hlg ? 2 : 1))) throw;
                    foreach (ref readonly var layer in layers)
                        Nv12Compositor.ValidateLayer(layer, destination, hlg);
                    ReleaseGpu();
                    fallbackReason = error.Message;
                    deviceName = null;
                }
            }
            if (gpu == null)
#endif
            {
                if (p010 != null) P010HlgCompositor.Compose(width, height, layers, p010);
                else cpu.Compose(width, height, layers, destination);
            }
            Interlocked.Exchange(ref elapsedTicks, Stopwatch.GetElapsedTime(start).Ticks);
            borrowed = borrow;
            return result;
        }
    }

#if HAISHINKIT_VULKAN
    void ReleaseGpu()
    {
        var current = gpu;
        gpu = null;
        ReleaseGpu(current);
    }

    internal static void ReleaseGpu(VulkanVideoCompositor? current)
    {
        try { current?.ReleaseReference(); }
        catch (SymbolLoadingException error)
        {
            // An incomplete loader can also lack teardown functions.
            Trace.TraceWarning("Vulkan cleanup failed: {0}", error.Message);
        }
    }
#endif

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
#if !WINDOWS
            vpp?.Dispose();
            vpp = null;
#endif
#if HAISHINKIT_VULKAN
            if (!borrowed) ReleaseGpu();
#endif
        }
    }
}
