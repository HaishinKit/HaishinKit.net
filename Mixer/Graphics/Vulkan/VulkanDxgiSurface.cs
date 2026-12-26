using System.Numerics;
using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace HaishinKit.Mixer.Graphics;

internal sealed unsafe class VulkanDxgiSurface : IDisposable
{
    private const uint ExternalQueueFamily = 0xfffffffe;
    private readonly Vk vk;
    private readonly Device device;
    private readonly int width, height;
    private readonly DxgiSharedPackedSurface shared;
    private Image image;
    private DeviceMemory memory;
    private bool initialized;

    public VulkanDxgiSurface(Vk vk, Device device, DxgiVideoDevice dxgi, int width, int height)
    {
        this.vk = vk;
        this.device = device;
        this.width = width;
        this.height = height;
        shared = dxgi.CreateSharedTexture((width + 3) / 4, height * 3 / 2);
    }

    public bool Matches(int width, int height) => this.width == width && this.height == height;

    public void Initialize()
    {
        var external = new ExternalMemoryImageCreateInfo
        {
            SType = StructureType.ExternalMemoryImageCreateInfo, HandleTypes = ExternalMemoryHandleTypeFlags.D3D11TextureBit
        };
        var create = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo, PNext = &external,
            ImageType = ImageType.Type2D, Format = Format.R32Uint,
            Extent = new Extent3D((uint)((width + 3) / 4), (uint)(height * 3 / 2), 1),
            MipLevels = 1, ArrayLayers = 1, Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal, Usage = ImageUsageFlags.TransferDstBit,
            SharingMode = SharingMode.Exclusive, InitialLayout = ImageLayout.Undefined
        };
        VulkanVideoCompositor.Check(vk.CreateImage(device, in create, null, out Image created), "create shared packed NV12 image");
        image = created;
        Import();
    }

    private void Import()
    {
        vk.GetImageMemoryRequirements(device, image, out MemoryRequirements required);
        var properties = new MemoryWin32HandlePropertiesKHR { SType = StructureType.MemoryWin32HandlePropertiesKhr };
        var query = (delegate* unmanaged[Stdcall]<Device, ExternalMemoryHandleTypeFlags, nint,
            MemoryWin32HandlePropertiesKHR*, Result>)(void*)(nint)vk.GetDeviceProcAddr(device, "vkGetMemoryWin32HandlePropertiesKHR");
        if (query == null)
            throw new NotSupportedException("The Vulkan device cannot import D3D11 texture handles.");
        nint handle = shared.Handle.DangerousGetHandle();
        VulkanVideoCompositor.Check(query(device, ExternalMemoryHandleTypeFlags.D3D11TextureBit, handle, &properties),
            "query shared NV12 memory");
        uint memoryTypes = required.MemoryTypeBits & properties.MemoryTypeBits;
        if (memoryTypes == 0)
            throw new NotSupportedException("No Vulkan memory type can import this DXGI texture.");
        var dedicated = new MemoryDedicatedAllocateInfo { SType = StructureType.MemoryDedicatedAllocateInfo, Image = image };
        var import = new ImportMemoryWin32HandleInfoKHR
        {
            SType = StructureType.ImportMemoryWin32HandleInfoKhr, PNext = &dedicated,
            HandleType = ExternalMemoryHandleTypeFlags.D3D11TextureBit, Handle = handle
        };
        var allocate = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo, PNext = &import,
            AllocationSize = required.Size, MemoryTypeIndex = (uint)BitOperations.TrailingZeroCount(memoryTypes)
        };
        VulkanVideoCompositor.Check(vk.AllocateMemory(device, in allocate, null, out DeviceMemory imported), "import DXGI NV12 memory");
        memory = imported;
        VulkanVideoCompositor.Check(vk.BindImageMemory(device, image, memory, 0), "bind shared packed NV12 image");
    }

    public void RecordCopy(CommandBuffer command, uint family, Buffer composed)
    {
        var shaderWrites = new MemoryBarrier
        {
            SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.ShaderWriteBit, DstAccessMask = AccessFlags.TransferReadBit
        };
        var acquire = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = initialized ? ImageLayout.General : ImageLayout.Undefined, NewLayout = ImageLayout.TransferDstOptimal,
            SrcQueueFamilyIndex = ExternalQueueFamily, DstQueueFamilyIndex = family,
            DstAccessMask = AccessFlags.TransferWriteBit, Image = image,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit,
            0, 1, &shaderWrites, 0, null, 1, &acquire);
        var copy = new BufferImageCopy
        {
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D((uint)((width + 3) / 4), (uint)(height * 3 / 2), 1)
        };
        vk.CmdCopyBufferToImage(command, composed, image, ImageLayout.TransferDstOptimal, 1, &copy);
        var release = acquire;
        release.OldLayout = ImageLayout.TransferDstOptimal;
        release.NewLayout = ImageLayout.General;
        release.SrcQueueFamilyIndex = family;
        release.DstQueueFamilyIndex = ExternalQueueFamily;
        release.SrcAccessMask = AccessFlags.TransferWriteBit;
        release.DstAccessMask = 0;
        vk.CmdPipelineBarrier(command, PipelineStageFlags.TransferBit, PipelineStageFlags.BottomOfPipeBit,
            0, 0, null, 0, null, 1, &release);
        initialized = true;
    }

    public void Submit(Queue queue, SubmitInfo submit, Fence fence)
    {
        ulong acquire = 0, release = 1;
        uint timeout = 3000;
        DeviceMemory sync = memory;
        var mutex = new Win32KeyedMutexAcquireReleaseInfoKHR
        {
            SType = StructureType.Win32KeyedMutexAcquireReleaseInfoKhr, AcquireCount = 1,
            PAcquireSyncs = &sync, PAcquireKeys = &acquire, PAcquireTimeouts = &timeout,
            ReleaseCount = 1, PReleaseSyncs = &sync, PReleaseKeys = &release
        };
        submit.PNext = &mutex;
        VulkanVideoCompositor.Check(vk.QueueSubmit(queue, 1, &submit, fence), "submit shared NV12 composition");
    }

    public DxgiNv12Frame UnpackForEncoder(DxgiVideoDevice dxgi) => dxgi.UnpackForEncoder(shared, width, height);

    public void ReleaseSharedHandles() => shared.Dispose();

    public void Dispose()
    {
        var ownedImage = image;
        var ownedMemory = memory;
        image = default;
        memory = default;
        try
        {
            if (ownedImage.Handle != 0)
                vk.DestroyImage(device, ownedImage, null);
        }
        finally
        {
            try
            {
                if (ownedMemory.Handle != 0)
                    vk.FreeMemory(device, ownedMemory, null);
            }
            finally { ReleaseSharedHandles(); }
        }
    }
}
