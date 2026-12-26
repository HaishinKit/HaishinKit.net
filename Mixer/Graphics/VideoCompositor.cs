using System.Diagnostics;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Video;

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
    volatile GpuVideoDiagnostic? fallback;

    public VideoCompositorMode Mode { get; }
    public VideoCompositorMode ActiveMode => deviceName is null ? VideoCompositorMode.Cpu : VideoCompositorMode.Vulkan;
    /// <summary>Vulkan device for the last packed composition, or the canvas device before the first frame.</summary>
    public string? DeviceName => deviceName;
    /// <summary>Human-readable explanation of the automatic switch to packed CPU composition.</summary>
    public string? FallbackReason => fallback?.Message;
    /// <summary>Why automatic packed Vulkan composition switched to CPU on this instance.
    /// Null for an explicit CPU request or when no fallback has occurred.</summary>
    public GpuVideoDiagnostic? FallbackDiagnostic => fallback;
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
        catch (Exception error) when (OptionalVulkan.InitializationFailure(error))
        {
            if (mode == VideoCompositorMode.Vulkan)
                throw new NotSupportedException("Vulkan composition could not be initialized.", error);
            // Vk.GetApi throws FileNotFoundException when none of the loader names resolve.
            fallback = OptionalVulkan.LoaderFailure(error)
                ? new(GpuVideoStage.Initialization, GpuVideoFailure.LibraryMissing, error.Message, GpuVideoDevices.SelectedId, error)
                : GpuVideoDiagnostic.From(GpuVideoStage.Initialization, error, GpuVideoDevices.SelectedId);
        }
#else
        const string unavailable = "This SDK build does not include Vulkan composition.";
        if (mode == VideoCompositorMode.Vulkan) throw new NotSupportedException(unavailable);
        fallback = new(GpuVideoStage.Initialization, GpuVideoFailure.Unsupported, unavailable, GpuVideoDevices.SelectedId);
#endif
    }

    /// <summary>Compose an owned NV12 or HLG P010 Vulkan buffer for a Vulkan Video encoder. A null result
    /// requests normal packed composition. The caller must dispose a successful result.</summary>
    public GpuVideoFrame? TryComposeVulkanFrame(int width, int height, ReadOnlySpan<VideoLayer> layers) =>
        TryComposeVulkanFrame(width, height, layers, out _);

    internal GpuVideoFrame? TryComposeVulkanFrame(int width, int height, ReadOnlySpan<VideoLayer> layers,
        out GpuVideoDiagnostic? diagnostic)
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
                    diagnostic = frame == null ? DeclinedScene : null;
                    if (frame == null) return null;
                    deviceName = gpu.DecoderDeviceName ?? gpu.DeviceName;
                    Interlocked.Exchange(ref elapsedTicks, Stopwatch.GetElapsedTime(start).Ticks);
                    return frame;
                }
                catch (Exception error) when (OptionalVulkan.Recoverable(error))
                {
                    // Normal composition will validate the scene and apply the caller's fallback policy.
                    diagnostic = GpuVideoDiagnostic.From(GpuVideoStage.Composition, error, GpuVideoDevices.SelectedId);
                    return null;
                }
            }
#endif
            diagnostic = fallback ?? PackedInputRequired;
            return null;
        }
    }

    /// <summary>Compose native layers into NV12 or, for CreateHlg, P010 without reading any input back. A null result requests
    /// normal composition. A successful caller owns the returned frame.</summary>
    public GpuVideoFrame? TryComposeGpu(int width, int height, ReadOnlySpan<GpuVideoLayer> layers) =>
        TryComposeGpu(width, height, layers, out _);

    /// <summary>Tries native composition and reports the reason for a null result on this call.
    /// Dispose a successful result. The diagnostic is independent of packed Vulkan fallback.</summary>
    public GpuVideoFrame? TryComposeGpu(int width, int height, ReadOnlySpan<GpuVideoLayer> layers,
        out GpuVideoDiagnostic? diagnostic)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowed) throw new InvalidOperationException("A compositor surface is still in use.");
            if (Mode != VideoCompositorMode.Auto)
            {
                diagnostic = PackedInputRequired;
                return null;
            }
            var result = ComposeNative(width, height, layers, out diagnostic, this);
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
    GpuVideoDiagnostic? vppFailure;
    static readonly GpuVideoDiagnostic ComputeUnavailable = new(GpuVideoStage.Composition,
        GpuVideoFailure.Unsupported, "The scene requires DMA-BUF compute composition on this device.");

    // A failed context is cached for this canvas. Check before allocating VA upload pools.
    internal GpuVideoDiagnostic? PrepareLinuxComposition(int width, int height, bool requiresCompute)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (borrowed) throw new InvalidOperationException("A compositor surface is still in use.");
            // The HLG output backs off uploads on the first initialization exception.
            var context = GetVpp(width, height, rethrowOnFailure: true);
            if (context == null) return vppFailure ?? DeclinedScene;
            return requiresCompute && !context.SupportsCompute ? ComputeUnavailable : null;
        }
    }

    DmaBufVideoCompositor? GetVpp(int width, int height, bool rethrowOnFailure)
    {
        if (vppSize != (width, height))
        {
            vpp?.Dispose();
            vpp = null;
            vppFailure = null;
            vppSize = (width, height);
            try
            {
                vpp = new DmaBufVideoCompositor(width, height,
                    hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601, allowNativeVulkan);
            }
            catch (Exception error) when (GpuVideoCapabilities.Recoverable(error))
            {
                vppFailure = GpuVideoDiagnostic.From(GpuVideoStage.Composition, error, GpuVideoDevices.SelectedId);
                if (rethrowOnFailure) throw;
            }
        }
        return vpp;
    }
