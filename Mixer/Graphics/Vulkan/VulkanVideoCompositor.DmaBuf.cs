#if !WINDOWS
using HaishinKit.Codecs.Linux;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;
using Silk.NET.Vulkan;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Buffer = Silk.NET.Vulkan.Buffer;
using Queue = Silk.NET.Vulkan.Queue;

namespace HaishinKit.Mixer.Graphics;

public sealed unsafe partial class VulkanVideoCompositor
{
    // One private compositor per VA output. The existing shaders operate on packed
    // buffers, so both plane transfers stay on the GPU even for tiled allocations.
    internal static VulkanVideoCompositor CreateDmaBuf(int width, int height, bool hlg, bool preview = false)
    {
        var target = new DmaTarget(width, height);
        var compositor = new VulkanVideoCompositor(target, hlg, preview);
        try
        {
            target.Initialize(compositor);
            return compositor;
        }
        catch
        {
            compositor.ReleaseReference();
            throw;
        }
    }

    internal DmaBufFrame? ComposeDmaBuf(ReadOnlySpan<GpuVideoLayer> layers) =>
        ((DmaTarget)target!).Compose(layers);

    // Only used by DmaBufVideoCompositor's single render worker. Inputs are completed
    // immutable VA images. hk_va_writer_fill supplies an exclusive, writable VA image
    // and publishes it only after the synchronous callback has completed all GPU work.
    private sealed class DmaTarget(int width, int height) : IVulkanTarget
    {
        const uint Foreign = 0xfffffffd; // VK_QUEUE_FAMILY_FOREIGN_EXT
        const ExternalMemoryHandleTypeFlags Dma = ExternalMemoryHandleTypeFlags.DmaBufBitExt;
        VulkanVideoCompositor owner = null!;
        Writer? writer;
        WritePlanes? fill;
        Exception? fillFailure;
        delegate* unmanaged<Device, ExternalMemoryHandleTypeFlags, int, MemoryFdPropertiesKHR*, Result> fdProperties;
        readonly Imported[] sources = new Imported[DmaBufVideoCompositor.MaximumLayers];
        Imported destination;
        int count, layerCount, bytes;
        uint groups;

        public bool Matches(Vk vk, PhysicalDevice candidate) => MatchesRenderNode(vk, candidate, VaapiDevice.RenderNode);

        public Device CreateDevice(Vk vk, PhysicalDevice physical, DeviceCreateInfo info)
        {
            vk.GetPhysicalDeviceProperties(physical, out PhysicalDeviceProperties properties);
            if (properties.ApiVersion < Vk.Version11)
                throw new NotSupportedException("Vulkan DMA-BUF requires Vulkan 1.1.");
            fixed (byte* fd = "VK_KHR_external_memory_fd"u8)
            fixed (byte* dma = "VK_EXT_external_memory_dma_buf"u8)
            fixed (byte* modifiers = "VK_EXT_image_drm_format_modifier"u8)
            fixed (byte* foreign = "VK_EXT_queue_family_foreign"u8)
            fixed (byte* formats = "VK_KHR_image_format_list"u8)
            {
                byte** names = stackalloc byte*[] { fd, dma, modifiers, foreign, formats };
                info.EnabledExtensionCount = 5;
                info.PpEnabledExtensionNames = names;
                Check(vk.CreateDevice(physical, in info, null, out Device device), "create DMA-BUF compute device");
                return device;
            }
        }

        internal void Initialize(VulkanVideoCompositor compositor)
        {
            owner = compositor;
            fdProperties = (delegate* unmanaged<Device, ExternalMemoryHandleTypeFlags, int, MemoryFdPropertiesKHR*, Result>)
                (void*)(nint)owner.vk.GetDeviceProcAddr(owner.device, "vkGetMemoryFdPropertiesKHR");
            if (fdProperties == null) throw new NotSupportedException("Vulkan cannot query DMA-BUF memory types.");
            writer = hk_va_writer_create(width, height, owner.hlg ? 1 : 0);
            if (writer.IsInvalid) throw new NotSupportedException("Missing VA output pool.");
            fill = Fill;
            bytes = checked(width * height * 3 / (owner.hlg ? 1 : 2));
            int invocations = owner.preview ? PreviewInvocations(width, height, bytes) :
                owner.hlg ? width * height / 2 : (bytes + 3) / 4;
            groups = (uint)((invocations + LocalSize - 1) / LocalSize);
            if (groups > owner.maxDispatchGroups) throw new NotSupportedException("DMA-BUF canvas exceeds dispatch limit.");
            owner.EnsureBuffer(ref owner.output, bytes, hostVisible: false);
        }

