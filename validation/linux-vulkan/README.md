# Vulkan composition validation

From the repository root, use .NET 10 and a Vulkan loader with a compute-capable driver. A first restore requires Silk.NET.Vulkan 2.22.0 and its dependencies in a NuGet source or local cache.

~~~sh
dotnet run --project validation/linux-vulkan -p:HaishinKitEnableVulkan=true
~~~

For headless testing on Ubuntu with Mesa lavapipe, set `VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json` before running the command if that manifest is installed. The program prints the selected device. A software device exercises the Vulkan pipeline without testing physical GPU performance.

The test compares NV12 readback byte for byte with the CPU compositor across resizing, clipping, opacity, alpha and empty scenes. It also checks monochrome chroma and P010 black level and alignment. It does not exercise Windows DXGI sharing or video encoding.

Use the same MSBuild property for restore and build of applications referencing the source project on `net10.0`. The default portable package omits the Vulkan dependency and compositor. The `net10.0-windows` target always includes Vulkan and DXGI. Both targets use the checked-in SPIR-V modules.
