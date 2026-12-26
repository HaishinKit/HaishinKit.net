#if HAISHINKIT_VULKAN
using HaishinKit.Codecs.VulkanVideo;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using Silk.NET.Core.Contexts;
using Silk.NET.Core.Loader;
using Silk.NET.Vulkan;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Use Silk's real lazy function resolution with an incomplete context. No native
// function pointer is ever returned and no working loader or adapter is required.
static class VulkanCleanupCheck
{
    const BindingFlags Fields = BindingFlags.NonPublic | BindingFlags.Instance;
    static FieldInfo Field(object target, string name) => target.GetType().GetField(name, Fields)!;
    static void Set(object target, string name, object value) => Field(target, name).SetValue(target, value);
    static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    sealed class IncompleteLoader : INativeContext
    {
        internal Exception Failure = new EntryPointNotFoundException("vkDeviceWaitIdle");
        internal Func<bool>? Detached;
        internal int Cleanups, Disposals, ImageDestroys, MemoryFrees, BufferCreates;

        public nint GetProcAddress(string name, int? slot = null)
        {
            if (name == "vkDestroyImage") ImageDestroys++;
            if (name == "vkFreeMemory") MemoryFrees++;
            if (name == "vkCreateBuffer") BufferCreates++;
            if (name == "vkDeviceWaitIdle")
            {
                if (Detached?.Invoke() == false) throw new InvalidOperationException("Stale GPU reference during release.");
                Cleanups++;
                throw Failure;
            }
            throw new SymbolLoadingException(name);
        }

        public bool TryGetProcAddress(string name, out nint address, int? slot = null)
        {
            address = GetProcAddress(name, slot);
            return false;
        }

        public void Dispose() => Disposals++;
    }

    // Invalid SafeHandles allow testing deterministic disposal without a native bridge.
    static SafeHandle Handle(object owner, string name)
    {
        var field = Field(owner, name);
        var handle = (SafeHandle)Activator.CreateInstance(field.FieldType, nonPublic: true)!;
        field.SetValue(owner, handle);
        return handle;
    }

    static void CheckOwners()
    {
        foreach (bool fatal in new[] { false, true })
        {
            var loader = new IncompleteLoader();
            if (fatal) loader.Failure = new TypeInitializationException("Loader", new OutOfMemoryException());
            var gpu = Device(loader);
            var decoder = Empty<VulkanAv1Decoder>();
            Set(decoder, "gate", new object());
            var handle = Handle(decoder, "handle");
            Set(decoder, "transfer", gpu);
            loader.Detached = () => Field(decoder, "transfer").GetValue(decoder) == null;
            try
            {
                decoder.Dispose();
                if (fatal) throw new InvalidDataException("Non-loader failure swallowed.");
            }
            catch (TypeInitializationException error) when (fatal && error == loader.Failure) { }
            if (!handle.IsClosed) throw new InvalidDataException("Decoder handle leaked.");
            decoder.Dispose();
            Released(decoder, "transfer", gpu, loader);
        }
#if !WINDOWS
        var missing = new IncompleteLoader { Failure = new SymbolLoadingException("vkDeviceWaitIdle") };
        var device = Device(missing);
        var dma = Empty<DmaBufVideoCompositor>();
        var compute = Handle(dma, "compute");
        var context = Handle(dma, "context");
        Set(dma, "vulkan", device);
        dma.Dispose();
        if (!compute.IsClosed || !context.IsClosed) throw new InvalidDataException("VA context leaked.");
        dma.Dispose();
        Released(dma, "vulkan", device, missing);
#endif
        // A failed buffer destroy must still release the imported device reference.
        var contextLoader = new IncompleteLoader();
        var owner = Device(contextLoader);
        var encoder = Empty<VulkanVideoEncoder>();
        Set(encoder, "gate", new object());
        var encoderHandle = Handle(encoder, "handle");
        var shared = RuntimeHelpers.GetUninitializedObject(Field(encoder, "shared").FieldType);
        var buffer = RuntimeHelpers.GetUninitializedObject(Field(shared, "buffer").FieldType);
        Set(buffer, "vk", Field(owner, "vk").GetValue(owner)!);
        Set(buffer, "<Handle>k__BackingField", new Silk.NET.Vulkan.Buffer(1));
        Set(shared, "buffer", buffer);
        Set(shared, "Owner", owner);
        Set(encoder, "shared", shared);
        encoder.Dispose();
        encoder.Dispose();
        if (!encoderHandle.IsClosed) throw new InvalidDataException("Encoder handle leaked.");
        Released(encoder, "shared", owner, contextLoader);
    }

    static VulkanVideoCompositor Device(IncompleteLoader loader)
    {
        var gpu = Empty<VulkanVideoCompositor>();
        Set(gpu, "gate", new object());
        Set(gpu, "vk", new Vk(loader));
        Set(gpu, "device", new Device(1));
        Set(gpu, "maxDispatchGroups", 1u);
        Set(gpu, "references", 1);
        return gpu;
    }