        internal DmaBufFrame? Compose(ReadOnlySpan<GpuVideoLayer> layers)
        {
            if (owner.Unavailable) return null;
            layerCount = layers.Length;
            var descriptors = owner.EnsureBuffer(ref owner.scene, layerCount * sizeof(ShaderLayer));
            var scene = MemoryMarshal.Cast<byte, ShaderLayer>(descriptors.Bytes);
            int offset = 0;
            try
            {
                for (int i = 0; i < layerCount; i++)
                {
                    ref readonly var layer = ref layers[i];
                    var dma = (DmaBufFrame)layer.Frame;
                    // Retain() shares a native Image. Import the same picture only once.
                    var key = dma.Image.DangerousGetHandle();
                    int slot = 0;
                    while (slot < count && sources[slot].Key != key) slot++;
                    if (slot == count)
                    {
                        ref var input = ref sources[count++];
                        input.Key = key;
                        input.Offset = offset;
                        offset = checked((offset + dma.ByteCount + 3) & ~3);
                        if (offset > owner.maxStorageBytes) return null;
                        Import(ref input.Y, DmaBufImageInfo.Describe(dma.Layout, dma.UVObject, input.Offset, chroma: false),
                            dma.DuplicateDescriptor(0), write: false);
                        if (dma.UVObject.HasValue)
                            Import(ref input.UV, DmaBufImageInfo.Describe(dma.Layout, dma.UVObject, input.Offset, chroma: true),
                                dma.DuplicateDescriptor(1), write: false);
                    }
                    scene[i] = new ShaderLayer(sources[slot].Offset, dma.Width, dma.Height, layer.Opacity,
                        layer.X, layer.Y, layer.DrawWidth, layer.DrawHeight, layer.Alpha.IsEmpty ? -1 : offset,
                        owner.hlg ? (int)layer.Format : 0, layer.EffectiveRadius,
                        layer.MaskWidth | (layer.MaskHeight << 16));
                    offset = checked(offset + layer.Alpha.Length);
                }
                var storage = owner.EnsureBuffer(ref owner.inputs, offset, transfer: true);
                for (int i = 0; i < layerCount; i++)
                    if (!layers[i].Alpha.IsEmpty)
                        layers[i].Alpha.Span.CopyTo(storage.Bytes[scene[i].AlphaOffset..]);
                owner.UpdateBindings(storage, owner.previewCurves ?? descriptors, owner.output!);
                var image = hk_va_writer_fill(writer!, fill!, 0, 0, 0, out var layout);
                if (fillFailure is { } error)
                {
                    fillFailure = null;
                    image.Dispose();
                    ExceptionDispatchInfo.Throw(error);
                }
                return DmaBufFrame.TryAdopt(image, layout);
            }
            finally
            {
                while (count > 0) Free(ref sources[--count]);
                // Duplicated fds pin storage, not decoder slots. Keep the VA image
                // references reachable through the fence even for a temporary scene.
                foreach (ref readonly var layer in layers) GC.KeepAlive(layer.Frame);
            }
        }

        int Fill(nint user, DmaBufLayout* layout, int fd, int uvFd, ulong uvModifier)
        {
            // The synchronous native writer must reclaim its image before a failure
            // (including a missing destroy symbol) can reach the managed fallback.
            try { return FillCore(layout, fd, uvFd, uvModifier); }
            catch (Exception error)
            {
                fillFailure = error;
                return 0;
            }
        }

