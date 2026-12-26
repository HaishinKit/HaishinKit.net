using Silk.NET.Vulkan;

namespace HaishinKit.Mixer.Graphics;

public sealed unsafe partial class VulkanVideoCompositor
{
    private Pipeline scalePipeline;
    private readonly Dictionary<int, VulkanBuffer> scaleSpares = [];
    private int scaleBytes;

    // Under gate. Include outstanding and cached buffers in the same budget.
    private Picture? Scale(Picture source, int width, int height)
    {
        // Storage-buffer reads are word-sized even for tightly packed decoder images.
        if (Unavailable || disposed || hlg || source.Buffer.Size < ((source.ByteCount + 3) & ~3))
            return null;
        int size = checked((width * height * 3 / 2 + 3) & ~3);
        if (size > maxStorageBytes || Groups(size) > maxDispatchGroups) return null;
        if (scalePipeline.Handle == 0) scalePipeline = CreatePipeline("nv12-half");
        if (!scaleSpares.Remove(size, out var buffer))
        {
            const int budget = 128 * 1024 * 1024;
            if (scaleBytes + size > budget)
            {
                foreach (var (key, spare) in scaleSpares)
                {
                    // Leave the remaining entries and their budget intact if disposal fails.
                    scaleSpares.Remove(key);
                    scaleBytes -= spare.Size;
                    ReleaseBuffer(spare);
                }
                if (scaleBytes + size > budget) return null;
            }
            buffer = new VulkanBuffer(vk, device, physicalDevice, size, hostVisible: true, transfer: true);
            scaleBytes += size;
        }
        try
        {
            DispatchTransform(scalePipeline, source.Buffer, buffer, (uint)source.Width, (uint)source.Height,
                (uint)width, (uint)height, external: false);
            var frame = new Picture(this, buffer, width, height) { Scaled = true };
            Interlocked.Increment(ref references);
            return frame;
        }
        catch
        {
            scaleBytes -= buffer.Size;
            ReleaseBuffer(buffer);
            throw;
        }
    }

    private void ReturnScaled(VulkanBuffer buffer)
    {
        lock (gate)
        {
            if (scaleSpares.Count < 12 && scaleSpares.TryAdd(buffer.Size, buffer)) return;
            scaleBytes -= buffer.Size;
            ReleaseBuffer(buffer, duringDispose: true);
        }
    }
}
