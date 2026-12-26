using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using Silk.NET.Vulkan;

namespace HaishinKit.Mixer.Graphics;

public sealed unsafe partial class VulkanVideoCompositor
{
    // Use pixelforge's VkDevice. Two devices on the same adapter still cannot
    // exchange VkImage/VkBuffer handles or submit to each other's queues.
    private nint decoderContext;
    private int references = 1;
    private VulkanBuffer? spare;

    internal static VulkanVideoCompositor ForDecoder(SafeHandle decoder, bool hlg) =>
        new(null, hlg, decoder: decoder);

    private void BorrowDevice(SafeHandle decoder)
    {
        decoderContext = RetainContext(decoder, out var physical, out var logical, out queueFamily);
        if (decoderContext == 0) throw new NotSupportedException("Missing Vulkan decoder context.");
        physicalDevice = new(physical);
        device = new(logical);
        vk.GetPhysicalDeviceProperties(physicalDevice, out PhysicalDeviceProperties properties);
        DeviceName = Marshal.PtrToStringUTF8((nint)properties.DeviceName) ?? "Vulkan device";
        maxStorageBytes = (int)Math.Min(properties.Limits.MaxStorageBufferRange, int.MaxValue);
        maxDispatchGroups = properties.Limits.MaxComputeWorkGroupCount[0];
    }

    internal void ReleaseReference()
    {
        if (Interlocked.Decrement(ref references) == 0) OptionalVulkan.Dispose(this);
    }