        int FillCore(DmaBufLayout* layout, int fd, int uvFd, ulong uvModifier)
        {
            if (fd < 0 || uvFd < 0 || layout->Width != width || layout->Height != height ||
                layout->Format != (owner.hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601)) return 0;
            try
            {
                DmaBufObject? uvObject = null;
                if (fd != uvFd)
                {
                    // The writer lends an exclusive surface. Its callback predates UV size
                    // metadata, so use the DMA-BUF size query and restore the file position.
                    if (!Environment.Is64BitProcess || !DmaBufFrame.SupportsPlaneObjects(layout->Format)) return 0;
                    long size = lseek(uvFd, 0, 2); // SEEK_END
                    if (size <= 0 || lseek(uvFd, 0, 0) != 0 || size > uint.MaxValue) return 0;
                    uvObject = new((uint)size, uvModifier);
                }
                const int F_DUPFD_CLOEXEC = 1030;
                Import(ref destination.Y, DmaBufImageInfo.Describe(*layout, uvObject, 0, chroma: false),
                    fcntl(fd, F_DUPFD_CLOEXEC, 0), write: true);
                if (uvObject.HasValue)
                    Import(ref destination.UV, DmaBufImageInfo.Describe(*layout, uvObject, 0, chroma: true),
                        fcntl(uvFd, F_DUPFD_CLOEXEC, 0), write: true);
                try
                {
                    owner.Dispatch((uint)width, (uint)height, (uint)bytes, (uint)layerCount, groups,
                        owner.output!, VulkanVideoEffect.None, 64, toneMap: owner.preview);
                    Interlocked.Add(ref GpuVideoCounters.GpuCopies, count);
                }
                catch
                {
                    // A timeout may leave both source and destination references in flight.
                    owner.failed = true;
                    owner.vk.DeviceWaitIdle(owner.device);
                    throw;
                }
                return 1;
            }
            catch (Exception error) when (!OptionalVulkan.LoaderFailure(error)) { return 0; }
            finally { Free(ref destination); }
        }

        struct Imported
        {
            public Allocation Y, UV;
            public int Offset;
            public nint Key;
        }

        struct Allocation
        {
            public Image Image;
            public DeviceMemory Memory;
            public uint PlaneCount;
            public BufferImageCopy First, Second;
        }

        void Free(ref Imported value)
        {
            try
            {
                Free(value.UV);
                Free(value.Y);
            }
            finally { value = default; }
        }

        void Free(in Allocation value)
        {
            if (value.Image.Handle != 0) owner.vk.DestroyImage(owner.device, value.Image, null);
            if (value.Memory.Handle != 0) owner.vk.FreeMemory(owner.device, value.Memory, null);
        }

        // Explicit modifier import requires one layout per memory plane, not per
        // colour component. Reject compression metadata and unknown tilings.
        bool Supports(in DmaBufImageInfo info, ImageUsageFlags usage)
        {
            var list = new DrmFormatModifierPropertiesListEXT { SType = StructureType.DrmFormatModifierPropertiesListExt };
            var properties = new FormatProperties2 { SType = StructureType.FormatProperties2, PNext = &list };
            owner.vk.GetPhysicalDeviceFormatProperties2(owner.physicalDevice, info.Format, &properties);
            if (list.DrmFormatModifierCount is 0 or > 256) return false;
            var modifiers = stackalloc DrmFormatModifierPropertiesEXT[(int)list.DrmFormatModifierCount];
            list.PDrmFormatModifierProperties = modifiers;
            owner.vk.GetPhysicalDeviceFormatProperties2(owner.physicalDevice, info.Format, &properties);
            int index = 0;
            while (index < list.DrmFormatModifierCount && modifiers[index].DrmFormatModifier != info.Object.Modifier) index++;
            if (index == list.DrmFormatModifierCount || modifiers[index].DrmFormatModifierPlaneCount != info.PlaneCount) return false;
            var drm = new PhysicalDeviceImageDrmFormatModifierInfoEXT
            {
                SType = StructureType.PhysicalDeviceImageDrmFormatModifierInfoExt,
                DrmFormatModifier = info.Object.Modifier, SharingMode = SharingMode.Exclusive
            };
            var external = new PhysicalDeviceExternalImageFormatInfo
            {
                SType = StructureType.PhysicalDeviceExternalImageFormatInfo, PNext = &drm, HandleType = Dma
            };
            var query = new PhysicalDeviceImageFormatInfo2
            {
                SType = StructureType.PhysicalDeviceImageFormatInfo2, PNext = &external, Type = ImageType.Type2D,
                Format = info.Format, Tiling = ImageTiling.DrmFormatModifierExt, Usage = usage
            };
            var support = new ExternalImageFormatProperties { SType = StructureType.ExternalImageFormatProperties };
            var result = new ImageFormatProperties2 { SType = StructureType.ImageFormatProperties2, PNext = &support };
            return owner.vk.GetPhysicalDeviceImageFormatProperties2(owner.physicalDevice, &query, &result) == Result.Success &&
                (support.ExternalMemoryProperties.ExternalMemoryFeatures & ExternalMemoryFeatureFlags.ImportableBit) != 0 &&
                result.ImageFormatProperties.MaxExtent.Width >= info.Extent.Width &&
                result.ImageFormatProperties.MaxExtent.Height >= info.Extent.Height;
        }

