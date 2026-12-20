using Silk.NET.Vulkan;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace HaishinKit.Mixer.Graphics;

internal sealed unsafe class VulkanBuffer : IDisposable
{
    private readonly Vk vk;
    private readonly Device device;
    private DeviceMemory memory;
    private void* mapped;

    public Buffer Handle { get; private set; }
    public int Size { get; }

    public Span<byte> Bytes => mapped != null
        ? new Span<byte>(mapped, Size)
        : throw new InvalidOperationException("The Vulkan buffer is device-local and is not mapped.");

    public VulkanBuffer(Vk vk, Device device, PhysicalDevice physicalDevice, int size, bool hostVisible, bool transfer = false)
    {
        this.vk = vk;
        this.device = device;
        Size = size;
        try
        {
            var create = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo,
                Size = (ulong)size,
                Usage = BufferUsageFlags.StorageBufferBit |
                    (transfer ? BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit : 0) | (hostVisible ? 0 : BufferUsageFlags.TransferSrcBit),
                SharingMode = SharingMode.Exclusive
            };
            VulkanVideoCompositor.Check(vk.CreateBuffer(device, in create, null, out Buffer buffer), "create storage buffer");
            Handle = buffer;
            vk.GetBufferMemoryRequirements(device, Handle, out MemoryRequirements requirements);
            vk.GetPhysicalDeviceMemoryProperties(physicalDevice, out PhysicalDeviceMemoryProperties memoryProperties);
            uint memoryType = FindMemory(memoryProperties, requirements.MemoryTypeBits, hostVisible, transfer);
            var allocation = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo,
                AllocationSize = requirements.Size,
                MemoryTypeIndex = memoryType
            };
            VulkanVideoCompositor.Check(vk.AllocateMemory(device, in allocation, null, out memory), "allocate Vulkan buffer memory");
            VulkanVideoCompositor.Check(vk.BindBufferMemory(device, Handle, memory, 0), "bind Vulkan buffer memory");
            if (hostVisible)
            {
                void* address;
                VulkanVideoCompositor.Check(vk.MapMemory(device, memory, 0, (ulong)size, 0, &address), "map Vulkan buffer memory");
                mapped = address;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal VulkanBuffer(Vk vk, Device device, int size, ref VulkanVideoCompositor.SharedInput info)
    {
        this.vk = vk;
        this.device = device;
        Size = size;
        try
        {
            var type = OperatingSystem.IsWindows() ? ExternalMemoryHandleTypeFlags.OpaqueWin32Bit
                : ExternalMemoryHandleTypeFlags.OpaqueFDBit;
            var ext = new ExternalMemoryBufferCreateInfo
            {
                SType = StructureType.ExternalMemoryBufferCreateInfo, HandleTypes = type
            };
            var create = new BufferCreateInfo
            {
                SType = StructureType.BufferCreateInfo, PNext = &ext, Size = (ulong)size,
                Usage = BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferSrcBit
            };
            VulkanVideoCompositor.Check(vk.CreateBuffer(device, in create, null, out Buffer buffer), "create encoder input");
            Handle = buffer;
            vk.GetBufferMemoryRequirements(device, buffer, out MemoryRequirements req);
            if (req.Size != info.AllocationSize || info.MemoryType >= 32 || (req.MemoryTypeBits & (1u << (int)info.MemoryType)) == 0)
                throw new NotSupportedException("Vulkan encoder memory requirements differ.");
            var dedicated = new MemoryDedicatedAllocateInfo { SType = StructureType.MemoryDedicatedAllocateInfo, Buffer = buffer };
            var win = new ImportMemoryWin32HandleInfoKHR
            {
                SType = StructureType.ImportMemoryWin32HandleInfoKhr, PNext = &dedicated,
                HandleType = type, Handle = info.Handle
            };
            var fd = new ImportMemoryFdInfoKHR
            {
                SType = StructureType.ImportMemoryFDInfoKhr, PNext = &dedicated,
                HandleType = type, Fd = (int)info.Handle
            };
            var alloc = new MemoryAllocateInfo
            {
                SType = StructureType.MemoryAllocateInfo, AllocationSize = req.Size, MemoryTypeIndex = info.MemoryType,
                PNext = OperatingSystem.IsWindows() ? (void*)&win : &fd
            };
            VulkanVideoCompositor.Check(vk.AllocateMemory(device, in alloc, null, out memory), "import encoder allocation");
            if (!OperatingSystem.IsWindows()) info.Handle = -1; // vkAllocateMemory consumed the fd.
            VulkanVideoCompositor.Check(vk.BindBufferMemory(device, buffer, memory, 0), "bind encoder input");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static uint FindMemory(PhysicalDeviceMemoryProperties properties, uint allowedTypes, bool hostVisible, bool preferLocal)
    {
        MemoryPropertyFlags required = hostVisible
            ? MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit
            : MemoryPropertyFlags.DeviceLocalBit;
        if (preferLocal && hostVisible)
            for (int i = 0; i < properties.MemoryTypeCount; i++)
                if ((allowedTypes & (1u << i)) != 0 &&
                    (properties.MemoryTypes[i].PropertyFlags & (required | MemoryPropertyFlags.DeviceLocalBit)) ==
                        (required | MemoryPropertyFlags.DeviceLocalBit)) return (uint)i;
        for (int index = 0; index < properties.MemoryTypeCount; index++)
        {
            if ((allowedTypes & (1u << index)) != 0 &&
                (properties.MemoryTypes[index].PropertyFlags & required) == required)
                return (uint)index;
        }
        throw new NotSupportedException("The Vulkan device lacks the required storage buffer memory type.");
    }

    public void Dispose()
    {
        if (mapped != null)
        {
            vk.UnmapMemory(device, memory);
            mapped = null;
        }
        if (Handle.Handle != 0)
        {
            vk.DestroyBuffer(device, Handle, null);
            Handle = default;
        }
        if (memory.Handle != 0)
        {
            vk.FreeMemory(device, memory, null);
            memory = default;
        }
    }
}
