using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using Silk.NET.Vulkan;
using Queue = Silk.NET.Vulkan.Queue;

namespace HaishinKit.Mixer.Graphics;

public enum VulkanVideoEffect : uint
{
    None,
    Monochrome,
    Sepia,
    Mosaic
}

/// <summary>Runs NV12 or HLG P010 composition on a Vulkan compute queue.</summary>
public sealed unsafe partial class VulkanVideoCompositor : IVideoCompositor, IDisposable
{
    private const int LocalSize = 128;
    private const int MaximumDimension = 8192;
    private readonly bool hlg, preview;
    private readonly Vk vk;
    private readonly object gate = new();
    private readonly IVulkanTarget? target;
    private uint queueFamily;

    private Instance instance;
    private PhysicalDevice physicalDevice;
    private Device device;
    private Queue queue;
    private CommandPool commandPool;
    private CommandBuffer command;
    private Fence fence;
    private DescriptorSetLayout setLayout;
    private DescriptorPool descriptorPool;
    private DescriptorSet descriptorSet;
    private PipelineLayout pipelineLayout;
    private Pipeline pipeline, previewPipeline;
    private VulkanBuffer? previewCurves;
    internal VulkanVideoCompositor? PreviewSource { get; }
    private VulkanBuffer? inputs;
    private VulkanBuffer? scene;
    private VulkanBuffer? output;
    private int retainedOutputBytes;
    private int maxStorageBytes;
    private uint maxDispatchGroups;
    private bool disposed;
    private bool failed;
    // A picture can be returned on a consumer thread. A missing free function
    // makes further allocations unsafe, but does not imply a timed-out dispatch.
    private volatile ExceptionDispatchInfo? bufferFailure;
    private bool Unavailable => failed || bufferFailure != null;

    private void ReleaseBuffer(VulkanBuffer? buffer, bool duringDispose = false)
    {
        if (OptionalVulkan.Dispose(buffer) is not { } error) return;
        var failure = ExceptionDispatchInfo.Capture(error);
        bufferFailure = failure;
        if (!duringDispose) failure.Throw();
    }

    internal string? DecoderDeviceName { get; private set; }
    public string DeviceName { get; private set; } = "";

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ShaderLayer(
        int SourceOffset, int SourceWidth, int SourceHeight, int Opacity,
        int X, int Y, int DrawWidth, int DrawHeight,
        int AlphaOffset, int Format, float CornerRadius, int ClipSize);

    public VulkanVideoCompositor() : this(null, false) { }

    /// <summary>Creates a compositor with tightly packed, limited-range P010 BT.2020 HLG output.</summary>
    public static VulkanVideoCompositor CreateHlg() => new(null, true);

    internal VulkanVideoCompositor(IVulkanTarget target) : this(target, false) { }

    internal bool PreviewDispatchFailed => preview && failed;

    internal static VulkanVideoCompositor CreateHlgPreview(VulkanVideoCompositor? source = null) =>
        new(null, false, preview: true, source: source);

    private VulkanVideoCompositor(IVulkanTarget? target, bool hlg, bool preview = false, SafeHandle? decoder = null, VulkanVideoCompositor? source = null)
    {
        var selection = GpuVideoDevices.Bind();
        vk = Vk.GetApi();
        this.target = target;
        this.hlg = hlg;
        this.preview = preview;
        try
        {
            // Use independent descriptors, command buffers and pipelines, but submit
            // under the source queue lock. A retained NV12 picture pins both owners.
            if (source != null)
            {
                lock (source.gate)
                {
                    ObjectDisposedException.ThrowIf(source.disposed || source.Unavailable, source);
                    Interlocked.Increment(ref source.references);
                    PreviewSource = source;
                    gate = source.gate;
                    physicalDevice = source.physicalDevice;
                    device = source.device;
                    queue = source.queue;
                    queueFamily = source.queueFamily;
                    decoderContext = source.decoderContext;
                    DeviceName = source.DeviceName;
                    maxStorageBytes = source.maxStorageBytes;
                    maxDispatchGroups = source.maxDispatchGroups;
                    sharedMemory = source.sharedMemory;
                }
            }
            else if (decoder == null) CreateDevice(selection);
            else BorrowDevice(decoder);
            CreatePool();
            CreateCommands();
            CreateBindings();
            if (preview)
            {
                previewPipeline = CreatePipeline("hlg-sdr");
                HlgSdrConverter.CopyCurves(EnsureBuffer(ref previewCurves, HlgSdrConverter.CurveBufferBytes).Bytes);
            }
            else pipeline = CreatePipeline(hlg ? "hlg-compose" : "nv12-compose");
        }
        catch
        {
            OptionalVulkan.Dispose(this);
            throw;
        }
    }