    static void Released(object owner, string field, VulkanVideoCompositor gpu, IncompleteLoader loader)
    {
        if (Field(owner, field).GetValue(owner) != null || (int)Field(gpu, "references").GetValue(gpu)! != 0 ||
            loader.Cleanups != 1 || loader.Disposals != 1)
            throw new InvalidOperationException($"Invalid {field} cleanup ({loader.Cleanups}, {loader.Disposals}).");
    }

    internal static void CheckAv1(string path)
    {
        var stub = NativeLibrary.Load(Path.GetFullPath(path));
        NativeLibrary.SetDllImportResolver(typeof(VulkanAv1Decoder).Assembly,
            (name, _, _) => name == "hkvulkanav1" ? stub : 0);
        using var decoder = new VulkanAv1Decoder();
        var loader = new IncompleteLoader();
        var gpu = Device(loader);
        Set(decoder, "transfer", gpu);
        int received = 0;
        Action<GpuVideoFrame?, ScreenFrame?, TimeSpan> receive = (picture, host, time) =>
        {
            if (picture != null || host == null || host.Pixels.Span[0] != 77 || time.Ticks != 345)
                throw new InvalidDataException("Wrong AV1 picture after transfer failure.");
            received++;
        };
        Set(decoder, "receive", receive);
        decoder.Decode([1], TimeSpan.FromTicks(345));
        if (received != 1) throw new InvalidDataException("AV1 picture lost or duplicated.");
        Released(decoder, "transfer", gpu, loader);
        Console.WriteLine("PASS: AV1 picture downloaded exactly once after optional transfer and cleanup failures.");
    }

#if !WINDOWS
    static void CheckWriterCleanup()
    {
        var loader = new IncompleteLoader();
        var owner = Device(loader);
        using var canvas = new VideoCompositor(VideoCompositorMode.Cpu);
        Set(canvas, "gpu", owner);
        var type = typeof(VulkanVideoCompositor).GetNestedType("DmaTarget", BindingFlags.NonPublic)!;
        var target = Activator.CreateInstance(type, 2, 2)!;
        Set(target, "owner", owner);
        // Simulate the first imported plane before a later import fails. Call
        // the managed entry point directly so an escaping exception fails the test safely.
        var destination = Field(target, "destination").GetValue(target)!;
        var plane = destination.GetType().GetField("Y")!;
        var allocation = plane.GetValue(destination)!;
        allocation.GetType().GetField("Image")!.SetValue(allocation, new Image(1));
        plane.SetValue(destination, allocation);
        Set(target, "destination", destination);
        var layout = GCHandle.Alloc(new DmaBufLayout(2, 2, VideoLayerFormat.Nv12Bt601, 6, 0, 0, 2, 4, 2, 2, 2),
            GCHandleType.Pinned);
        try
        {
            var fill = type.GetMethod("Fill", Fields)!;
            for (int i = 0; i < 2; i++)
            {
                var result = fill.Invoke(target, [(nint)0, layout.AddrOfPinnedObject(), int.MaxValue, int.MaxValue, 0UL]);
                if (result is not 0 || loader.ImageDestroys != 1)
                    throw new InvalidDataException("VA writer did not reject the frame or retried image destruction.");
                var failure = Field(target, "fillFailure");
                if (i == 0 ? failure.GetValue(target) is not SymbolLoadingException : failure.GetValue(target) != null)
                    throw new InvalidDataException("VA writer lost the loader failure or misclassified a rejected import.");
                failure.SetValue(target, null); // Compose consumes the error after the native call returns.
            }
        }
        finally { layout.Free(); }
        Console.WriteLine("PASS: missing Vulkan destroy symbol stays inside the VA writer callback.");
    }
#endif

    static object BufferOfSize(VulkanVideoCompositor gpu, int bytes)
    {
        // State after successful unmap and destroy, just before vkFreeMemory.
        var buffer = RuntimeHelpers.GetUninitializedObject(Field(gpu, "output").FieldType);
        Set(buffer, "vk", Field(gpu, "vk").GetValue(gpu)!);
        Set(buffer, "memory", new DeviceMemory(1));
        Set(buffer, "<Size>k__BackingField", bytes);
        return buffer;
    }

    static GpuVideoFrame Picture(VulkanVideoCompositor gpu)
    {
        var type = typeof(VulkanVideoCompositor).GetNestedType("Picture", BindingFlags.NonPublic)!;
        return (GpuVideoFrame)Activator.CreateInstance(type, Fields, null, [gpu, BufferOfSize(gpu, 24), 4, 4], null)!;
    }

