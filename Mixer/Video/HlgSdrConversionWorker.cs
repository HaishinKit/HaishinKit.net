using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Graphics;
#if HAISHINKIT_VULKAN
using Silk.NET.Core.Loader;
#endif

namespace HaishinKit.Mixer.Video;

/// <summary>Nonblocking HLG-to-SDR preview conversion with one active and one replaceable pending frame.</summary>
/// <remarks>Input frame memory must remain immutable while retained by the worker. Reset discards results
/// from older generations without waiting for conversion. DisposeAsync cancels and joins active work.</remarks>
public sealed class HlgSdrConversionWorker : IAsyncDisposable
{
    readonly object gate = new();
    readonly CancellationTokenSource stop = new();
    ScreenFrame? requested, pending, converted;
    IDisposable? completedLease, borrowedLease;
    bool requestBorrowed;
    Task? worker, disposal;
    int generation, workerGeneration;
    bool disposed;
    Exception? lastError;

    readonly bool preferGpu;
    volatile string? nativeFallbackReason;
#if HAISHINKIT_VULKAN
    VulkanVideoCompositor? gpu;
#if !WINDOWS
    VulkanVideoCompositor? dma;
    (int Width, int Height) dmaSize;
#endif
#endif
    volatile string? gpuFallbackReason;
    volatile bool usingGpu = false;

    /// <summary>Prefer native surfaces for borrowed previews and Vulkan for packed input.
    /// Unavailable backends fall back to software conversion.</summary>
    public HlgSdrConversionWorker() : this(preferGpu: true) { }

    public HlgSdrConversionWorker(bool preferGpu) : this(preferGpu, allowVulkan: true) { }

    /// <summary>Allow native Metal or D3D11 previews without loading an external Vulkan driver.</summary>
    public HlgSdrConversionWorker(bool preferGpu, bool allowVulkan)
    {
        this.preferGpu = preferGpu;
#if HAISHINKIT_VULKAN
        if (preferGpu && !allowVulkan) gpuFallbackReason = "Vulkan preview disabled.";
#else
        if (preferGpu) gpuFallbackReason = "This SDK build does not include Vulkan.";
#endif
    }

    /// <summary>True after a GPU conversion, including native surface previews.</summary>
    public bool IsUsingGpu => usingGpu;
    /// <summary>Failure of native input conversion before the packed Vulkan or CPU retry.</summary>
    public string? NativeFallbackReason => nativeFallbackReason;

    public string? GpuFallbackReason => usingGpu ? null : gpuFallbackReason;

    public int Generation => Volatile.Read(ref generation);
    public Exception? LastError { get { lock (gate) return lastError; } }

    /// <summary>Queues the newest frame and returns the latest completed frame, or null.
    /// Disposed workers and requests from older generations return null.</summary>
    public ScreenFrame? Request(ScreenFrame frame, int inputGeneration) => RequestCore(frame, inputGeneration, false);

    /// <summary>Single-consumer preview. The result is borrowed until the next request, reset
    /// or disposal. Use GpuPlaybackDecoderFactory.Retain on its layer for longer GPU use.
    /// Accessing Pixels.Span requests a host copy. Serialize calls with use of the result.</summary>
    public ScreenFrame? RequestBorrowed(ScreenFrame frame, int inputGeneration) => RequestCore(frame, inputGeneration, true);

    ScreenFrame? RequestCore(ScreenFrame frame, int inputGeneration, bool borrow)
    {
        lock (gate)
        {
            if (disposed || inputGeneration != generation) return null;
            HlgSdrConverter.Validate(frame);
            if (borrowedLease != completedLease) borrowedLease?.Dispose();
            borrowedLease = null;
            if (!ReferenceEquals(requested, frame) || requestBorrowed != borrow)
            {
                requestBorrowed = borrow;
                requested = pending = frame;
                worker ??= Task.Run(ConvertPending);
            }
            if (!borrow && completedLease != null) return null;
            borrowedLease = completedLease;
            return converted;
        }
    }

    void Clear()
    {
        requested = pending = converted = null;
        if (borrowedLease != completedLease) borrowedLease?.Dispose();
        completedLease?.Dispose();
        completedLease = borrowedLease = null;
    }

    public void Reset()
    {
        lock (gate)
        {
            if (disposed) return;
            generation++;
            Clear();
            lastError = null;
#if HAISHINKIT_VULKAN
            // A stopped receiver may never deliver another frame. Active workers
            // observe the generation change after the current dispatch finishes.
            if (worker == null && gpu?.PreviewSource != null)
                worker = Task.Run(ConvertPending);
#endif
        }
    }

