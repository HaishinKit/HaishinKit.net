using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Mixer.Video;

/// <summary>Nonblocking HLG-to-SDR preview conversion with one active and one replaceable pending frame.</summary>
/// <remarks>Input frame memory must remain immutable while retained by the worker. Reset discards results
/// from older generations without waiting for conversion. DisposeAsync cancels and joins active work.</remarks>
public sealed class HlgSdrConversionWorker : IAsyncDisposable
{
    readonly object gate = new();
    readonly CancellationTokenSource stop = new();
    ScreenFrame? requested, pending, converted;
    PreviewLease? completedLease, borrowedLease;
    // One result can still be borrowed while a newer result is ready and a third is being written.
    const int MaxBuffers = 3;
    readonly Stack<PreviewLease> available = new(MaxBuffers);
    int nv12Bytes;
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

    /// <summary>Queues the newest frame and returns the latest completed owned frame, or null.
    /// A borrowed result is never returned while switching to owned output.
    /// Disposed workers and requests from older generations return null.</summary>
    public ScreenFrame? Request(ScreenFrame frame, int inputGeneration) => RequestCore(frame, inputGeneration, false);

    /// <summary>Single-consumer preview. The result is borrowed until the next request, reset
    /// or disposal. Both paths reuse alpha storage. The CPU path also reuses NV12 storage.
    /// For longer GPU use, call GpuPlaybackDecoderFactory.Retain on its layer and copy any
    /// needed alpha separately. Accessing GPU Pixels.Span requests a host copy.
    /// Serialize calls with use of the result.</summary>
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
                int bytes = borrow ? frame.Pixels.Length / 2 : 0;
                if (nv12Bytes != bytes)
                {
                    available.Clear();
                    nv12Bytes = bytes;
                }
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
        available.Clear();
        nv12Bytes = 0;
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
            PreviewLease? lease;
            bool reset;
            lock (gate)
            {
                reset = workerGeneration != generation;
                if (disposed || pending is null && !reset) { worker = null; return; }
                frame = pending;
                lease = frame == null || !requestBorrowed ? null :
                    available.TryPop(out var buffer) ? buffer : new PreviewLease(this, generation, nv12Bytes);
                pending = null;
                workerGeneration = inputGeneration = generation;
            }
#if HAISHINKIT_VULKAN
            // Drop the worker's reference outside the lock. Retained pictures
            // keep the old decoder device alive until their consumers finish.
            if (reset && gpu?.PreviewSource != null)
                OptionalVulkan.Release(ref gpu);
#endif
            if (frame == null) continue;
            try
            {
                var result = ConvertFrame(frame, stop.Token, lease);
                // Copy before publishing and outside the GPU fallback filters. A failed
                // source read must release the picture without disabling the backend.
                if (lease != null && !frame.Alpha.IsEmpty) frame.Alpha.CopyTo(lease.Alpha);
                lock (gate)
                {
                    if (disposed || inputGeneration != generation) continue;
                    if (completedLease != borrowedLease) completedLease?.Dispose();
                    completedLease = lease;
                    lease = null;
                    converted = result;
                    lastError = null;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                lock (gate)
                    if (!disposed && inputGeneration == generation) lastError = error;
            }
            finally
            {
                if (lease != null) lock (gate) lease.Dispose();
            }
        }
    }

    sealed class PreviewLease(HlgSdrConversionWorker owner, int generation, int bytes) : IDisposable
    {
        byte[]? pixels;
        IDisposable? picture;
        public Memory<byte> Alpha { get; private set; }

        // Exact NV12 length fixes the length of a validated alpha plane. Allocate
        // planes only as needed, outside gate. ConvertPending fills Alpha before use.
        public void PrepareAlpha(int length)
        {
            if (length == 0) Alpha = default;
            else if (Alpha.IsEmpty) Alpha = GC.AllocateUninitializedArray<byte>(length);
        }

        public ScreenFrame Convert(ScreenFrame frame, CancellationToken cancellation)
        {
            pixels ??= GC.AllocateUninitializedArray<byte>(bytes);
            HlgSdrConverter.ConvertValidatedPixels(frame, pixels, cancellation);
            return new ScreenFrame(pixels, frame.Width, frame.Height, Alpha);
        }

        public ScreenFrame Borrow(GpuVideoFrame result)
        {
            using (result)
            {
                pixels = null;
                picture = GpuPlaybackDecoderFactory.BorrowFrame(result, Alpha, out var frame);
                return frame;
            }
        }

        // Release under gate only after both completed and borrowed references end.
        public void Dispose()
        {
            picture?.Dispose();
            picture = null;
            if (!owner.disposed && owner.generation == generation && owner.nv12Bytes == bytes &&
                owner.available.Count < MaxBuffers)
                owner.available.Push(this);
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
                OptionalVulkan.Release(ref dma);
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

    ScreenFrame ConvertFrame(ScreenFrame frame, CancellationToken cancellation, PreviewLease? lease)
    {
        cancellation.ThrowIfCancellationRequested();
        lease?.PrepareAlpha(frame.Alpha.Length);
        using var input = preferGpu && lease != null ? GpuPlaybackDecoderFactory.Retain(
            new VideoLayer(frame.Pixels, frame.Width, frame.Height, 0, 0, frame.Width, frame.Height) { Format = frame.Format }) : null;
        if (input != null && nativeFallbackReason == null)
        {
            try
            {
                if (ConvertNative(input) is { } converted)
                {
                    usingGpu = true;
                    return lease!.Borrow(converted);
                }
            }
            catch (Exception error) when (OptionalVulkan.Recoverable(error))
            {
                nativeFallbackReason = error.Message;
#if HAISHINKIT_VULKAN && !WINDOWS
                OptionalVulkan.Release(ref dma);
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
                    OptionalVulkan.Release(ref gpu);
                gpu ??= VulkanVideoCompositor.CreateHlgPreview(picture?.Owner);
                cancellation.ThrowIfCancellationRequested();
                byte[]? target = lease != null ? null : GC.AllocateUninitializedArray<byte>(frame.Pixels.Length / 2);
                var image = gpu.ConvertHlgPreview(frame.Width, frame.Height, frame.Pixels, target, picture);
                usingGpu = true;
                if (image != null) return lease!.Borrow(image);
                return new ScreenFrame(target!, frame.Width, frame.Height,
                    frame.Alpha.IsEmpty ? default : frame.Alpha.ToArray());
            }
            catch (Exception error) when (OptionalVulkan.Recoverable(error))
            {
                usingGpu = false;
                gpuFallbackReason = error.Message;
                // Cleanup of a timed-out dispatch can block in DeviceWaitIdle.
                // Keep in-flight buffers alive without delaying the CPU retry.
                if (gpu is { PreviewDispatchFailed: true } current)
                {
                    gpu = null;
                    _ = Task.Run(current.ReleaseReference);
                }
                else
                    OptionalVulkan.Release(ref gpu);
            }
        }
#endif
        usingGpu = false;
        return lease?.Convert(frame, cancellation) ?? HlgSdrConverter.Convert(frame, cancellation);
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
            try { OptionalVulkan.Release(ref dma); }
            finally
#endif
            { OptionalVulkan.Release(ref gpu); }
#endif
        }
    }
}
