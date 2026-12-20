using Silk.NET.Vulkan;
using System.Runtime.InteropServices;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace HaishinKit.Mixer.Graphics;

public sealed unsafe partial class VulkanVideoCompositor
{
    private VulkanBuffer? renderSpare;
    private Pipeline conversion;
    private bool sharedMemory;

    private bool CanRequestExternalMemory()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return false;
        var version = (delegate* unmanaged[Stdcall]<uint*, Result>)(void*)(nint)
            vk.GetInstanceProcAddr(default, "vkEnumerateInstanceVersion");
        uint api = 0;
        return version != null && version(&api) == Result.Success && api >= Vk.Version11;
    }

    private bool TryCreateShareableDevice(DeviceCreateInfo info)
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux())) return false;
        vk.GetPhysicalDeviceProperties(physicalDevice, out PhysicalDeviceProperties properties);
        if (properties.ApiVersion < Vk.Version11) return false;
        var name = OperatingSystem.IsWindows() ? "VK_KHR_external_memory_win32"u8 : "VK_KHR_external_memory_fd"u8;
        uint count = 0;
        if (vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, &count, null) != Result.Success) return false;
        var extensions = new ExtensionProperties[count];
        fixed (ExtensionProperties* list = extensions)
        fixed (byte* text = name)
        {
            if (vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, &count, list) != Result.Success)
                return false;
            for (int i = 0; i < count; ++i)
            {
                if (!MemoryMarshal.CreateReadOnlySpanFromNullTerminated(list[i].ExtensionName).SequenceEqual(name)) continue;
                byte* extension = text;
                info.EnabledExtensionCount = 1;
                info.PpEnabledExtensionNames = &extension;
                sharedMemory = vk.CreateDevice(physicalDevice, in info, null, out device) == Result.Success;
                return sharedMemory;
            }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SharedInput
    {
        internal ulong AllocationSize;
        internal uint MemoryType, Width, Height;
        internal nint Handle;
    }

    internal bool GetIdentity(Span<byte> identity)
    {
        lock (gate)
        {
            if (failed || disposed) return false;
            if (!sharedMemory)
            {
                // Older pixelforge bridges did not enable external memory.
                if (decoderContext == 0 || (nint)vk.GetDeviceProcAddr(device,
                    OperatingSystem.IsWindows() ? "vkGetMemoryWin32HandleKHR" : "vkGetMemoryFdKHR") == 0) return false;
            }
            var id = new PhysicalDeviceIDProperties { SType = StructureType.PhysicalDeviceIDProperties };
            var query = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &id };
            vk.GetPhysicalDeviceProperties2(physicalDevice, &query);
            new ReadOnlySpan<byte>(id.DeviceUuid, 16).CopyTo(identity);
            new ReadOnlySpan<byte>(id.DriverUuid, 16).CopyTo(identity[16..]);
            return true;
        }
    }

    // One imported storage buffer per encoder. An encoder can outlive a canvas resize or
    // a decoder reset, so keep its device alive until the imported binding is destroyed.
    internal sealed class EncoderInput : IDisposable
    {
        internal readonly VulkanVideoCompositor Owner;
        private readonly VulkanBuffer buffer;
        private readonly uint width, height;
        private bool closed;

        internal EncoderInput(VulkanVideoCompositor owner, SharedInput info)
        {
            Owner = owner;
            width = info.Width;
            height = info.Height;
            lock (owner.gate)
            {
                try
                {
                    int bytes = checked((int)(width * height * 3 / (owner.hlg ? 1u : 2u)));
                    if (bytes > owner.maxStorageBytes || Groups(bytes) > owner.maxDispatchGroups)
                        throw new NotSupportedException("Vulkan encoder input exceeds compute limits.");
                    if (owner.conversion.Handle == 0) owner.conversion = owner.CreatePipeline(owner.hlg ? "p010-encode" : "nv12-encode");
                    buffer = new VulkanBuffer(owner.vk, owner.device, bytes, ref info);
                    Interlocked.Increment(ref owner.references);
                }
                finally
                {
                    if (OperatingSystem.IsWindows()) CloseHandle(info.Handle);
                    else if (info.Handle >= 0) Close((int)info.Handle);
                }
            }
        }

        internal bool Available
        {
            get { lock (Owner.gate) return !closed && !Owner.failed && !Owner.disposed; }
        }

        internal bool TryWrite(Picture source)
        {
            lock (Owner.gate)
            {
                ObjectDisposedException.ThrowIf(closed || source.IsClosed, this);
                if (source.Owner != Owner || Owner.failed || Owner.disposed ||
                    source.Width > width || source.Height > height) return false;
                try
                {
                    Owner.DispatchTransform(Owner.conversion, source.Buffer, buffer, (uint)source.Width, (uint)source.Height, width, height, true);
                    return true;
                }
                catch (Exception error) when (GpuVideoCapabilities.Recoverable(error) ||
                    error is Silk.NET.Core.Loader.SymbolLoadingException)
                {
                    Owner.failed = true;
                    return false;
                }
            }
        }

        public void Dispose()
        {
            lock (Owner.gate)
            {
                if (closed) return;
                closed = true;
                buffer.Dispose();
            }
            Owner.ReleaseReference();
        }

        [DllImport("libc", EntryPoint = "close")] private static extern int Close(int fd);
        [DllImport("kernel32.dll")] private static extern int CloseHandle(nint handle);
    }

    private static uint Groups(int bytes) => ((uint)bytes / 4 + LocalSize - 1) / LocalSize;

    private void DispatchTransform(Pipeline transform, VulkanBuffer source, VulkanBuffer result, uint width, uint height,
        uint stride, uint rows, bool external)
    {
        UpdateBindings(source, source, result);
        Check(vk.ResetCommandBuffer(command, 0), "reset video transform");
        var begin = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        Check(vk.BeginCommandBuffer(command, in begin), "begin video transform");
        const uint foreign = 0xfffffffe; // VK_QUEUE_FAMILY_EXTERNAL
        var acquire = new BufferMemoryBarrier
        {
            SType = StructureType.BufferMemoryBarrier, Buffer = result.Handle, Size = Vk.WholeSize,
            SrcQueueFamilyIndex = foreign, DstQueueFamilyIndex = queueFamily,
            DstAccessMask = AccessFlags.ShaderWriteBit
        };
        var sourceReady = new MemoryBarrier
        {
            SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.ShaderWriteBit | AccessFlags.TransferWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit
        };
        vk.CmdPipelineBarrier(command, PipelineStageFlags.AllCommandsBit, PipelineStageFlags.ComputeShaderBit,
            0, 1, &sourceReady, external ? 1u : 0u, external ? &acquire : null, 0, null);
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, transform);
        DescriptorSet set = descriptorSet;
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, pipelineLayout, 0, 1, &set, 0, null);
        uint* push = stackalloc uint[] { width, height, stride, rows };
        vk.CmdPushConstants(command, pipelineLayout, ShaderStageFlags.ComputeBit, 0, 16, push);
        vk.CmdDispatch(command, Groups(result.Size), 1, 1);

        acquire.SrcQueueFamilyIndex = external ? queueFamily : Vk.QueueFamilyIgnored;
        acquire.DstQueueFamilyIndex = external ? foreign : Vk.QueueFamilyIgnored;
        acquire.SrcAccessMask = AccessFlags.ShaderWriteBit;
        acquire.DstAccessMask = external ? 0 : AccessFlags.HostReadBit;
        vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit,
            external ? PipelineStageFlags.BottomOfPipeBit : PipelineStageFlags.HostBit,
            0, 0, null, 1, &acquire, 0, null);
        try { SubmitAndWait(); }
        catch
        {
            // Never let a failing dispatch free an imported allocation still in flight.
            if (decoderContext == 0) vk.DeviceWaitIdle(device);
            failed = true;
            throw;
        }
    }
}
