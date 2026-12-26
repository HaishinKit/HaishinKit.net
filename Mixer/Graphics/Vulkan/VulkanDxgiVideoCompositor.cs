using System.Runtime.ExceptionServices;
using HaishinKit.Mixer.Video;
using Silk.NET.Vulkan;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Composes NV12 on Vulkan and returns a same-adapter D3D11 frame for encoding.</summary>
public sealed class VulkanDxgiVideoCompositor(DxgiVideoDevice device) : IDisposable
{
    private readonly VulkanVideoCompositor compositor = new(new DxgiTarget(device));

    public string DeviceName => compositor.DeviceName;

    public DxgiNv12Frame Compose(int width, int height, ReadOnlySpan<VideoLayer> layers,
        VulkanVideoEffect effect = VulkanVideoEffect.None, float mosaicScale = 64)
    {
        return (DxgiNv12Frame)compositor.ComposeToSurface(width, height, layers, effect, mosaicScale);
    }

    /// <summary>Hands off the unpacked same-device NV12 texture and releases it even if the consumer fails.</summary>
    public void ComposeSurface<T>(int width, int height, ReadOnlySpan<VideoLayer> layers,
        T state, Action<T, VideoSurface> consume, VulkanVideoEffect effect = VulkanVideoEffect.None, float mosaicScale = 64)
    {
        ArgumentNullException.ThrowIfNull(consume);
        using var frame = Compose(width, height, layers, effect, mosaicScale);
        consume(state, new VideoSurface(frame));
    }

    public void Dispose() => compositor.Dispose();

    private sealed unsafe class DxgiTarget(DxgiVideoDevice dxgi) : IVulkanSurfaceTarget
    {
        private VulkanDxgiSurface? surface;
        public bool HasSurface => surface != null;
        public ExceptionDispatchInfo? CleanupFailure { get; private set; }

        public bool Matches(Vk vk, PhysicalDevice candidate) =>
            VulkanVideoCompositor.MatchesAdapter(vk, candidate, dxgi.AdapterLuid);

        public Device CreateDevice(Vk vk, PhysicalDevice physicalDevice, DeviceCreateInfo info)
        {
            fixed (byte* external = "VK_KHR_external_memory_win32"u8)
            fixed (byte* mutex = "VK_KHR_win32_keyed_mutex"u8)
            {
                byte** extensions = stackalloc byte*[] { external, mutex };
                info.EnabledExtensionCount = 2;
                info.PpEnabledExtensionNames = extensions;
                VulkanVideoCompositor.Check(vk.CreateDevice(physicalDevice, in info, null, out Device device),
                    "create DXGI-compatible compute device");
                return device;
            }
        }

        public void Prepare(Vk vk, Device device, int width, int height)
        {
            if (surface?.Matches(width, height) == true)
                return;
            var replacement = new VulkanDxgiSurface(vk, device, dxgi, width, height);
            try { replacement.Initialize(); }
            catch
            {
                Release(replacement, rollback: true);
                throw;
            }
            // The target must own the replacement even if retiring its predecessor fails.
            Release(Interlocked.Exchange(ref surface, replacement));
        }

        private void Release(VulkanDxgiSurface? previous, bool rollback = false)
        {
            if (OptionalVulkan.Dispose(previous) is not { } error) return;
            CleanupFailure = ExceptionDispatchInfo.Capture(error);
            if (!rollback) CleanupFailure.Throw();
        }

        public void RecordCopy(CommandBuffer command, uint family, Silk.NET.Vulkan.Buffer composed) =>
            surface!.RecordCopy(command, family, composed);

        public void Submit(Queue queue, SubmitInfo submit, Fence fence) => surface!.Submit(queue, submit, fence);

        public IDisposable AcquireFrame() => surface!.UnpackForEncoder(dxgi);

        public void ReleaseSharedHandles() => Interlocked.Exchange(ref surface, null)?.ReleaseSharedHandles();

        public void Dispose() => Interlocked.Exchange(ref surface, null)?.Dispose();
    }
}