    public void Compose(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination) =>
        Compose(width, height, layers, destination, VulkanVideoEffect.None);

    /// <summary>Composes NV12 with the selected per-layer shader effect before readback.</summary>
    public void Compose(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination,
        VulkanVideoEffect effect, float mosaicScale = 64)
    {
        if (target is not null || hlg || preview)
            throw new InvalidOperationException("This compositor is not configured for NV12 readback.");
        ComposeCore(width, height, layers, destination, effect, mosaicScale);
    }

    /// <summary>Composes SDR and HLG layers into a P010 buffer of width × height × 3 bytes.</summary>
    public void ComposeHlg(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination)
    {
        if (!hlg)
            throw new InvalidOperationException("Create the compositor with CreateHlg before composing P010.");
        ComposeCore(width, height, layers, destination);
    }

    internal IDisposable ComposeToSurface(int width, int height, ReadOnlySpan<VideoLayer> layers, VulkanVideoEffect effect, float mosaicScale) =>
        ComposeCore(width, height, layers, Span<byte>.Empty, effect, mosaicScale)
        ?? throw new InvalidOperationException("The compositor was not configured for external surfaces.");

    // Only called by VideoCompositor on its private instance. Its borrow guard prevents
    // the next dispatch, buffer growth or disposal until the consumer returns.
    internal ReadOnlySpan<byte> ComposeMapped(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> scratch)
    {
        if (target != null) throw new InvalidOperationException("External textures are not mapped.");
        ComposeCore(width, height, layers, scratch, mapped: true);
        return output!.Bytes[..scratch.Length];
    }

    internal GpuVideoFrame? ComposeFrame(int width, int height, ReadOnlySpan<VideoLayer> layers) =>
        ComposeCore(width, height, layers, default, retainOutput: true) as GpuVideoFrame;

