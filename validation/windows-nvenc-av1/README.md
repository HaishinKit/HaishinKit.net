# Windows NVENC SDR and Main10 HLG validation

Run from the SDK root using .NET 10. Without arguments the Windows test hides the
NVIDIA bridge and verifies that all NVENC bridge probes report a missing library. Explicit
AV1, reordered H.264 or HEVC and Main10 HLG requests must fail without falling back to libaom or
Media Foundation. Other hosts only check declarations and platform guards.

```powershell
dotnet run --project validation/windows-nvenc-av1 -c Release
```

For native checks, use x64 Windows, Visual Studio 2022 C++ Build Tools with
CMake, and an NVIDIA driver and GPU supporting the selected format on CUDA
device zero. The build script downloads the pinned nv-codec-headers archive.
Supply `-HeaderArchive` for a previously downloaded archive.

```powershell
./scripts/Build-WindowsNvidia.ps1 -BuildRoot ./build/nvidia
```

Run each supported format independently. The checks submit synthetic NV12 or P010
frames, force an IDR, change the bitrate and drain the encoder. They require no
camera or streaming service.

* H.264 High 3.2 with two B-frames checks the SPS profile and level, reordered
  output and complete presentation timestamps across 26 frames.

  ```powershell
  dotnet run --project validation/windows-nvenc-av1 -c Release -- --avc-b-frames ./build/nvidia/Release/hkvideo_hw.dll
  ```

* AV1 checks Enhanced RTMP sequence header parsing, timestamps and the GOP
  limit across 30 frames.

  ```powershell
  dotnet run --project validation/windows-nvenc-av1 -c Release -- --native ./build/nvidia/Release/hkvideo_hw.dll
  ```

* HEVC with two B-frames checks the SPS, reordering and PTS across 26 frames.
  HEVC and AV1 Main10 HLG check P010 input, the selected encoder, the GOP
  limit and timestamps. Each HLG command requires a GPU with 10-bit encoding
  support for that codec.

  ```powershell
  dotnet run --project validation/windows-nvenc-av1 -c Release -- --hevc-b-frames ./build/nvidia/Release/hkvideo_hw.dll
  dotnet run --project validation/windows-nvenc-av1 -c Release -- --hevc-hlg ./build/nvidia/Release/hkvideo_hw.dll
  dotnet run --project validation/windows-nvenc-av1 -c Release -- --av1-hlg ./build/nvidia/Release/hkvideo_hw.dll
  ```