    static void CheckBufferReplacement(bool scale)
    {
        var loader = new IncompleteLoader();
        var gpu = Device(loader);
        using var canvas = new VideoCompositor(VideoCompositorMode.Cpu);
        Set(canvas, "gpu", gpu);
        Set(gpu, "pipeline", new Pipeline(1));
        Set(gpu, "maxStorageBytes", 256);
        if (!scale)
        {
            Set(gpu, "inputs", BufferOfSize(gpu, 4));
            Set(gpu, "scene", BufferOfSize(gpu, 4));
            Set(gpu, "output", BufferOfSize(gpu, 24));
            using var resized = canvas.TryComposeVulkanFrame(4, 2, []);
            if (resized != null || loader.MemoryFrees != 1 || Field(gpu, "output").GetValue(gpu) != null)
                throw new InvalidDataException("Resize kept a partially destroyed buffer.");
            return;
        }

        const int budget = 128 * 1024 * 1024;
        Set(gpu, "scalePipeline", new Pipeline(1));
        Set(gpu, "scaleBytes", budget);
        var spares = (System.Collections.IDictionary)Activator.CreateInstance(Field(gpu, "scaleSpares").FieldType)!;
        spares.Add(12, BufferOfSize(gpu, 12));
        spares.Add(24, BufferOfSize(gpu, 24));
        Set(gpu, "scaleSpares", spares);
        Set(gpu, "references", 2); // The canvas and the synthetic decoder picture.
        using var source = Picture(gpu);
        using var scaler = new GpuVideoScaler();
        using var scaled = scaler.TryScale(source, 2, 2);
        bool spareDetached = scaled == null && loader.MemoryFrees == 1 && spares.Count == 1 &&
            (int)Field(gpu, "scaleBytes").GetValue(gpu)! == budget - (spares.Contains(12) ? 24 : 12);
        if (!spareDetached) throw new InvalidDataException("Scaling cache and budget diverged.");
        Console.WriteLine("PASS: resize and scaling eviction detach unusable buffers before freeing memory.");
    }

    static void ReturnPictures(VulkanVideoCompositor gpu, string kind)
    {
        Set(gpu, "references", 3);
        Set(gpu, "pipeline", new Pipeline(1));
        Set(gpu, "maxStorageBytes", 256);
        if (kind == "Composed") Set(gpu, "retainedOutputBytes", 48);
        if (kind == "Scaled")
        {
            Set(gpu, "scaleBytes", 48);
            Set(gpu, "scaleSpares", Activator.CreateInstance(Field(gpu, "scaleSpares").FieldType)!);
        }
        using var first = Picture(gpu);
        using var second = Picture(gpu);
        if (kind == "Decoded") return;
        Set(first, $"<{kind}>k__BackingField", true);
        Set(second, $"<{kind}>k__BackingField", true);
    }

    internal static void Run()
    {
        CheckOwners();
        CheckBufferReplacement(false);
        CheckBufferReplacement(true);
#if !WINDOWS
        CheckWriterCleanup();
#endif
        foreach (var mode in new[] { VideoCompositorMode.Auto, VideoCompositorMode.Vulkan })
        foreach (var kind in new[] { null, "Composed", "Scaled", "Decoded" })
        {
            var loader = new IncompleteLoader();
            var gpu = Device(loader);
            using var canvas = new VideoCompositor(VideoCompositorMode.Cpu);
            Set(canvas, "<Mode>k__BackingField", mode);
            Set(canvas, "gpu", gpu);
            Set(canvas, "deviceName", "Test");
            try { canvas.Compose(2, 2, [], new byte[1]); throw new InvalidDataException("Invalid buffer accepted."); }
            catch (ArgumentException) { }
            if (canvas.ActiveMode != VideoCompositorMode.Vulkan || loader.Cleanups != 0)
                throw new InvalidDataException("Invalid caller input disabled Vulkan.");
            if (kind != null) ReturnPictures(gpu, kind);
            var frame = new byte[6];
            if (mode == VideoCompositorMode.Auto)
            {
                canvas.Compose(2, 2, [], frame);
                if (!frame.AsSpan().SequenceEqual(new byte[] { 16, 16, 16, 16, 128, 128 }) ||
                    canvas.ActiveMode != VideoCompositorMode.Cpu ||
                    canvas.FallbackDiagnostic is not { Stage: GpuVideoStage.Composition,
                        Reason: GpuVideoFailure.LibraryMissing, Error: SymbolLoadingException })
                    throw new InvalidDataException("Cleanup prevented CPU retry or replaced the original failure.");
            }
            else
            {
                try { canvas.Compose(2, 2, [], frame); throw new InvalidDataException("Required Vulkan retried."); }
                catch (NotSupportedException e) when (e.InnerException is SymbolLoadingException) { }
                if (canvas.ActiveMode != VideoCompositorMode.Vulkan || canvas.FallbackDiagnostic != null)
                    throw new InvalidDataException("Required Vulkan changed backend.");
            }
            if (kind != null && (loader.MemoryFrees != 1 || loader.BufferCreates != 0))
                throw new InvalidDataException($"GPU allocation retried after {kind} picture cleanup failed.");
            canvas.Dispose();
            Released(canvas, "gpu", gpu, loader);
        }
        Console.WriteLine("PASS: lazy Vulkan symbol failure, CPU retry, explicit selection and cleanup.");
    }
}
#endif