    private IDisposable? ComposeCore(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination,
        VulkanVideoEffect effect = VulkanVideoEffect.None, float mosaicScale = 64, bool mapped = false, Picture? picture = null, int pictureIndex = -1, bool retainOutput = false)
    {
        if (!Enum.IsDefined(effect))
            throw new ArgumentOutOfRangeException(nameof(effect));
        if (!float.IsFinite(mosaicScale) || mosaicScale < 1)
            throw new ArgumentOutOfRangeException(nameof(mosaicScale));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bufferFailure?.Throw();
            if (target is IVulkanSurfaceTarget external) external.CleanupFailure?.Throw();
            if (failed)
                throw new InvalidOperationException("The Vulkan compositor must be recreated after a failed dispatch.");
            int frameBytes = checked(Nv12Size.ByteCount(width, height) * (hlg ? 2 : 1));
            if (width > MaximumDimension || height > MaximumDimension ||
                target is null && !retainOutput && destination.Length != frameBytes)
                throw new ArgumentException("The Vulkan canvas requires even dimensions up to 8192 and a buffer matching its output format.", nameof(destination));

            // Reserve the first slot for the GPU picture regardless of scene
            // order. Every placement can sample that same aligned copy.
            var picturePixels = picture == null ? default : layers[pictureIndex].Pixels;
            int inputBytes = picturePixels.Length;
            int count = 0;
            int first = 0;
            for (int i = layers.Length - 1; i > 0; i--)
            {
                if (!layers[i].IsOpaqueCanvas(width, height)) continue;
                first = i;
                break;
            }
            for (int i = 0; i < layers.Length; i++)
            {
                ref readonly var layer = ref layers[i];
                Nv12Compositor.ValidateLayer(layer, destination, hlg);
                if (!IsVisible(layer, width, height))
                    continue;
                if (layer.Width > MaximumDimension || layer.Height > MaximumDimension ||
                    layer.DrawWidth > MaximumDimension || layer.DrawHeight > MaximumDimension)
                    throw new ArgumentException("Vulkan layer dimensions must not exceed 8192.", nameof(layers));
                if (i < first) continue;
                int hostBytes = layer.Pixels.Equals(picturePixels) ? 0 : layer.Pixels.Length;
                inputBytes = checked(inputBytes + hostBytes + layer.Alpha.Length);
                count++;
            }

            // Select the picture and recurse on the same slice so pictureIndex stays relative to it.
            DecoderDeviceName = null;
            if (target == null && decoderContext == 0 && picture == null &&
                TryComposePicture(width, height, layers[first..], destination, effect, mosaicScale, mapped,
                    retainOutput, out var rendered))
                return rendered;

            // The external R32_UINT image has whole words per row. Keep readback
            // tightly packed and pass the visible width to sampling and DXGI.
            if (target != null) frameBytes = ((width + 3) & ~3) * height * 3 / 2;
            int words = (frameBytes + 3) / 4;
            int invocations = hlg ? width * height / 2 : words;
            uint groups = (uint)((invocations + LocalSize - 1) / LocalSize);
            if (groups > maxDispatchGroups)
                throw new NotSupportedException("The Vulkan device cannot dispatch this canvas in one row.");

            if (pipeline.Handle == 0) pipeline = CreatePipeline("nv12-compose");
            bool bindPicture = picture != null && count == 1 && layers[pictureIndex].Alpha.IsEmpty;
            VulkanBuffer source = bindPicture ? picture!.Buffer : EnsureBuffer(ref inputs, inputBytes, transfer: picture != null);
            VulkanBuffer descriptors = EnsureBuffer(ref scene, checked(count * sizeof(ShaderLayer)));
            if (retainOutput)
            {
                // A stalled encoder must not pin a queue of full-resolution device allocations.
                if ((frameBytes & 3) != 0 || Volatile.Read(ref retainedOutputBytes) >
                    Math.Min(128 * 1024 * 1024 - frameBytes, 3 * frameBytes))
                    return null;
                output ??= Interlocked.Exchange(ref renderSpare, null);
                if (output != null && output.Size != frameBytes)
                    ReleaseBuffer(Interlocked.Exchange(ref output, null));
            }
            VulkanBuffer result = EnsureBuffer(ref output, checked(words * 4), hostVisible: target is null);
            target?.Prepare(vk, device, width, height);
            Span<ShaderLayer> layout = MemoryMarshal.Cast<byte, ShaderLayer>(descriptors.Bytes);
            int offset = picturePixels.Length;
            int index = 0;
            for (int i = first; i < layers.Length; i++)
            {
                ref readonly var layer = ref layers[i];
                if (!IsVisible(layer, width, height))
                    continue;
                int sourceOffset = 0;
                if (!layer.Pixels.Equals(picturePixels))
                {
                    sourceOffset = offset;
                    GpuPlaybackDecoderFactory.CopyPixels(layer, source.Bytes[offset..]);
                    Interlocked.Increment(ref GpuVideoCounters.FrameUploads);
                    GpuPlaybackDecoderFactory.CountReupload(layer.Pixels);
                    offset += layer.Pixels.Length;
                }
                int alphaOffset = layer.Alpha.IsEmpty ? -1 : offset;
                layout[index++] = new ShaderLayer(sourceOffset, layer.Width, layer.Height, layer.Opacity,
                    layer.X, layer.Y, layer.DrawWidth, layer.DrawHeight, alphaOffset, hlg ? (int)layer.Format : 0,
                    layer.EffectiveRadius, layer.ClipSize.Width | (layer.ClipSize.Height << 16));
                if (!layer.Alpha.IsEmpty) layer.Alpha.Span.CopyTo(source.Bytes[offset..]);
                offset += layer.Alpha.Length;
            }

            UpdateBindings(source, descriptors, result);
            try
            {
                Dispatch((uint)width, (uint)height, (uint)frameBytes, (uint)count, groups, result, effect, mosaicScale,
                    bindPicture ? null : picture);
                if (target is not null)
                    return target.AcquireFrame();
                if (retainOutput)
                {
                    var frame = new Picture(this, result, width, height) { Composed = true };
                    Interlocked.Increment(ref references);
                    Interlocked.Add(ref retainedOutputBytes, frameBytes);
                    output = null;
                    return frame;
                }
                if (!mapped)
                {
                    result.Bytes[..frameBytes].CopyTo(destination);
                    Interlocked.Increment(ref GpuVideoCounters.FrameReadbacks);
                }
                return null;
            }
            catch
            {
                failed = true;
                throw;
            }
        }
    }

    // The NV12 canvas can later compose directly on this same device. Keep
    // the preview LUT and output separate from that canvas and its descriptors.
    private VulkanBuffer? previewOutput;
    private GpuVideoFrame? failedPreviewInput;
    private static int PreviewInvocations(int width, int height, int bytes) =>
        width % 4 == 0 ? width / 4 * (height / 2) : (bytes + 3) / 4;

    internal GpuVideoFrame? ConvertHlgPreview(int width, int height, ReadOnlyMemory<byte> pixels,
        Span<byte> destination, Picture? picture)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bufferFailure?.Throw();
            if (!preview || failed)
                throw new InvalidOperationException("A dedicated HLG preview instance is required.");
            int bytes = Nv12Size.ByteCount(width, height);
            if (picture?.Owner != PreviewSource || pixels.Length != checked(bytes * 2) ||
                (!destination.IsEmpty && destination.Length != bytes))
                throw new ArgumentException("Expected packed P010 input and NV12 output.");
            if (width > MaximumDimension || height > MaximumDimension)
                throw new NotSupportedException("The HLG preview exceeds the Vulkan canvas limit.");
            int count = PreviewInvocations(width, height, bytes);
            uint groups = (uint)((count + LocalSize - 1) / LocalSize);
            if (groups > maxDispatchGroups)
                throw new NotSupportedException("The HLG preview exceeds the Vulkan dispatch limit.");

            var source = picture?.Buffer ?? EnsureBuffer(ref inputs, pixels.Length, transfer: true);
            previewOutput ??= Interlocked.Exchange(ref spare, null);
            var result = EnsureBuffer(ref previewOutput, bytes, transfer: true);
            if (picture == null)
            {
                using var borrowed = GpuPlaybackDecoderFactory.BorrowPixels(pixels);
                borrowed.Span.CopyTo(source.Bytes);
                Interlocked.Increment(ref GpuVideoCounters.FrameUploads);
                GpuPlaybackDecoderFactory.CountReupload(pixels);
            }
            UpdateBindings(source, previewCurves!, result);
            try
            {
                Dispatch((uint)width, (uint)height, (uint)bytes, 0, groups, result, VulkanVideoEffect.None, 64, toneMap: true);
            }
            catch
            {
                // A queue timeout can leave the source buffer in use. Prevent
                // decoder reuse until this device has finished the submission.
                failed = true;
                failedPreviewInput = picture?.Retain();
                throw;
            }
            if (destination.IsEmpty)
            {
                var converted = new Picture(this, result, width, height);
                Interlocked.Increment(ref references);
                previewOutput = null;
                return converted;
            }
            result.Bytes[..bytes].CopyTo(destination);
            Interlocked.Increment(ref GpuVideoCounters.FrameReadbacks);
            return null;
        }
    }

    private static bool IsVisible(VideoLayer layer, int width, int height) =>
        layer.Opacity != 0 && layer.X < width && layer.Y < height &&
        (long)layer.X + layer.DrawWidth > 0 && (long)layer.Y + layer.DrawHeight > 0;

