# Windows x64 NVDEC validation

Run from the SDK root. The default test hides the NVIDIA bridge and checks
that explicitly selecting NVDEC fails without starting a software decoder.
On other systems it checks the Windows target's codec declarations and
platform guards only.

```powershell
dotnet run --project validation/windows-nvdec -c Release
```

Use a Windows x64 machine with an NVIDIA GPU supporting H.264 and HEVC
8-bit 4:2:0 on CUDA device zero, an NVIDIA driver, and Visual Studio 2022
C++ Build Tools with CMake. The build script obtains pinned nv-codec-headers.
The driver DLLs stay on the system.

```powershell
$build = Join-Path $env:TEMP 'hk-nvidia'
./scripts/Build-WindowsNvidia.ps1 -BuildRoot $build
dotnet run --project validation/windows-nvdec -c Release -- --native "$build/Release/hkvideo_hw.dll"
```

This mode requires H.264 and HEVC and tests AV1 when the GPU can initialize it.
To require AV1 support on device zero, run the following command.

```powershell
dotnet run --project validation/windows-nvdec -c Release -- --native "$build/Release/hkvideo_hw.dll" --require-av1
```

The test uses the same explicit hardware registry as SDR playback. It decodes
synthetic 320×180 black frames (Annex B IDRs and an AV1 temporal unit from
SVT-AV1) and checks NV12 output, crop, timestamps, reset and drain. No camera,
network stream, Media Foundation HEVC extension or encoder is required.