        void Import(ref Allocation item, in DmaBufImageInfo info, int fd, bool write)
        {
            if (fd < 0) throw new IOException("DMA-BUF duplication failed.");
            try
            {
                var usage = write ? ImageUsageFlags.TransferDstBit : ImageUsageFlags.TransferSrcBit;
                if (!Supports(info, usage))
                    throw new NotSupportedException("Cannot transfer this DMA-BUF modifier.");
                item.PlaneCount = info.PlaneCount;
                item.First = info.FirstCopy;
                item.Second = info.SecondCopy;
                var planes = stackalloc SubresourceLayout[] { info.First, info.Second };
                var explicitInfo = new ImageDrmFormatModifierExplicitCreateInfoEXT
                {
                    SType = StructureType.ImageDrmFormatModifierExplicitCreateInfoExt,
                    DrmFormatModifier = info.Object.Modifier, DrmFormatModifierPlaneCount = info.PlaneCount,
                    PPlaneLayouts = planes
                };
                var external = new ExternalMemoryImageCreateInfo
                {
                    SType = StructureType.ExternalMemoryImageCreateInfo, PNext = &explicitInfo, HandleTypes = Dma
                };
                var create = new ImageCreateInfo
                {
                    SType = StructureType.ImageCreateInfo, PNext = &external, Format = info.Format, ImageType = ImageType.Type2D,
                    Extent = info.Extent,
                    MipLevels = 1, ArrayLayers = 1, Samples = SampleCountFlags.Count1Bit, Usage = usage,
                    Tiling = ImageTiling.DrmFormatModifierExt, SharingMode = SharingMode.Exclusive
                };
                var vk = owner.vk;
                var device = owner.device;
                Check(vk.CreateImage(device, in create, null, out Image image), "create DMA-BUF image");
                item.Image = image;
                vk.GetImageMemoryRequirements(device, item.Image, out MemoryRequirements required);
                var fdProps = new MemoryFdPropertiesKHR { SType = StructureType.MemoryFDPropertiesKhr };
                Check(fdProperties(device, Dma, fd, &fdProps), "query DMA-BUF memory");
                uint allowed = required.MemoryTypeBits & fdProps.MemoryTypeBits;
                if (allowed == 0 || info.Object.Size < required.Size)
                    throw new NotSupportedException("Incompatible DMA-BUF memory.");
                var dedicated = new MemoryDedicatedAllocateInfo { SType = StructureType.MemoryDedicatedAllocateInfo, Image = item.Image };
                var import = new ImportMemoryFdInfoKHR
                {
                    SType = StructureType.ImportMemoryFDInfoKhr, PNext = &dedicated, HandleType = Dma, Fd = fd
                };
                var allocate = new MemoryAllocateInfo
                {
                    SType = StructureType.MemoryAllocateInfo, PNext = &import,
                    AllocationSize = required.Size, MemoryTypeIndex = (uint)BitOperations.TrailingZeroCount(allowed)
                };
                Check(vk.AllocateMemory(device, in allocate, null, out DeviceMemory memory), "import DMA-BUF memory");
                item.Memory = memory;
                fd = -1; // Vulkan owns the duplicate only after successful allocation.
                Check(vk.BindImageMemory(device, item.Image, item.Memory, 0), "bind DMA-BUF image");
            }
            finally { if (fd >= 0) close(fd); }
        }