#if WINDOWS
    internal static bool MatchesAdapter(Vk vk, PhysicalDevice candidate, ulong luid)
    {
        var identifier = new PhysicalDeviceIDProperties { SType = StructureType.PhysicalDeviceIDProperties };
        var query = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &identifier };
        vk.GetPhysicalDeviceProperties2(candidate, &query);
        return identifier.DeviceLuidvalid &&
            BitConverter.ToUInt64(new ReadOnlySpan<byte>(identifier.DeviceLuid, 8)) == luid;
    }
#else
    private static bool MatchesRenderNode(Vk vk, PhysicalDevice candidate, string renderNode)
    {
        // Without VK_EXT_physical_device_drm the zeroed result stays unmatched.
        var drm = new PhysicalDeviceDrmPropertiesEXT { SType = StructureType.PhysicalDeviceDrmPropertiesExt };
        var query = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &drm };
        vk.GetPhysicalDeviceProperties2(candidate, &query);
        return drm.HasRender && drm.RenderMajor == 226 && renderNode == $"/dev/dri/renderD{drm.RenderMinor}";
    }
#endif

    internal static bool MatchesSelection(Vk vk, PhysicalDevice candidate, GpuDeviceBinding selection)
    {
#if WINDOWS
        return MatchesAdapter(vk, candidate, selection.NativeId);
#else
        if (selection.RenderNode != null)
            return MatchesRenderNode(vk, candidate, selection.RenderNode);
        if (!OperatingSystem.IsMacOS() || selection.NativeId == 0) return false;

        // KosmicKrisp stores the Metal registry ID in the first eight bytes
        // of deviceUUID. Other drivers do not guarantee this representation.
        const uint mesaKosmicKrisp = 28; // VK_DRIVER_ID_MESA_KOSMICKRISP
        var driver = new PhysicalDeviceDriverProperties { SType = StructureType.PhysicalDeviceDriverProperties };
        var identifier = new PhysicalDeviceIDProperties { SType = StructureType.PhysicalDeviceIDProperties, PNext = &driver };
        var query = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &identifier };
        vk.GetPhysicalDeviceProperties2(candidate, &query);
        var uuid = new ReadOnlySpan<byte>(identifier.DeviceUuid, 16);
        return (uint)driver.DriverID == mesaKosmicKrisp && BitConverter.ToUInt64(uuid) == selection.NativeId &&
            BitConverter.ToUInt64(uuid[8..]) == 0;
