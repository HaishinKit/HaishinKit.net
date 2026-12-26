using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Graphics;
using Silk.NET.Core.Contexts;
using Silk.NET.Core.Loader;
using Silk.NET.Vulkan;

// Run the real DXGI import path with stub COM references and lazy Silk symbol lookup.
internal sealed unsafe class VulkanDxgiCleanupCheck(string missing) : INativeContext
{
    static int textures, releases, destroys, frees, devicesDestroyed;
    static string fail = "";
    int attempts;
    const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    static FieldInfo Field(object instance, string name) => instance.GetType().GetField(name, Hidden)!;
    static void Set(object instance, string name, object value) => Field(instance, name).SetValue(instance, value);
    static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Texture(nint self, void* desc, nint data, nint* output) { textures++; *output = self; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Query(nint self, Guid* iid, nint* output) { *output = self; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int Share(nint self, nint attributes, uint access, nint name, nint* handle) { *handle = -1; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static uint Release(nint self) { releases++; return 0; }

    // Deliberately write a nonzero out parameter even when creation fails.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static Result Create(Device device, void* info, void* allocator, Image* image)
    {
        *image = new Image(1);
        return fail == "image" ? Result.ErrorOutOfDeviceMemory : Result.Success;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void Requirements(Device device, Image image, MemoryRequirements* required) =>
        *required = new MemoryRequirements { Size = 64, MemoryTypeBits = 1 };
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static Result Properties(Device device, ExternalMemoryHandleTypeFlags type, nint handle, MemoryWin32HandlePropertiesKHR* properties)
    {
        properties->MemoryTypeBits = 1;
        return Result.Success;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static nint Proc(Device device, byte* name) =>
        (nint)(delegate* unmanaged[Stdcall]<Device, ExternalMemoryHandleTypeFlags, nint, MemoryWin32HandlePropertiesKHR*, Result>)&Properties;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static Result Allocate(Device device, void* info, void* allocator, DeviceMemory* memory)
    {
        *memory = new DeviceMemory(2);
        return fail == "memory" ? Result.ErrorOutOfDeviceMemory : Result.Success;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static Result Bind(Device device, Image image, DeviceMemory memory, ulong offset) =>
        fail == "bind" ? Result.ErrorOutOfDeviceMemory : Result.Success;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void Destroy(Device device, Image image, void* allocator) => destroys++;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void Free(Device device, DeviceMemory memory, void* allocator) => frees++;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static Result Wait(Device device) => fail == "lost" ? Result.ErrorDeviceLost : Result.ErrorOutOfHostMemory;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static void DestroyDevice(Device device, void* allocator) => devicesDestroyed++;

    public nint GetProcAddress(string name, int? slot = null)
    {
        if (name == missing)
        {
            attempts++;
            throw new SymbolLoadingException(name);
        }
        return name switch
        {
            "vkCreateImage" => (nint)(delegate* unmanaged[Stdcall]<Device, void*, void*, Image*, Result>)&Create,
            "vkGetImageMemoryRequirements" => (nint)(delegate* unmanaged[Stdcall]<Device, Image, MemoryRequirements*, void>)&Requirements,
            "vkGetDeviceProcAddr" => (nint)(delegate* unmanaged[Stdcall]<Device, byte*, nint>)&Proc,
            "vkAllocateMemory" => (nint)(delegate* unmanaged[Stdcall]<Device, void*, void*, DeviceMemory*, Result>)&Allocate,
            "vkBindImageMemory" => (nint)(delegate* unmanaged[Stdcall]<Device, Image, DeviceMemory, ulong, Result>)&Bind,
            "vkDestroyImage" => (nint)(delegate* unmanaged[Stdcall]<Device, Image, void*, void>)&Destroy,
            "vkFreeMemory" => (nint)(delegate* unmanaged[Stdcall]<Device, DeviceMemory, void*, void>)&Free,
            "vkDeviceWaitIdle" => (nint)(delegate* unmanaged[Stdcall]<Device, Result>)&Wait,
            "vkDestroyDevice" => (nint)(delegate* unmanaged[Stdcall]<Device, void*, void>)&DestroyDevice,
            _ => throw new InvalidDataException($"Unexpected Vulkan call: {name}")
        };
    }

    public bool TryGetProcAddress(string name, out nint address, int? slot = null)
    {
        address = GetProcAddress(name, slot);
        return true;
    }

    public void Dispose() { }

    internal static void Run()
    {
        void** methods = stackalloc void*[14];
        methods[0] = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)&Query;
        methods[2] = (delegate* unmanaged[Stdcall]<nint, uint>)&Release;
        methods[5] = (delegate* unmanaged[Stdcall]<nint, void*, nint, nint*, int>)&Texture;
        methods[13] = (delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint*, int>)&Share;
        var dxgi = Empty<DxgiVideoDevice>();
        Set(dxgi, "gate", new object());
        Set(dxgi, "device", Activator.CreateInstance(Field(dxgi, "device").FieldType, (nint)(&methods))!);
        new VulkanDxgiCleanupCheck("").Check(dxgi, beforePrepare: true);
        foreach (string missing in new[] { "", "vkDeviceWaitIdle", "vkDestroyImage", "vkFreeMemory" })
        {
            new VulkanDxgiCleanupCheck(missing).Check(dxgi);
            if (missing is "vkDestroyImage" or "vkFreeMemory")
                new VulkanDxgiCleanupCheck(missing).Check(dxgi, rollback: true);
        }
        Console.WriteLine("PASS: DXGI import rollback, resize cleanup and unavailable Vulkan queue.");
    }

    void Check(DxgiVideoDevice dxgi, bool rollback = false, bool beforePrepare = false)
    {
        textures = releases = destroys = frees = devicesDestroyed = 0;
        fail = "";
        var type = typeof(VulkanDxgiVideoCompositor).GetNestedType("DxgiTarget", BindingFlags.NonPublic)!;
        var target = (IDisposable)Activator.CreateInstance(type, dxgi)!;
        var prepare = type.GetMethod("Prepare")!.CreateDelegate<Action<Vk, Device, int, int>>(target);
        var vk = new Vk(this);
        var gpu = Empty<VulkanVideoCompositor>();
        Set(gpu, "gate", new object());
        Set(gpu, "vk", vk);
        Set(gpu, "device", new Device(1));
        Set(gpu, "target", target);
        Set(gpu, "scaleSpares", Activator.CreateInstance(Field(gpu, "scaleSpares").FieldType)!);
        var canvas = Empty<VulkanDxgiVideoCompositor>();
        Set(canvas, "compositor", gpu);
        if (beforePrepare)
        {
            // Constructor rollback has a device but cannot have submitted any work.
            // The failing Wait stub must not mask the original initialization error.
            canvas.Dispose();
            canvas.Dispose();
            if (devicesDestroyed != 1) throw new InvalidDataException("DXGI initialization leaked a Vulkan device.");
            return;
        }
        object Surface() => Field(target, "surface").GetValue(target)!;
        SafeHandle Handle()
        {
            var shared = Field(Surface(), "shared").GetValue(Surface())!;
            return (SafeHandle)shared.GetType().GetProperty("Handle")!.GetValue(shared)!;
        }
        prepare(vk, new(1), 2, 2);
        var first = (IDisposable)Surface();
        SafeHandle original = Handle();
        if (missing == "")
        {
            foreach (string stage in new[] { "image", "memory" })
            {
                fail = stage;
                try { prepare(vk, new(1), 4, 2); throw new InvalidDataException("Bad DXGI import succeeded."); }
                catch (InvalidOperationException e) when (e.Message.Contains("ErrorOutOfDeviceMemory")) { }
                prepare(vk, new(1), 2, 2);
                if (Surface() != first || original.IsClosed || releases != 1 + 3 * (textures - 1) ||
                    destroys != (stage == "image" ? 0 : 1) || frees != 0)
                    throw new InvalidDataException("Released an undefined import handle or lost the previous DXGI surface.");
            }
            fail = "";
            prepare(vk, new(1), 4, 2);
            prepare(vk, new(1), 4, 2);
            var resized = Handle();
            if (!original.IsClosed || resized.IsClosed || textures != 4)
                throw new InvalidDataException("Successful resize failed to replace and reuse the DXGI surface.");
            fail = "lost";
            canvas.Dispose();
            if (!resized.IsClosed || releases != textures * 3 || destroys != 3 || frees != 2)
                throw new InvalidDataException("Failed to release children of a lost Vulkan device.");
            return;
        }
        if (missing is "vkDestroyImage" or "vkFreeMemory")
        {
            if (rollback) fail = "bind";
            try { prepare(vk, new(1), 4, 2); throw new InvalidDataException("Cleanup failure ignored."); }
            catch (InvalidOperationException e) when (rollback && e.Message.Contains("bind shared")) { }
            catch (SymbolLoadingException) when (!rollback) { }
            if ((Surface() == first) != rollback || original.IsClosed == rollback || Handle().IsClosed)
                throw new InvalidDataException("Wrong DXGI surface retained after failed cleanup.");
            if (!rollback) first.Dispose();
            foreach (int width in new[] { 2, 4, 8 })
            {
                try { canvas.Compose(width, 2, []); throw new InvalidDataException("Retried after missing free."); }
                catch (SymbolLoadingException e) when (e.Message.Contains(missing)) { }
            }
            if (attempts != 1 || textures != 2 || destroys != (missing == "vkFreeMemory" ? 1 : 0) ||
                frees != (missing == "vkDestroyImage" ? 1 : 0))
                throw new InvalidDataException("Repeated cleanup or allocation after a failed Vulkan release.");
        }
        var remaining = Handle();
        try { canvas.Dispose(); throw new InvalidDataException("Failed Vulkan wait ignored."); }
        catch (SymbolLoadingException) when (missing == "vkDeviceWaitIdle") { }
        catch (InvalidOperationException e) when (e.Message.Contains("ErrorOutOfHostMemory")) { }
        canvas.Dispose();
        target.Dispose();
        if (!remaining.IsClosed || releases != textures * 3 || destroys + frees != (missing == "vkDeviceWaitIdle" ? 0 : 1))
            throw new InvalidDataException("Leaked DXGI references or destroyed an in-flight Vulkan import.");
    }
}