#endif

    // Reuse the common decisions. A permanent fallback must not allocate a diagnostic per frame.
    internal static readonly GpuVideoDiagnostic PackedInputRequired = new(GpuVideoStage.Composition,
        GpuVideoFailure.PackedInputRequired, "The configured compositor requires packed input.");
    private static readonly GpuVideoDiagnostic UnsupportedScene = new(GpuVideoStage.Composition,
        GpuVideoFailure.Unsupported, "The native compositor cannot use these dimensions, layers or devices.");
    private static readonly GpuVideoDiagnostic DeclinedScene = new(GpuVideoStage.Composition,
        GpuVideoFailure.Unsupported, "The native compositor declined the scene.");

    internal static GpuVideoFrame? ComposeNative(int width, int height, ReadOnlySpan<GpuVideoLayer> layers) =>
        ComposeNative(width, height, layers, out _);

    internal static GpuVideoFrame? ComposeNative(int width, int height, ReadOnlySpan<GpuVideoLayer> layers,
        out GpuVideoDiagnostic? diagnostic, VideoCompositor? owner = null) =>
        ComposeNativeCore(NativeVideoRoutes.Current.Storage, width, height, layers, out diagnostic, owner);

    static GpuVideoFrame? ComposeNativeCore(VideoSurfaceStorage? storage, int width, int height,
        ReadOnlySpan<GpuVideoLayer> layers, out GpuVideoDiagnostic? diagnostic, VideoCompositor? owner)
    {
        bool hlg = owner?.hlg == true;
        try
        {
            if (storage == null || !GpuVideoCapabilities.CanCompose(width, height, layers, hlg, storage.Value))
            {
                diagnostic = UnsupportedScene;
                return null;
            }
            GpuVideoFrame? result;
#if WINDOWS
            result = hlg ? DxgiP010Frame.Compose(width, height, layers) : DxgiNv12Frame.Compose(width, height, layers);
#else
            if (storage == VideoSurfaceStorage.IOSurface)
                result = hlg ? AppleVideoFrame.ComposeHlg(width, height, layers) : AppleVideoFrame.Compose(width, height, layers);
            else if (owner == null)
            {
                using var oneShot = new DmaBufVideoCompositor(width, height);
                result = oneShot.TryCompose(layers);
            }
            else if (owner.GetVpp(width, height, rethrowOnFailure: false) is { } context)
                result = context.TryCompose(layers);
            else
            {
                diagnostic = owner.vppFailure ?? DeclinedScene;
                return null;
            }
#endif
            diagnostic = result == null ? DeclinedScene : null;
            return result;
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error))
        {
            // No output was notified. The caller can still use the original layers.
            diagnostic = GpuVideoDiagnostic.From(GpuVideoStage.Composition, error, GpuVideoDevices.SelectedId);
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
                if (disposed) OptionalVulkan.Release(ref gpu);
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
                catch (Exception error) when (OptionalVulkan.LoaderFailure(error) ||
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
                    fallback = GpuVideoDiagnostic.From(GpuVideoStage.Composition, error, GpuVideoDevices.SelectedId);
                    deviceName = null;
                    OptionalVulkan.Release(ref gpu);
                }
            }
            if (gpu == null)
#endif
            {
                if (p010 != null) P010HlgCompositor.Compose(width, height, layers, p010);
                else cpu.Compose(width, height, layers, destination);
                if (fallback != null) Interlocked.Increment(ref GpuVideoCounters.AutomaticCpuFrames);
            }
            Interlocked.Exchange(ref elapsedTicks, Stopwatch.GetElapsedTime(start).Ticks);
            borrowed = borrow;
            return result;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
#if HAISHINKIT_VULKAN
            try { if (!borrowed) OptionalVulkan.Release(ref gpu); }
            finally
#endif
            {
#if !WINDOWS
                Interlocked.Exchange(ref vpp, null)?.Dispose();
#endif
            }
        }
    }
}