    void ConvertPending()
    {
        while (true)
        {
            ScreenFrame? frame;
            int inputGeneration;
            bool borrow, reset;
            lock (gate)
            {
                reset = workerGeneration != generation;
                if (disposed || pending is null && !reset) { worker = null; return; }
                frame = pending;
                borrow = requestBorrowed;
                pending = null;
                workerGeneration = inputGeneration = generation;
            }
#if HAISHINKIT_VULKAN
            // Drop the worker's reference outside the lock. Retained pictures
            // keep the old decoder device alive until their consumers finish.
            if (reset && gpu?.PreviewSource != null)
            {
                VideoCompositor.ReleaseGpu(gpu);
                gpu = null;
            }
#endif
            if (frame == null) continue;
            try
            {
                var result = ConvertFrame(frame, stop.Token, borrow, out var lease);
                lock (gate)
                {
                    if (disposed || inputGeneration != generation) lease?.Dispose();
                    else
                    {
                        if (completedLease != borrowedLease) completedLease?.Dispose();
                        completedLease = lease;
                        converted = result;
                        lastError = null;
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                lock (gate)
                    if (!disposed && inputGeneration == generation) lastError = error;
            }
        }
    }

    static ScreenFrame Borrow(GpuVideoFrame result, ScreenFrame input, out IDisposable? lease)
    {
        using (result)
        {
            lease = GpuPlaybackDecoderFactory.BorrowFrame(result,
                input.Alpha.IsEmpty ? default : input.Alpha.ToArray(), out var frame);
            return frame;
        }
    }

    GpuVideoFrame? ConvertNative(GpuVideoFrame input)
    {
#if WINDOWS
        if (input is DxgiP010Frame texture) return texture.Owner.CreatePreview(texture);
#else
        if (input is AppleVideoFrame surface) return surface.CreatePreview();
#if HAISHINKIT_VULKAN
        if (gpuFallbackReason == null && input is DmaBufFrame dmaBuf)
        {
            if (dmaSize != (input.Width, input.Height))
            {
                VideoCompositor.ReleaseGpu(dma);
                dma = null;
                dmaSize = (input.Width, input.Height);
            }
            dma ??= VulkanVideoCompositor.CreateDmaBuf(input.Width, input.Height, hlg: false, preview: true);
            return dma.ComposeDmaBuf([new(dmaBuf, 0, 0, input.Width, input.Height)])
                ?? throw new NotSupportedException("Vulkan could not import the P010 or NV12 DMA-BUF.");
        }
#endif
#endif
        return null;
    }

    static bool Recoverable(Exception error) => GpuVideoCapabilities.Recoverable(error) || error is TypeInitializationException
#if HAISHINKIT_VULKAN
        or SymbolLoadingException
#endif
        ;

    ScreenFrame ConvertFrame(ScreenFrame frame, CancellationToken cancellation, bool borrow, out IDisposable? lease)
    {
        lease = null;
        cancellation.ThrowIfCancellationRequested();
        using var input = preferGpu && borrow ? GpuPlaybackDecoderFactory.Retain(
            new VideoLayer(frame.Pixels, frame.Width, frame.Height, 0, 0, frame.Width, frame.Height) { Format = frame.Format }) : null;
        if (input != null && nativeFallbackReason == null)
        {
            try
            {
                if (ConvertNative(input) is { } converted)
                {
                    usingGpu = true;
                    return Borrow(converted, frame, out lease);
                }
            }
            catch (Exception error) when (Recoverable(error))
            {
                nativeFallbackReason = error.Message;
#if HAISHINKIT_VULKAN && !WINDOWS
                VideoCompositor.ReleaseGpu(dma);
                dma = null;
#endif
            }
        }
#if HAISHINKIT_VULKAN
        if (preferGpu && gpuFallbackReason is null)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var picture = input as VulkanVideoCompositor.Picture;
                if (gpu?.PreviewSource != picture?.Owner)
                {
                    VideoCompositor.ReleaseGpu(gpu);
                    gpu = null;
                }
                gpu ??= VulkanVideoCompositor.CreateHlgPreview(picture?.Owner);
                cancellation.ThrowIfCancellationRequested();
                byte[]? target = borrow ? null : GC.AllocateUninitializedArray<byte>(frame.Pixels.Length / 2);
                var image = gpu.ConvertHlgPreview(frame.Width, frame.Height, frame.Pixels, target, picture);
                usingGpu = true;
                if (image != null) return Borrow(image, frame, out lease);
                return new ScreenFrame(target!, frame.Width, frame.Height,
                    frame.Alpha.IsEmpty ? default : frame.Alpha.ToArray());
            }
            catch (Exception error) when (Recoverable(error))
            {
                usingGpu = false;
                gpuFallbackReason = error.Message;
                var current = gpu;
                gpu = null;
                // Cleanup of a timed-out dispatch can block in DeviceWaitIdle.
                // Keep in-flight buffers alive without delaying the CPU retry.
                if (current is { PreviewDispatchFailed: true })
                    _ = Task.Run(() => VideoCompositor.ReleaseGpu(current));
                else
                    VideoCompositor.ReleaseGpu(current);
            }
        }
#endif
        usingGpu = false;
        return HlgSdrConverter.Convert(frame, cancellation);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            disposed = true;
            Clear();
            return new(disposal = FinishAsync(worker));
        }
    }

    async Task FinishAsync(Task? running)
    {
        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (running is not null) await running.ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
            usingGpu = false;
#if HAISHINKIT_VULKAN
#if !WINDOWS
            VideoCompositor.ReleaseGpu(dma);
            dma = null;
#endif
            VideoCompositor.ReleaseGpu(gpu);
            gpu = null;
#endif
        }
    }
}