    internal GpuVideoFrame CopyPicture(ulong image, int layout, uint layer, int width, int height)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bufferFailure?.Throw();
            if (failed) throw new InvalidOperationException("Vulkan playback dispatch failed.");
            int bytes = checked(Nv12Size.ByteCount(width, height) * (hlg ? 2 : 1));
            if (bytes > maxStorageBytes) throw new NotSupportedException("Picture exceeds Vulkan buffer size.");
            var buffer = Interlocked.Exchange(ref spare, null);
            if (buffer != null && buffer.Size != bytes)
            {
                ReleaseBuffer(buffer);
                buffer = null;
            }
            buffer ??= new VulkanBuffer(vk, device, physicalDevice, bytes, hostVisible: true, transfer: true);
            try
            {
                RecordPictureCopy(new(image), (ImageLayout)layout, layer, width, height, buffer);
                Interlocked.Increment(ref GpuVideoCounters.GpuCopies);
                var frame = new Picture(this, buffer, width, height);
                Interlocked.Increment(ref references);
                return frame;
            }
            catch
            {
                ReleaseBuffer(buffer);
                throw;
            }
        }
    }

    private void RecordPictureCopy(Image image, ImageLayout layout, uint layer, int width, int height, VulkanBuffer buffer)
    {
        Check(vk.ResetCommandBuffer(command, 0), "reset picture copy");
        var begin = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        Check(vk.BeginCommandBuffer(command, in begin), "begin picture copy");
        var barrier = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier, Image = image,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored, DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            OldLayout = layout, NewLayout = ImageLayout.TransferSrcOptimal,
            DstAccessMask = AccessFlags.TransferReadBit,
            SubresourceRange = new(ImageAspectFlags.ColorBit, 0, 1, layer, 1)
        };
        // GENERAL can be a shared reference picture. Never change its layout.
        bool transition = layout != ImageLayout.General;
        if (transition)
            vk.CmdPipelineBarrier(command, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit,
                0, 0, null, 0, null, 1, &barrier);
        BufferImageCopy* planes = stackalloc BufferImageCopy[2];
        planes[0] = new(0, 0, 0, new(ImageAspectFlags.Plane0Bit, 0, layer, 1), default,
            new((uint)width, (uint)height, 1));
        planes[1] = new((ulong)(width * height * (hlg ? 2 : 1)), 0, 0,
            new(ImageAspectFlags.Plane1Bit, 0, layer, 1), default, new((uint)width / 2, (uint)height / 2, 1));
        vk.CmdCopyImageToBuffer(command, image, transition ? ImageLayout.TransferSrcOptimal : layout,
            buffer.Handle, 2, planes);
        barrier.OldLayout = ImageLayout.TransferSrcOptimal;
        barrier.NewLayout = layout;
        barrier.SrcAccessMask = AccessFlags.TransferReadBit;
        barrier.DstAccessMask = 0;
        var ready = new MemoryBarrier
        {
            SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.HostReadBit | AccessFlags.TransferReadBit | AccessFlags.ShaderReadBit
        };
        vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit,
            PipelineStageFlags.HostBit | PipelineStageFlags.TransferBit | PipelineStageFlags.ComputeShaderBit,
            0, 1, &ready, 0, null, transition ? 1u : 0u, transition ? &barrier : null);
        Check(vk.EndCommandBuffer(command), "record picture copy");
        Fence completion = fence;
        Check(vk.ResetFences(device, 1, &completion), "reset picture fence");
        SubmitDecoder();
    }

    private void SubmitDecoder()
    {
        if (Submit(decoderContext, command.Handle, fence.Handle) != 1)
            throw new InvalidOperationException("Vulkan decoder queue submission failed.");
    }

    internal sealed class Picture : GpuVideoFrame
    {
        internal readonly VulkanVideoCompositor Owner;
        internal readonly VulkanBuffer Buffer;
        private readonly Picture root;
        private Picture? half;
        internal bool Scaled { get; init; }

        // Retained references from different encoder queues share one dispatch.
        // The last source lease drops the cache, never a caller's own lease.
        internal GpuVideoFrame? TryScale(int width, int height)
        {
            lock (Owner.gate)
            {
                ObjectDisposedException.ThrowIf(IsClosed, this);
                root.half ??= Owner.Scale(this, width, height);
                return root.half?.Retain();
            }
        }

        internal bool Composed { get; init; }
        internal bool IsClosed => disposed != 0;
        private int users = 1;
        private int disposed;

        internal Picture(VulkanVideoCompositor owner, VulkanBuffer buffer, int width, int height)
            : base(width, height, owner.hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601,
                VideoSurfaceStorage.VulkanBuffer) => (Owner, Buffer, root) = (owner, buffer, this);

        private Picture(Picture original) : base(original.Width, original.Height, original.Format, original.Storage)
        {
            (Owner, Buffer, root) = (original.Owner, original.Buffer, original.root);
            Interlocked.Increment(ref root.users);
        }

        public override GpuVideoFrame Retain()
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            return new Picture(this);
        }

        public override bool TryCopyTo(Span<byte> destination) =>
            disposed == 0 && GpuVideoCounters.Readback(Buffer.Bytes[..ByteCount].TryCopyTo(destination));

        public override void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0 || Interlocked.Decrement(ref root.users) != 0) return;
            try
            {
                root.half?.Dispose();
                if (root.Scaled) Owner.ReturnScaled(Buffer);
                else if (root.Composed)
                {
                    Interlocked.Add(ref Owner.retainedOutputBytes, -ByteCount);
                    Owner.ReleaseBuffer(Interlocked.Exchange(ref Owner.renderSpare, Buffer), duringDispose: true);
                }
                else Owner.ReleaseBuffer(Interlocked.Exchange(ref Owner.spare, Buffer), duringDispose: true);
            }
            finally { Owner.ReleaseReference(); }
        }
    }

    private bool TryComposePicture(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination,
        VulkanVideoEffect effect, float mosaicScale, bool mapped, bool retainOutput, out IDisposable? rendered)
    {
        rendered = null;
        for (int i = 0; i < layers.Length; i++)
        {
            if (!IsVisible(layers[i], width, height)) continue;
            using var retained = GpuPlaybackDecoderFactory.RetainVulkan(layers[i]);
            if (retained is not Picture picture || picture.Owner.hlg != hlg || picture.Owner.Unavailable) continue;
            var outputBytes = mapped ? EnsureBuffer(ref output, destination.Length).Bytes[..destination.Length] : destination;
            try
            {
                rendered = picture.Owner.ComposeCore(width, height, layers, outputBytes, effect, mosaicScale,
                    picture: picture, pictureIndex: i, retainOutput: retainOutput);
                if (retainOutput && rendered == null) return true; // Retry via the normal packed path.
                DecoderDeviceName = picture.Owner.DeviceName;
                return true;
            }
            catch (Exception error) when (OptionalVulkan.Recoverable(error))
            {
                // Retry on the normal compositor using the completed host mapping.
                return false;
            }
        }
        return false;
    }

    private void CopyInput(Picture picture)
    {
        var region = new BufferCopy(0, 0, (ulong)picture.ByteCount);
        vk.CmdCopyBuffer(command, picture.Buffer.Handle, inputs!.Handle, 1, &region);
        var ready = new MemoryBarrier { SType = StructureType.MemoryBarrier,
            SrcAccessMask = AccessFlags.TransferWriteBit, DstAccessMask = AccessFlags.ShaderReadBit };
        vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
            0, 1, &ready, 0, null, 0, null);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("hkvulkanav1", EntryPoint = "hk_vulkan_av1_retain_context", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint RetainContext(SafeHandle decoder, out nint physical, out nint device, out uint family);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("hkvulkanav1", EntryPoint = "hk_vulkan_av1_submit", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Submit(nint context, nint command, ulong fence);
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    [DllImport("hkvulkanav1", EntryPoint = "hk_vulkan_av1_release_context", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ReleaseContext(nint context);
}