        public void RecordInputs(CommandBuffer command, uint family, Buffer buffer)
        {
            for (int i = 0; i < count; i++) Copy(command, family, buffer, in sources[i], write: false);
            var barrier = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.TransferWriteBit, DstAccessMask = AccessFlags.ShaderReadBit
            };
            owner.vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
                0, 1, &barrier, 0, null, 0, null);
        }

        public void RecordCopy(CommandBuffer command, uint family, Buffer composed)
        {
            var barrier = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.ShaderWriteBit, DstAccessMask = AccessFlags.TransferReadBit
            };
            owner.vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit,
                0, 1, &barrier, 0, null, 0, null);
            Copy(command, family, composed, in destination, write: true);
        }

        void Copy(CommandBuffer command, uint family, Buffer buffer, in Imported item, bool write)
        {
            Copy(command, family, buffer, in item.Y, write);
            if (item.UV.Image.Handle != 0) Copy(command, family, buffer, in item.UV, write);
        }

        void Copy(CommandBuffer command, uint family, Buffer buffer, in Allocation item, bool write)
        {
            var vk = owner.vk;
            var access = write ? AccessFlags.TransferWriteBit : AccessFlags.TransferReadBit;
            // Other mixer outputs may be reading the same immutable VA surface.
            // Keep it in GENERAL throughout; only the exclusive writer may retile.
            var transfer = write ? ImageLayout.TransferDstOptimal : ImageLayout.General;
            var barrier = new ImageMemoryBarrier
            {
                SType = StructureType.ImageMemoryBarrier, Image = item.Image,
                SrcQueueFamilyIndex = Foreign, DstQueueFamilyIndex = family,
                OldLayout = ImageLayout.General, NewLayout = transfer, DstAccessMask = access,
                SubresourceRange = new(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
            };
            vk.CmdPipelineBarrier(command, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit,
                0, 0, null, 0, null, 1, &barrier);
            var planes = stackalloc BufferImageCopy[] { item.First, item.Second };
            if (write) vk.CmdCopyBufferToImage(command, buffer, item.Image, transfer, item.PlaneCount, planes);
            else vk.CmdCopyImageToBuffer(command, item.Image, transfer, buffer, item.PlaneCount, planes);
            barrier.SrcQueueFamilyIndex = family;
            barrier.DstQueueFamilyIndex = Foreign;
            barrier.OldLayout = transfer;
            barrier.NewLayout = ImageLayout.General;
            barrier.SrcAccessMask = access;
            barrier.DstAccessMask = 0;
            vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.BottomOfPipeBit,
                0, 0, null, 0, null, 1, &barrier);
        }

        public void Submit(Queue queue, SubmitInfo submit, Fence fence) =>
            Check(owner.vk.QueueSubmit(queue, 1, &submit, fence), "submit DMA-BUF composition");

        // The VA writer owns the destination and calls Fill directly.
        public void Prepare(Vk vk, Device device, int width, int height) => throw new NotSupportedException();
        public IDisposable AcquireFrame() => throw new NotSupportedException();
        public void Dispose() => writer?.Dispose();

        private sealed class Writer() : SafeHandleZeroOrMinusOneIsInvalid(true)
        {
            protected override bool ReleaseHandle() { hk_va_writer_release(handle); return true; }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate int WritePlanes(nint user, DmaBufLayout* layout, int fd, int uvFd, ulong uvModifier);

        [DllImport("hkvaapi")] static extern Writer hk_va_writer_create(int width, int height, int hlg);
        [DllImport("hkvaapi")] static extern void hk_va_writer_release(nint writer);
        [DllImport("hkvaapi")] static extern DmaBufFrame.Handle hk_va_writer_fill(Writer writer, WritePlanes fill,
            nint user, int full, int bt709, out DmaBufLayout layout);
        [DllImport("libc")] static extern int fcntl(int fd, int command, int argument);
        [DllImport("libc")] static extern long lseek(int fd, long offset, int whence);
        [DllImport("libc")] static extern int close(int fd);
    }
}
#endif