#endif
    }

    private void CreateDevice(GpuDeviceBinding? selection)
    {
        // An explicit selection must never silently use a different adapter. Keep the
        // Vulkan 1.0 path and normal ranking when no device was requested.
        var app = new ApplicationInfo { SType = StructureType.ApplicationInfo,
            ApiVersion = target is null && selection is null && !CanRequestExternalMemory() ? Vk.Version10 :
                OperatingSystem.IsMacOS() ? Vk.Version12 : Vk.Version11 };
        var instanceInfo = new InstanceCreateInfo { SType = StructureType.InstanceCreateInfo, PApplicationInfo = &app };
        Check(vk.CreateInstance(in instanceInfo, null, out instance), "create Vulkan instance");

        uint count = 0;
        Check(vk.EnumeratePhysicalDevices(instance, &count, null), "count Vulkan devices");
        var candidates = new PhysicalDevice[count];
        fixed (PhysicalDevice* devices = candidates)
            Check(vk.EnumeratePhysicalDevices(instance, &count, devices), "enumerate Vulkan devices");
        uint family = 0;
        int bestRank = -1;
        foreach (PhysicalDevice candidate in candidates.AsSpan(0, (int)count))
        {
            vk.GetPhysicalDeviceProperties(candidate, out PhysicalDeviceProperties properties);
            if (target is not null && !target.Matches(vk, candidate))
                continue;
            if (target is null && selection is not null && !MatchesSelection(vk, candidate, selection))
                continue;
            int rank = properties.DeviceType == PhysicalDeviceType.DiscreteGpu ? 2 : 1;
            if (rank <= bestRank || !TryGetComputeFamily(candidate, out uint candidateFamily))
                continue;
            physicalDevice = candidate;
            family = candidateFamily;
            bestRank = rank;
            DeviceName = Marshal.PtrToStringUTF8((nint)properties.DeviceName) ?? "Vulkan device";
            maxStorageBytes = (int)Math.Min(properties.Limits.MaxStorageBufferRange, int.MaxValue);
            maxDispatchGroups = properties.Limits.MaxComputeWorkGroupCount[0];
        }
        if (bestRank < 0)
            throw new NotSupportedException(selection is null ? "No Vulkan compute queue was found."
                : $"No Vulkan compute queue matched the selected device ({selection.Device.Name}).");

        float priority = 1;
        var queueInfo = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo, QueueFamilyIndex = family, QueueCount = 1, PQueuePriorities = &priority
        };
        var deviceInfo = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo, QueueCreateInfoCount = 1, PQueueCreateInfos = &queueInfo
        };
        queueFamily = family;
        if (target is null)
        {
            if (app.ApiVersion < Vk.Version11 || !TryCreateShareableDevice(deviceInfo))
                Check(vk.CreateDevice(physicalDevice, in deviceInfo, null, out device), "create compute device");
        }
        else
            device = target.CreateDevice(vk, physicalDevice, deviceInfo);
        vk.GetDeviceQueue(device, family, 0, out queue);
    }

    private void CreatePool()
    {
        var poolInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo, QueueFamilyIndex = queueFamily,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit
        };
        Check(vk.CreateCommandPool(device, in poolInfo, null, out commandPool), "create command pool");
    }

    private bool TryGetComputeFamily(PhysicalDevice candidate, out uint family)
    {
        uint count = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties(candidate, &count, null);
        var properties = new QueueFamilyProperties[count];
        fixed (QueueFamilyProperties* families = properties)
            vk.GetPhysicalDeviceQueueFamilyProperties(candidate, &count, families);
        for (family = 0; family < count; family++)
        {
            if (properties[family].QueueCount > 0 && (properties[family].QueueFlags & QueueFlags.ComputeBit) != 0)
                return true;
        }
        return false;
    }

    private void CreateCommands()
    {
        var allocate = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo, CommandPool = commandPool,
            Level = CommandBufferLevel.Primary, CommandBufferCount = 1
        };
        Check(vk.AllocateCommandBuffers(device, in allocate, out command), "allocate command buffer");
        var create = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
        Check(vk.CreateFence(device, in create, null, out fence), "create completion fence");
    }

    private void CreateBindings()
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[3];
        for (uint index = 0; index < 3; index++)
        {
            bindings[index] = new DescriptorSetLayoutBinding
            {
                Binding = index, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1,
                StageFlags = ShaderStageFlags.ComputeBit
            };
        }
        var setInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = 3, PBindings = bindings
        };
        Check(vk.CreateDescriptorSetLayout(device, in setInfo, null, out setLayout), "create descriptor layout");

        var size = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 3 };
        var pool = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo, MaxSets = 1, PoolSizeCount = 1, PPoolSizes = &size
        };
        Check(vk.CreateDescriptorPool(device, in pool, null, out descriptorPool), "create descriptor pool");
        DescriptorSetLayout descriptorLayout = setLayout;
        var allocate = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = descriptorPool,
            DescriptorSetCount = 1, PSetLayouts = &descriptorLayout
        };
        Check(vk.AllocateDescriptorSets(device, in allocate, out descriptorSet), "allocate descriptor set");
        var pushConstant = new PushConstantRange { StageFlags = ShaderStageFlags.ComputeBit, Size = 24 };
        var pipelineInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 1, PSetLayouts = &descriptorLayout,
            PushConstantRangeCount = 1, PPushConstantRanges = &pushConstant
        };
        Check(vk.CreatePipelineLayout(device, in pipelineInfo, null, out pipelineLayout), "create pipeline layout");
    }

    private Pipeline CreatePipeline(string shaderName)
    {
        using Stream resource = typeof(VulkanVideoCompositor).Assembly.GetManifestResourceStream($"HaishinKit.Mixer.Shaders.{shaderName}.spv")
            ?? throw new InvalidOperationException($"The {shaderName} composition shader is missing.");
        byte[] code = new byte[checked((int)resource.Length)];
        resource.ReadExactly(code);
        ShaderModule module;
        fixed (byte* data = code)
        {
            var shader = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)code.Length, PCode = (uint*)data
            };
            Check(vk.CreateShaderModule(device, in shader, null, out module), "create SPIR-V shader module");
        }
        try
        {
            byte* entry = stackalloc byte[] { (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0 };
            var create = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Layout = pipelineLayout,
                Stage = new PipelineShaderStageCreateInfo
                {
                    SType = StructureType.PipelineShaderStageCreateInfo, Stage = ShaderStageFlags.ComputeBit,
                    Module = module, PName = entry
                }
            };
            Check(vk.CreateComputePipelines(device, default, 1, in create, null, out Pipeline created), "create composition pipeline");
            return created;
        }
        finally
        {
            vk.DestroyShaderModule(device, module, null);
        }
    }

    private VulkanBuffer EnsureBuffer(ref VulkanBuffer? buffer, int length, bool hostVisible = true, bool transfer = false)
    {
        int aligned = Math.Max(4, checked((length + 3) & ~3));
        if (aligned > maxStorageBytes)
            throw new NotSupportedException("The canvas or layers exceed the Vulkan storage buffer limit.");
        if (buffer is null || buffer.Size < aligned)
        {
            var replacement = new VulkanBuffer(vk, device, physicalDevice, aligned, hostVisible, transfer);
            // A failed free must not expose a partially destroyed buffer to the next composition.
            ReleaseBuffer(Interlocked.Exchange(ref buffer, replacement));
        }
        return buffer;
    }

    private void UpdateBindings(VulkanBuffer source, VulkanBuffer descriptors, VulkanBuffer result)
    {
        var infos = stackalloc DescriptorBufferInfo[3];
        infos[0] = new DescriptorBufferInfo { Buffer = source.Handle, Range = (ulong)source.Size };
        infos[1] = new DescriptorBufferInfo { Buffer = descriptors.Handle, Range = (ulong)descriptors.Size };
        infos[2] = new DescriptorBufferInfo { Buffer = result.Handle, Range = (ulong)result.Size };
        var writes = stackalloc WriteDescriptorSet[3];
        for (uint index = 0; index < 3; index++)
        {
            writes[index] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet, DstSet = descriptorSet, DstBinding = index,
                DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &infos[index]
            };
        }
        vk.UpdateDescriptorSets(device, 3, writes, 0, null);
    }

    private void Dispatch(uint width, uint height, uint byteCount, uint layerCount, uint groups, VulkanBuffer result,
        VulkanVideoEffect effect, float mosaicScale, Picture? picture = null, bool toneMap = false)
    {
        Check(vk.ResetCommandBuffer(command, 0), "reset command buffer");
        var begin = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        Check(vk.BeginCommandBuffer(command, in begin), "begin Vulkan composition");
#if !WINDOWS
        if (target is DmaTarget dma) dma.RecordInputs(command, queueFamily, inputs!.Handle);
#endif
        if (picture != null) CopyInput(picture);
        vk.CmdBindPipeline(command, PipelineBindPoint.Compute, toneMap ? previewPipeline : pipeline);
        DescriptorSet set = descriptorSet;
        vk.CmdBindDescriptorSets(command, PipelineBindPoint.Compute, pipelineLayout, 0, 1, &set, 0, null);
        uint* push = stackalloc uint[] { width, height, byteCount, layerCount, (uint)effect, BitConverter.SingleToUInt32Bits(mosaicScale) };
        vk.CmdPushConstants(command, pipelineLayout, ShaderStageFlags.ComputeBit, 0, 24, push);
        vk.CmdDispatch(command, groups, 1, 1);
        if (target is not null)
        {
            target.RecordCopy(command, queueFamily, result.Handle);
        }
        else
        {
            var barrier = new MemoryBarrier
            {
                SType = StructureType.MemoryBarrier, SrcAccessMask = AccessFlags.ShaderWriteBit,
                DstAccessMask = AccessFlags.HostReadBit | AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit
            };
            vk.CmdPipelineBarrier(command, PipelineStageFlags.ComputeShaderBit,
                PipelineStageFlags.HostBit | PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.TransferBit,
                0, 1, &barrier, 0, null, 0, null);
        }
        SubmitAndWait();
        if (picture != null) Interlocked.Increment(ref GpuVideoCounters.GpuCopies);
        if (target != null) Interlocked.Increment(ref GpuVideoCounters.GpuCopies);
    }

    private void SubmitAndWait()
    {
        Check(vk.EndCommandBuffer(command), "finish recording Vulkan composition");

        Fence completion = fence;
        Check(vk.ResetFences(device, 1, &completion), "reset completion fence");
        if (decoderContext != 0) { SubmitDecoder(); return; }
        CommandBuffer recorded = command;
        var submit = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &recorded };
        if (target is not null)
            target.Submit(queue, submit, fence);
        else
            Check(vk.QueueSubmit(queue, 1, &submit, fence), "submit GPU composition");
        Check(vk.WaitForFences(device, 1, &completion, true, 5_000_000_000), "wait for GPU composition");
    }

    internal static void Check(Result result, string operation)
    {
        if (result != Result.Success)
            throw new InvalidOperationException($"Could not {operation}: {result}.");
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            try { DisposeResources(); }
            finally
            {
                // A missing destroy symbol must not pin a borrowed device or the loader.
                try
                {
                    // If the queue could still be busy, only drop the application's
                    // external references. The imported Vulkan resources may be in use.
                    if (target is IVulkanSurfaceTarget external) external.ReleaseSharedHandles();
                    if (PreviewSource != null) PreviewSource.ReleaseReference();
                    else if (decoderContext != 0) ReleaseContext(decoderContext);
                }
                finally { vk.Dispose(); }
            }
        }
    }

    private void DisposeResources()
    {
        if (device.Handle != 0)
        {
            // A persistent surface is created before the first submission and held
            // until disposal. Waiting during construction rollback can mask its error.
            if (decoderContext == 0 && (PreviewSource == null || failed) &&
                target is not IVulkanSurfaceTarget { HasSurface: false })
            {
                var idle = vk.DeviceWaitIdle(device);
                // VK_ERROR_DEVICE_LOST also completes the wait for resource lifetime purposes.
                if (target is IVulkanSurfaceTarget && idle != Result.ErrorDeviceLost)
                    Check(idle, "wait for external surface composition");
            }
            failedPreviewInput?.Dispose();
            previewOutput?.Dispose();
            previewCurves?.Dispose();
            if (previewPipeline.Handle != 0) vk.DestroyPipeline(device, previewPipeline, null);
            spare?.Dispose();
            renderSpare?.Dispose();
            foreach (var buffer in scaleSpares.Values) buffer.Dispose();
            if (scalePipeline.Handle != 0) vk.DestroyPipeline(device, scalePipeline, null);
            if (conversion.Handle != 0) vk.DestroyPipeline(device, conversion, null);
            target?.Dispose();
            inputs?.Dispose();
            scene?.Dispose();
            output?.Dispose();
            if (pipeline.Handle != 0) vk.DestroyPipeline(device, pipeline, null);
            if (pipelineLayout.Handle != 0) vk.DestroyPipelineLayout(device, pipelineLayout, null);
            if (descriptorPool.Handle != 0) vk.DestroyDescriptorPool(device, descriptorPool, null);
            if (setLayout.Handle != 0) vk.DestroyDescriptorSetLayout(device, setLayout, null);
            if (fence.Handle != 0) vk.DestroyFence(device, fence, null);
            if (commandPool.Handle != 0) vk.DestroyCommandPool(device, commandPool, null);
            if (decoderContext == 0 && PreviewSource == null) vk.DestroyDevice(device, null);
        }
        if (instance.Handle != 0)
            vk.DestroyInstance(instance, null);
    }
}

// Platform-specific interop is optional. The default path uses host-visible storage.
internal interface IVulkanTarget : IDisposable
{
    bool Matches(Vk vk, PhysicalDevice candidate);
    Device CreateDevice(Vk vk, PhysicalDevice physicalDevice, DeviceCreateInfo info);
    void Prepare(Vk vk, Device device, int width, int height);
    void RecordCopy(CommandBuffer command, uint family, Silk.NET.Vulkan.Buffer composed);
    void Submit(Queue queue, SubmitInfo submit, Fence fence);
    IDisposable AcquireFrame();
}

// A persistent external surface holds references independent of the Vulkan import.
internal interface IVulkanSurfaceTarget : IVulkanTarget
{
    bool HasSurface { get; }
    ExceptionDispatchInfo? CleanupFailure { get; }
    void ReleaseSharedHandles();
}
